using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MicLauncher.Models;

namespace MicLauncher.Services;

/// <summary>
/// 服务器检测 → 选最优线路 → 找/装对应原版版本 → 一键进服 的公共流程；
/// 服务器页与主页的「最近游玩的服务器」都调用这里。
/// </summary>
public static class ServerActions
{
    private static readonly Regex VersionPattern =
        new(@"(?<![0-9A-Za-z.])\d{1,2}\.\d{1,2}(?:\.\d{1,2})?(?![0-9A-Za-z.])", RegexOptions.Compiled);

    public static List<GameServer> GetAll(AppSettings settings)
    {
        var list = new List<GameServer>();
        list.AddRange(ServerCatalog.Recommended);
        if (settings.Servers is not null) list.AddRange(settings.Servers);
        return list;
    }

    public static GameServer? Find(AppSettings settings, string serverId)
        => GetAll(settings).FirstOrDefault(s => string.Equals(s.Id, serverId, StringComparison.OrdinalIgnoreCase));

    /// <summary>「上次连接通道」文案：最近一次成功进入时用的线路名，没有则「尚未连接」。</summary>
    public static string LastChannelText(AppSettings settings, GameServer server)
    {
        var recent = settings.RecentServers?.FirstOrDefault(x =>
            string.Equals(x.ServerId, server.Id, StringComparison.OrdinalIgnoreCase));
        if (recent is null) return "尚未连接";
        return string.IsNullOrWhiteSpace(recent.AddressLabel) ? recent.ConnectAddress : recent.AddressLabel;
    }

    /// <summary>
    /// 从服务器 SLP 的 version.name 里提取 Minecraft 版本候选。
    /// 优先用官方版本清单做整词匹配（能识别 26.2 这类新版本号、新到旧排序；
    /// 像 "Velocity 1.7.2-26.2" 这种代理的 version.name 会得到 [26.2, 1.7.2]，默认取 26.2）。
    /// 清单拉取失败会强刷重试一次；仍失败才退回正则（按出现位置倒序，让 26.2 排在 1.7.2 前面）。
    /// </summary>
    public static async Task<List<string>> VersionCandidatesAsync(AppState state, string? versionName)
    {
        if (string.IsNullOrWhiteSpace(versionName)) return new List<string>();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var manifest = await state.Versions.GetManifestAsync(force: attempt == 1);
                var fromManifest = MatchManifestVersions(manifest, versionName);
                if (fromManifest.Count > 0)
                {
                    // 两个及以上版本号（如 "Velocity 1.7.2-26.2"）按区间理解：1.7.2 ~ 26.2 之间的正式版都算支持。
                    var range = ExpandVersionRange(manifest, fromManifest);
                    return range.Count > 0 ? range : fromManifest;
                }
                break; // 清单能拿到但一条都没匹配上：不再重试，走正则兜底
            }
            catch (Exception ex)
            {
                Log.Warn($"读取版本清单失败（第 {attempt + 1} 次）", ex);
            }
        }
        var fallback = VersionCandidates(versionName);
        fallback.Reverse(); // 按出现位置倒序："Velocity 1.7.2-26.2" → 26.2 在前
        // 清单不可用时不能只给首尾两个版本：按内置正式版表展开整个区间（新 → 旧）。
        fallback = MinecraftVersionCatalog.ExpandRange(fallback);
        return fallback;
    }

    /// <summary>
    /// 把「命中到的版本号」展开成区间：matched 已按清单顺序（新→旧）排好，取清单里两者之间（含端点）的正式版。
    /// 例："Velocity 1.7.2-26.2" 命中 [26.2, 1.7.2] → 1.7.2 ~ 26.2 之间的全部 release。
    /// 只有一个版本号时不做区间展开。
    /// </summary>
    private static List<string> ExpandVersionRange(VersionManifest manifest, List<string> matched)
    {
        if (matched.Count < 2) return new List<string>();
        var all = manifest.Versions;
        var idx = new List<int>();
        foreach (var id in matched)
        {
            for (var i = 0; i < all.Count; i++)
            {
                if (all[i].Id.Equals(id, StringComparison.OrdinalIgnoreCase)) { idx.Add(i); break; }
            }
        }
        if (idx.Count < 2) return new List<string>();
        var lo = idx.Min();
        var hi = idx.Max();
        var range = new List<string>();
        for (var i = lo; i <= hi; i++)
        {
            if (all[i].Type == "release") range.Add(all[i].Id);
        }
        // 端点一定包含（即使其 type 不是 release）。
        foreach (var id in matched)
            if (!range.Contains(id)) range.Add(id);
        return range
            .OrderBy(id => { for (var i = 0; i < all.Count; i++) if (all[i].Id.Equals(id, StringComparison.OrdinalIgnoreCase)) return i; return int.MaxValue; })
            .ToList();
    }

    private static List<string> MatchManifestVersions(VersionManifest manifest, string versionName)
    {
        var all = manifest.Versions;
        var matched = new List<(string Id, int Index)>();
        var used = new List<(int Start, int End)>();
        foreach (var v in all.OrderByDescending(x => x.Id.Length))
        {
            var id = v.Id;
            if (id.Length < 3) continue;
            var m = Regex.Match(versionName,
                "(?<![0-9A-Za-z.])" + Regex.Escape(id) + "(?![0-9A-Za-z.])", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            var start = m.Index;
            var end = m.Index + m.Length;
            if (used.Any(s => start < s.End && end > s.Start)) continue;
            used.Add((start, end));
            matched.Add((id, all.IndexOf(v)));
        }
        return matched.OrderBy(x => x.Index).Select(x => x.Id).ToList();
    }
    /// <summary>兜底：从 version.name 里按正则提取版本候选。</summary>
    public static List<string> VersionCandidates(string? versionName)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(versionName)) return result;
        foreach (Match match in VersionPattern.Matches(versionName))
            if (!result.Contains(match.Value)) result.Add(match.Value);
        return result;
    }

    /// <summary>已安装版本对应的 Minecraft 基础版本号（继承版顺着 InheritsFrom 找；自定义命名再从 Id / 显示名兜底）。</summary>
    public static string BaseVersionId(InstalledVersion v)
    {
        if (!string.IsNullOrWhiteSpace(v.InheritsFrom))
        {
            var m = VersionPattern.Match(v.InheritsFrom);
            if (m.Success) return m.Value;
        }
        var fromId = VersionPattern.Match(v.Id ?? "");
        if (fromId.Success) return fromId.Value;
        var fromName = VersionPattern.Match(v.DisplayName ?? "");
        return fromName.Success ? fromName.Value : "";
    }

    /// <summary>按候选版本在已安装版本里找命中：先精确，再前缀（1.20 命中 1.20.4）。</summary>
    public static InstalledVersion? FindInstalledMatch(AppState state, IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0) return null;
        var installed = state.InstalledVersions;
        foreach (var c in candidates)
        {
            // 同一基础版本有多个已安装版本时，优先用「原版」的那个。
            var hits = installed.Where(v => BaseVersionId(v).Equals(c, StringComparison.OrdinalIgnoreCase))
                .OrderBy(v => v.Loader == "原版" ? 0 : 1).ToList();
            if (hits.Count > 0) return hits[0];
        }
        foreach (var c in candidates)
        {
            var hits = installed.Where(v => BaseVersionId(v).StartsWith(c + ".", StringComparison.OrdinalIgnoreCase))
                .OrderBy(v => v.Loader == "原版" ? 0 : 1).ToList();
            if (hits.Count > 0) return hits[0];
        }
        return null;
    }

    /// <summary>
    /// 「一键进入」：检测所有线路 → 选最优（或指定线路）→ 找已安装的匹配版本
    /// （没有就弹原生对话框 + ComboBox 让用户选要补的原版，自动下载安装）→ 启动并直接进服。
    /// </summary>
    public static async Task<(bool Launched, Dictionary<string, ServerPingResult> Results)> EnterAsync(
        AppState state, MainWindow shell, GameServer server, ServerAddress? forced = null,
        Action<ServerAddress, ServerPingResult>? onResult = null,
        Action<Dictionary<string, ServerPingResult>>? onDetected = null)
    {
        var account = state.SelectedAccount;
        if (account is null)
        {
            shell.Toast("还没有账户", "请先登录 Microsoft 账户，或创建一个离线账户。", ToastKind.Info);
            await shell.NavigateToAsync("accounts");
            return (false, new Dictionary<string, ServerPingResult>());
        }

        // 服务器页会传入逐条回调，在行内实时显示「检测中… → 可达 XX ms / 超时」；其他入口才弹 toast。
        if (onResult is null)
            shell.Toast("正在检测服务器线路", $"{server.Name} · 共 {server.Addresses.Count} 条线路…", ToastKind.Info);
        var results = await ServerPingService.PingAllAsync(server, onResult);
        onDetected?.Invoke(results);
        var target = forced ?? ServerPingService.PickBest(server, results);
        if (target is null)
        {
            if (account.IsMicrosoft)
            {
                // 正版账号：部分要求正版的服务器可能不响应状态查询（或超时）。不要因此阻断进服：
                // 选择上次连接/首条线路，由 Minecraft 使用所选 Microsoft 正版账号的 accessToken 在登录阶段完成正版验证。
                var last = state.Settings.RecentServers.FirstOrDefault(x =>
                    string.Equals(x.ServerId, server.Id, StringComparison.OrdinalIgnoreCase));
                target = (last is not null
                              ? server.Addresses.FirstOrDefault(a =>
                                  string.Equals(a.DisplayAddress, last.ConnectAddress, StringComparison.OrdinalIgnoreCase))
                              : null)
                         ?? server.Addresses.FirstOrDefault();
                if (target is not null)
                {
                    Log.Info($"进入要求正版的服务器：元数据无响应，使用所选 Microsoft 正版账号（{account.Name}）携带凭据进服验证 → {server.Name} / {target.DisplayAddress}");
                    shell.Toast("将使用正版账号验证", $"未获取到服务器元数据，已选择 {target.DisplayLabel}；进服时由所选正版账号完成验证。", ToastKind.Info);
                }
            }
            if (target is null)
            {
                shell.Toast("没有可用线路", account.IsMicrosoft
                    ? "所有线路均未响应，请稍后重试或展开查看各线路状态。"
                    : "所有线路均未响应。若该服务器要求正版验证，请先在「账户」里切换到 Microsoft 正版账号再试。", ToastKind.Error);
                return (false, results);
            }
        }
        results.TryGetValue(target.DisplayAddress, out var probe);
        Log.Info($"一键进入：{server.Name} → {target.DisplayLabel}（{target.DisplayAddress}）" +
                 (probe is { Reachable: true } ? $"，{probe.LatencyMs} ms" : ""));
        if (probe is { Reachable: true })
            shell.Toast("已选择最优线路", $"{target.DisplayLabel} · {probe.LatencyMs} ms · {probe.VersionName}", ToastKind.Success);

        var version = await ResolveVersionAsync(state, shell, server, probe);
        if (version is null) return (false, results);

        var launched = await LaunchWorkflow.RunAsync(state, shell, version, server, target);
        return (launched, results);
    }

    private static async Task<InstalledVersion?> ResolveVersionAsync(AppState state, MainWindow shell,
        GameServer server, ServerPingResult? probe)
    {
        // 元数据无响应（例如要求正版的服务器）：沿用当前选中的已安装版本，不再依赖版本清单/手动选择，
        // 直接携带所选 Microsoft 正版账号凭据进服，由服务器完成正版验证。
        if (probe is not { Reachable: true } && state.SelectedVersion is not null)
        {
            Log.Info($"服务器元数据不可用，沿用当前选中版本 {state.SelectedVersion.Id} 进入 {server.Name}");
            return state.SelectedVersion;
        }
        var candidates = await VersionCandidatesAsync(state, probe?.VersionName);
        var match = FindInstalledMatch(state, candidates);
        if (match is not null)
        {
            Log.Info($"服务器 {server.Name}（{probe?.VersionName}）命中已安装版本：{match.Id}");
            return match;
        }

        // 没有命中：原生 ContentDialog + ComboBox 让用户选要补哪个版本。
        var options = candidates.Count > 0 ? candidates : await FallbackVersionsAsync(state);
        if (options.Count == 0)
        {
            await shell.ShowMessageAsync("无法确定服务器版本",
                "服务器没有提供可识别的版本信息，也没有可用的原版版本列表。请检查网络后重试，或先在「版本管理」中安装对应版本。");
            return null;
        }

        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 320 };
        foreach (var o in options) combo.Items.Add(o);
        combo.SelectedIndex = 0;

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            LineHeight = 20,
            Text = $"服务器 {server.Name} 报告的版本信息：{probe?.VersionName ?? "未知"}" +
                   (candidates.Count > 1 ? $"（支持的正式版：{candidates[^1]} ~ {candidates[0]}，下拉列表按新到旧排列）" : "") +
                   "。\n本机没有匹配的已安装版本。请选择要下载安装的原版版本，下载完成后会自动进入服务器："
        });
        panel.Children.Add(combo);

        var dialog = new ContentDialog
        {
            XamlRoot = shell.XamlRoot,
            Title = "选择要安装的游戏版本",
            Content = panel,
            PrimaryButtonText = "下载并进入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        var choice = await dialog.ShowAsync();
        if (choice != ContentDialogResult.Primary) return null;
        var picked = combo.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(picked)) return null;

        // 用户在下拉里选的版本可能本就已安装（比如兜底列表里挑到了已装版本）。
        var already = state.InstalledVersions.FirstOrDefault(v =>
            v.Id.Equals(picked, StringComparison.OrdinalIgnoreCase) ||
            BaseVersionId(v).Equals(picked, StringComparison.OrdinalIgnoreCase));
        if (already is not null) return already;

        return await InstallVanillaAsync(state, shell, picked);
    }

    private static async Task<List<string>> FallbackVersionsAsync(AppState state)
    {
        try
        {
            var manifest = await state.Versions.GetManifestAsync();
            return manifest.Versions.Where(v => v.Type == "release").Select(v => v.Id).Take(20).ToList();
        }
        catch (Exception ex)
        {
            Log.Warn("读取版本清单失败", ex);
            return MinecraftVersionCatalog.Releases.Take(20).ToList();
        }
    }

    /// <summary>自动补原版：用现有 InstallVanillaAsync 下载安装，进度进任务列表。</summary>
    private static async Task<InstalledVersion?> InstallVanillaAsync(AppState state, MainWindow shell, string versionId)
    {
        TaskProgressHandle? task = null;
        var existedBefore = Directory.Exists(state.Versions.VersionDirectory(versionId));
        try
        {
            var summary = await state.Versions.FindSummaryAsync(versionId);
            task = shell.ShowTaskProgress($"正在为服务器安装 {versionId}", cancelable: true, "正在读取版本信息…");
            var reporter = new Progress<InstallProgress>(p =>
            {
                var size = p.BytesTotal > 0
                    ? $"{p.BytesDone / 1024d / 1024:0.0} / {p.BytesTotal / 1024d / 1024:0.0} MB"
                    : "";
                var speed = p.BytesPerSecond > 0 ? $"  ·  {p.BytesPerSecond / 1024d / 1024:0.0} MB/s" : "";
                var detail = string.Join("   ", new[] { p.Detail, size, speed }.Where(x => !string.IsNullOrWhiteSpace(x)));
                task.Report(p.Stage, 5 + Math.Clamp(p.Fraction, 0, 1) * 90, detail);
            });
            await state.Versions.InstallVanillaAsync(summary, reporter, task.Token);
            await state.RefreshVersionsAsync();
            var installed = state.InstalledVersions.FirstOrDefault(x => x.Id.Equals(versionId, StringComparison.OrdinalIgnoreCase));
            installed ??= (await state.Versions.ScanInstalledAsync()).FirstOrDefault(x => x.Id.Equals(versionId, StringComparison.OrdinalIgnoreCase));
            if (installed is null)
            {
                task.Fail("安装完成但没有在版本列表里找到这个版本。");
                return null;
            }
            task.Complete("原版版本已安装", installed.DisplayName);
            shell.Toast("原版版本已安装", installed.DisplayName, ToastKind.Success);
            return installed;
        }
        catch (OperationCanceledException)
        {
            task?.Hide();
            var known = new HashSet<string>(state.InstalledVersions.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
            state.Versions.CleanupIncompleteVersions(known);
            shell.Toast("已取消安装", "没有进入服务器。", ToastKind.Info);
            return null;
        }
        catch (Exception ex) when (InstallErrors.IsDuplicate(ex) || InstallErrors.IsFileBusy(ex))
        {
            // 重复安装 / 文件被其他任务占用：还没开始（或没有碰）半成品目录，绝不能清理别人的安装目录；
            // 直接说明原因，不当作网络失败。
            Log.Info($"为服务器安装 {versionId} 未完成：{ex.Message}");
            task?.Fail($"安装失败：{ex.Message}");
            shell.Toast(InstallErrors.IsDuplicate(ex) ? "未开始安装" : "文件被占用", ex.Message, ToastKind.Info);
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("为服务器安装原版版本失败", ex);
            task?.Hide();
            // 失败时清掉本次留下的半成品版本目录（带 .mic-installing 标记的才是未完成安装）。
            // 只清理本次开始前不存在的目录，避免误删另一个并发任务正在安装的同版本目录。
            try
            {
                var dir = state.Versions.VersionDirectory(versionId);
                if (!existedBefore && File.Exists(Path.Combine(dir, ".mic-installing"))) Directory.Delete(dir, true);
            }
            catch { /* 清理失败不影响提示 */ }
            shell.Toast("安装版本失败", ex.Message, ToastKind.Error);
            return null;
        }
    }
}
