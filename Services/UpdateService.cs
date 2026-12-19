using System.Security.Cryptography;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>
/// 发布资产（安装包 / 便携包）。
/// <paramref name="AltUrls"/> 是备用下载地址（官网更新源下 = GitHub → GitHub 加速），下载失败会按顺序尝试。
/// </summary>
public sealed record UpdateAsset(string Name, string Url, long Size, IReadOnlyList<string>? AltUrls = null, string? Sha256 = null);

/// <summary>一次可用的更新信息。</summary>
public sealed record UpdateInfo(string Version, string Tag, string Notes, string PageUrl, IReadOnlyList<UpdateAsset> Assets)
{
    /// <summary>安装包资产（优先 MicLauncher-Setup-*-x64.exe）。</summary>
    public UpdateAsset? Installer => Assets.FirstOrDefault(x =>
        x.Name.StartsWith("MicLauncher-Setup", StringComparison.OrdinalIgnoreCase) &&
        x.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 检查更新与下载安装包。
///
/// 更新源两种：GitHub 官方 API，或镜像前缀（把 GitHub 地址拼在前缀后面，
/// 用于直连较慢/不通的网络）。镜像优先尝试，失败再回退官方。
/// </summary>
public sealed class UpdateService
{
    private const string Owner = "Stars-Twinkle";
    private const string Repo = "MicLauncher";
    private const string LatestApi = $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest";

    /// <summary>官网（miclauncher.cn）更新通道。</summary>
    private const string OfficialSiteUrl = "https://www.miclauncher.cn";
    private const string OfficialLatestApi = OfficialSiteUrl + "/api/latest.php";

    private readonly ConfigService _config;
    private readonly AppState? _state;

    /// <summary>探测最新 tag 用的客户端：**不跟随重定向**，才能读到 Location。</summary>
    private static readonly HttpClient NoRedirectClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        AutomaticDecompression = System.Net.DecompressionMethods.None
    })
    {
        Timeout = TimeSpan.FromSeconds(40)
    };

    public UpdateService(ConfigService config, AppState? state = null)
    {
        _config = config;
        _state = state;
    }

    public string CurrentVersion => AppInfo.Version;

    private bool UseMirror =>
        string.Equals(_config.Settings.UpdateSource, "Mirror", StringComparison.OrdinalIgnoreCase);

    /// <summary>官网更新源：检查更新与下载安装包都走 miclauncher.cn。</summary>
    private bool UseOfficial =>
        string.Equals(_config.Settings.UpdateSource, "Official", StringComparison.OrdinalIgnoreCase);

    /// <summary>更新通道：false = Latest 正式版；true = Public Beta / 预发布版。</summary>
    private bool UseBeta =>
        string.Equals(_config.Settings.UpdateChannel, "Beta", StringComparison.OrdinalIgnoreCase);

    /// <summary>更新通道：Priority Beta · 抢先版（仅官网源、仅已激活用户）。</summary>
    private bool UsePriority =>
        string.Equals(_config.Settings.UpdateChannel, "Priority", StringComparison.OrdinalIgnoreCase);

    private string MirrorPrefix
    {
        get
        {
            var value = _config.Settings.UpdateMirror?.Trim() ?? "";
            return value.Length == 0 ? "" : value.TrimEnd('/') + "/";
        }
    }

    /// <summary>按当前更新源包装 URL；未配置镜像时原样返回。</summary>
    private string Map(string url) => UseMirror && MirrorPrefix.Length > 0 ? MirrorPrefix + url : url;

    /// <summary>
    /// 查询最新版本。返回 <c>null</c> 表示已是最新；
    /// 网络失败抛 <see cref="InvalidOperationException"/>（消息可直接展示给用户）。
    ///
    /// 优先走「不消耗 API 配额」的路径：<c>releases/latest</c> 会 302 到
    /// <c>/releases/tag/vX.Y.Z</c>，从中取出标签即可，再按固定命名
    /// 构造安装包地址。只有在拿不到重定向时才回退 GitHub API
    /// （未认证请求限额 60 次/小时，很容易被限流）。
    /// </summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        // Priority Beta · 抢先版：仅官网源、仅已激活用户；无 GitHub 回退。
        if (UsePriority)
        {
            if (!UseOfficial)
                throw new InvalidOperationException("Priority Beta · 抢先版仅提供官网更新源，请在「设置 → 更新 → 更新源」选择「官网」。");
            return await CheckViaOfficialPriorityAsync(ct).ConfigureAwait(false);
        }

        // 官网更新通道：直接查 miclauncher.cn 的 /api/latest.php。
        // 失败时自动回退 GitHub（官方 → 镜像加速）—— 三种来源互为主备。
        if (UseOfficial)
        {
            try
            {
                return await CheckViaOfficialAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn("官网更新通道失败，回退 GitHub", ex);
                // Public Beta 通道只在官网提供；官网不可用时不能拿 GitHub 的正式版冒充。
                if (UseBeta)
                    throw new InvalidOperationException(
                        "无法连接到官网更新服务器（Public Beta 通道仅官网提供）。可在「更新通道」切回 Latest，或把更新源换成 GitHub 后重试。\n" + ex.Message, ex);
                return await CheckViaGitHubFallbackAsync(ct).ConfigureAwait(false);
            }
        }

        return await CheckViaGitHubAsync(ct).ConfigureAwait(false);
    }

    /// <summary>GitHub 更新通道（官方；按当前设置也可先试镜像）。</summary>
    private async Task<UpdateInfo?> CheckViaGitHubAsync(CancellationToken ct)
    {
        // GitHub 预发布通道：releases 列表包含 Pre-release（releases/latest 会跳过预发布）。
        if (UseBeta) return await CheckViaGitHubPrereleaseAsync(ct).ConfigureAwait(false);

        var tag = await ResolveLatestTagAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(tag))
        {
            var version = tag.TrimStart('v', 'V');
            if (!IsNewer(version)) return null;
            var info = await BuildInfoFromTagAsync(tag, version, ct).ConfigureAwait(false);
            if (info is not null) return info;
        }

        return await CheckViaApiAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// GitHub 预发布通道：GitHub Releases 列表（包含 Pre-release）；取版本号最大的非 draft 发布。
    /// 镜像源同样可用（镜像前缀 + API 地址）。
    /// </summary>
    private async Task<UpdateInfo?> CheckViaGitHubPrereleaseAsync(CancellationToken ct)
    {
        var api = $"https://api.github.com/repos/{Owner}/{Repo}/releases?per_page=30";
        var urls = new List<string>();
        if (UseMirror && MirrorPrefix.Length > 0) urls.Add(MirrorPrefix + api);
        urls.Add(api);

        Exception? last = null;
        foreach (var url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var json = await HttpService.GetRawAsync(url, null, ct).ConfigureAwait(false);
                var best = ParseLatestFromReleases(json);
                if (best is null) return null;
                return IsNewer(best.Version) ? best : null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                last = new InvalidOperationException(
                    "GitHub 接口触发限流（未登录请求每小时 60 次）。请稍后再试，或把更新源切换到官网。", ex);
                Log.Warn($"GitHub 预发布通道被限流：{url}", ex);
            }
            catch (Exception ex)
            {
                last = ex;
                Log.Warn($"GitHub 预发布通道检查失败：{url}", ex);
            }
        }

        throw new InvalidOperationException(
            "无法连接到 GitHub 更新服务器。" + (last is null ? "" : $"\n{last.Message}"), last);
    }

    /// <summary>官网源失败时的兜底：GitHub 官方 + 镜像加速都试一遍。</summary>
    private async Task<UpdateInfo?> CheckViaGitHubFallbackAsync(CancellationToken ct)
    {
        try
        {
            var tag = await ResolveLatestTagAsync(ct, includeMirror: true).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(tag))
            {
                var version = tag.TrimStart('v', 'V');
                if (!IsNewer(version)) return null;
                var info = await BuildInfoFromTagAsync(tag, version, ct).ConfigureAwait(false);
                if (info is not null) return info;
            }

            return await CheckViaApiAsync(ct, includeMirror: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("GitHub 回退通道也失败", ex);
            throw new InvalidOperationException(
                "官网与 GitHub 更新通道都无法连接，请检查网络后重试。\n" + ex.Message, ex);
        }
    }

    /// <summary>用 releases/latest 的 302 Location 解析最新 tag；不占 API 配额。</summary>
    private async Task<string?> ResolveLatestTagAsync(CancellationToken ct, bool? includeMirror = null)
    {
        var official = $"https://github.com/{Owner}/{Repo}/releases/latest";
        // 镜像优先（与设置页说明一致），官方兜底。
        var candidates = new List<string>();
        var useMirror = includeMirror ?? UseMirror;
        if (useMirror && MirrorPrefix.Length > 0) candidates.Add(MirrorPrefix + official);
        candidates.Add(official);

        foreach (var url in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var response = await NoRedirectClient
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var location = response.Headers.Location;
                if (location is null) continue;
                var target = location.IsAbsoluteUri ? location.AbsoluteUri : new Uri(new Uri(url), location).AbsoluteUri;
                var tag = target.TrimEnd('/').Split('/').LastOrDefault();
                if (!string.IsNullOrWhiteSpace(tag) && tag.StartsWith('v'))
                    return tag;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // HttpClient 自身超时也会抛 OCE：ct 没取消就说明是超时，继续试下一个源。
                Log.Warn($"解析最新版本超时：{url}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn($"解析最新版本失败：{url}", ex);
            }
        }

        return null;
    }

    /// <summary>按发布约定构造安装包地址，并用 HEAD 取大小。</summary>
    private async Task<UpdateInfo?> BuildInfoFromTagAsync(string tag, string version, CancellationToken ct)
    {
        var name = $"MicLauncher-Setup-{version}-x64.exe";
        var url = $"https://github.com/{Owner}/{Repo}/releases/download/{tag}/{name}";

        long size = 0;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, Map(url));
            using var response = await HttpService.Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            size = response.Content.Headers.ContentLength ?? 0;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient 超时：大小未知不影响检查更新，下载时按实际字节显示进度即可。
            Log.Warn("获取更新包大小超时");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("获取更新包大小失败", ex);
        }

        var page = $"https://github.com/{Owner}/{Repo}/releases/tag/{tag}";
        return new UpdateInfo(version, tag, "", page, new[] { new UpdateAsset(name, url, size) });
    }

    /// <summary>
    /// 官网更新通道：GET https://www.miclauncher.cn/api/latest.php
    /// 返回 { ok, version, tag, notes, page_url, published_at, assets[{ name, kind, url, size, sha256 }] }。
    /// 安装包的 url 可直接下载（会 302 到静态文件，返回的文件是完整安装包）。
    /// </summary>
    private async Task<UpdateInfo?> CheckViaOfficialAsync(CancellationToken ct)
    {
        // 官网通道：Latest（默认，不带参数）或 Public Beta（?channel=beta）。
        var url = UseBeta ? OfficialLatestApi + "?channel=beta" : OfficialLatestApi;
        try
        {
            var json = await HttpService.GetRawAsync(url, null, ct).ConfigureAwait(false);
            var info = ParseOfficial(json);
            if (info is null) return null;
            return IsNewer(info.Version) ? info : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"检查更新失败：{url}", ex);
            throw new InvalidOperationException(
                "无法连接到官网更新服务器。可在设置里切换到 GitHub 源后重试。\n" + ex.Message, ex);
        }
    }

    /// <summary>
    /// Priority Beta · 抢先版（官网专属，仅已激活用户）：
    ///  1) 先校验资格：本地 license_hash → api verify；本地缺失/无效且已登录 → auth 取账户哈希 → api verify；
    ///  2) 通过后请求 latest.php?channel=priority，带 X-ML-Key + X-ML-License；
    ///  3) 无 GitHub 回退；403/错误按官网返回 message 提示。
    /// </summary>
    private async Task<UpdateInfo?> CheckViaOfficialPriorityAsync(CancellationToken ct)
    {
        const string gateMessage = "Priority Beta · 抢先版仅向已激活用户开放：请先在「激活」页输入激活码，或登录已关联数字许可证的 MicLauncher 账户。";
        var state = _state;
        if (state is null) throw new InvalidOperationException(gateMessage);

        string? licenseHash;
        try
        {
            licenseHash = await LicenseService.ResolvePriorityLicenseAsync(state, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("Priority Beta 激活资格校验失败", ex);
            licenseHash = null;
        }
        if (string.IsNullOrWhiteSpace(licenseHash))
            throw new InvalidOperationException(gateMessage);

        var url = OfficialLatestApi + "?channel=priority";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("X-ML-Key", MiclauncherAuthService.ApiKey);
            request.Headers.TryAddWithoutValidation("X-ML-License", licenseHash);
            using var response = await HttpService.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var (errCode, msg) = ReadOfficialError(body);
                if (!string.IsNullOrWhiteSpace(msg))
                    throw new InvalidOperationException(msg);
                if ((int)response.StatusCode is 401 or 403)
                    throw new InvalidOperationException("Priority Beta · 抢先版仅向已激活用户开放（当前许可证可能已失效或未关联账户）。请到「激活」页检查激活状态。");
                throw new InvalidOperationException($"获取 Priority Beta · 抢先版更新失败（HTTP {(int)response.StatusCode}）。");
            }

            if (string.IsNullOrWhiteSpace(body))
                throw new InvalidOperationException("官网返回了空响应（Priority Beta · 抢先版）。");

            using (var doc = JsonDocument.Parse(body))
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
                {
                    var err = root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String ? eEl.GetString() ?? "" : "";
                    var msg = root.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
                    if (string.Equals(err, "no_release", StringComparison.OrdinalIgnoreCase))
                        return null;
                    if (!string.IsNullOrWhiteSpace(msg))
                        throw new InvalidOperationException(msg);
                    if (err is "priority_login_required" or "priority_license_required")
                        throw new InvalidOperationException(gateMessage);
                    throw new InvalidOperationException("检查 Priority Beta · 抢先版更新失败：" + (err.Length > 0 ? err : "未知错误"));
                }
            }

            var info = ParseOfficial(body);
            if (info is null) return null;
            return IsNewer(info.Version) ? info : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("官网返回了无法解析的数据（Priority Beta · 抢先版）。", ex);
        }
        catch (Exception ex)
        {
            Log.Warn($"检查 Priority Beta 更新失败：{url}", ex);
            throw new InvalidOperationException("无法连接到官网更新服务器（Priority Beta · 抢先版仅官网提供）。\n" + ex.Message, ex);
        }
    }

    private static (string Error, string Message) ReadOfficialError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var err = root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String ? eEl.GetString() ?? "" : "";
            var msg = root.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
            return (err, msg);
        }
        catch (Exception)
        {
            return ("", "");
        }
    }
    private static UpdateInfo? ParseOfficial(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
            return null;

        var version = root.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(version)) return null;

        var tag = root.TryGetProperty("tag", out var tEl) ? tEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(tag)) tag = "v" + version;
        var notes = root.TryGetProperty("notes", out var nEl) ? nEl.GetString() ?? "" : "";
        var page = root.TryGetProperty("page_url", out var pEl) ? pEl.GetString() ?? "" : "";

        var assets = new List<UpdateAsset>();
        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsEl.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                var url = item.TryGetProperty("url", out var urlEl) ? urlEl.GetString() ?? "" : "";
                var size = item.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out var value) ? value : 0;
                var sha256 = item.TryGetProperty("sha256", out var shaEl) ? shaEl.GetString() ?? "" : "";

                // 多源下载：urls = [{ id, label, url }]（官方 / GitHub / GitHub 加速）。
                var alt = new List<string>();
                if (item.TryGetProperty("urls", out var urlsEl) && urlsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var source in urlsEl.EnumerateArray())
                    {
                        var candidate = source.ValueKind == JsonValueKind.String
                            ? source.GetString()
                            : source.TryGetProperty("url", out var sourceUrl) ? sourceUrl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(candidate) &&
                            !string.Equals(candidate, url, StringComparison.OrdinalIgnoreCase) &&
                            !alt.Contains(candidate!, StringComparer.OrdinalIgnoreCase))
                        {
                            alt.Add(candidate!);
                        }
                    }
                }

                if (name.Length > 0 && url.Length > 0)
                    assets.Add(new UpdateAsset(name, url, size, alt.Count > 0 ? alt : null,
                        string.IsNullOrWhiteSpace(sha256) ? null : sha256));
            }
        }

        return new UpdateInfo(version, tag, notes, page, assets);
    }

    /// <summary>回退路径：GitHub API。可能被未认证配额限流（403）。</summary>
    private async Task<UpdateInfo?> CheckViaApiAsync(CancellationToken ct, bool? includeMirror = null)
    {
        var urls = new List<string>();
        var useMirror = includeMirror ?? UseMirror;
        if (useMirror && MirrorPrefix.Length > 0) urls.Add(MirrorPrefix + LatestApi);
        urls.Add(LatestApi);

        Exception? last = null;
        foreach (var url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var json = await HttpService.GetRawAsync(url, null, ct).ConfigureAwait(false);
                var info = Parse(json);
                if (info is null) continue;
                return IsNewer(info.Version) ? info : null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                last = new InvalidOperationException(
                    "GitHub 接口触发限流（未登录请求每小时 60 次）。请稍后再试，或把更新源切换成镜像。", ex);
                Log.Warn($"检查更新被限流：{url}", ex);
            }
            catch (Exception ex)
            {
                last = ex;
                Log.Warn($"检查更新失败：{url}", ex);
            }
        }

        throw new InvalidOperationException(
            "无法连接到更新服务器。" + (UseMirror ? "镜像不可用时可切换到 GitHub 官方源。" : "可在设置里切换到镜像源后重试。") +
            (last is null ? "" : $"\n{last.Message}"), last);
    }

    /// <summary>下载安装包到缓存目录；已存在且大小一致时直接复用。</summary>
    public async Task<string> DownloadInstallerAsync(UpdateInfo info, IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        var asset = info.Installer ?? throw new InvalidOperationException("该版本没有提供 Setup 安装包，可在 Releases 页面手动下载。");
        // 资产名来自网络（官网/GitHub 响应）：只接受纯文件名 + .exe，拒绝路径分隔符 / .. / 非法字符，防目录穿越写出。
        var safeName = (asset.Name ?? "").Trim();
        if (safeName.Length == 0 || safeName != Path.GetFileName(safeName) || safeName.Contains("..")
            || safeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || !safeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新包文件名不合法，已拒绝下载。");
        var dir = Path.Combine(ConfigService.CacheDirectory, "updates");
        Directory.CreateDirectory(dir);
        var target = Path.GetFullPath(Path.Combine(dir, safeName));
        var fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!target.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新包路径不合法，已拒绝下载。");
        // 官网更新清单始终提供 SHA-256：缺失即拒绝（不下载、不执行无法校验的安装包）。
        // GitHub Releases API 不提供 digest，GitHub 源在下面仅接受 https 链接，校验不了哈希时会有明确提示。
        if (UseOfficial && string.IsNullOrWhiteSpace(asset.Sha256))
            throw new InvalidOperationException("官网更新清单缺少 SHA-256 校验值，已拒绝下载。");

        if (File.Exists(target) && asset.Size > 0 && new FileInfo(target).Length == asset.Size)
        {
            var reusable = string.IsNullOrWhiteSpace(asset.Sha256) ? !UseOfficial : VerifySha256(target, asset.Sha256);
            if (reusable)
            {
                Log.Info($"更新包已存在，直接使用：{target}");
                return target;
            }
            Log.Warn("已下载的更新包 SHA-256 不匹配或缺少校验值，删除后重新下载。");
            try { File.Delete(target); } catch { }
        }

        var total = asset.Size;
        long done = 0;

        // 镜像坏了就回官方再试一次（DownloadFileAsync 自带 .part 续传，换源不会重下已完成的字节）。
        var candidates = new List<string>();
        if (UseMirror && MirrorPrefix.Length > 0) candidates.Add(MirrorPrefix + asset.Url);
        candidates.Add(asset.Url);
        // 官网更新源：官方（官网）→ GitHub → GitHub 加速，全部失败才报错。
        if (asset.AltUrls is { Count: > 0 }) candidates.AddRange(asset.AltUrls);

        Exception? last = null;
        foreach (var url in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // 只允许 https 下载源（拒绝 http / 非绝对地址），防止更新源被降级篡改。
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                last ??= new IOException("没有可用的 https 更新源");
                Log.Warn($"跳过非 https 或无效的更新源：{url}");
                continue;
            }
            try
            {
                await HttpService.DownloadFileAsync(url, target, n =>
                {
                    var value = Interlocked.Add(ref done, n);
                    progress?.Report(new InstallProgress
                    {
                        Stage = "下载更新",
                        Detail = total > 0
                            ? $"{value / 1024d / 1024:0.0} / {total / 1024d / 1024:0.0} MB"
                            : $"{value / 1024d / 1024:0.0} MB",
                        Fraction = total > 0 ? Math.Min(1, (double)value / total) : 0.5,
                        BytesDone = value,
                        BytesTotal = total
                    });
                }, ct, total).ConfigureAwait(false);

                // 完整性校验：有 sha256 时必须匹配；官网源缺少 sha256 已在上面拒绝；GitHub 源无 digest 时仅接受 https。
                // 不匹配就删掉并换下一个源（防下载源被篡改 / 文件损坏）。
                if (!string.IsNullOrWhiteSpace(asset.Sha256))
                {
                    if (!VerifySha256(target, asset.Sha256))
                    {
                        try { File.Delete(target); } catch { }
                        throw new IOException("SHA-256 校验失败，已删除下载的文件");
                    }
                }
                else if (UseOfficial)
                {
                    try { File.Delete(target); } catch { }
                    throw new IOException("更新包缺少 SHA-256 校验值，已拒绝使用");
                }

                last = null;
                break;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                Log.Warn($"下载更新包失败，换下一个源重试：{url}", ex);
            }
        }

        if (last is not null)
            throw new InvalidOperationException($"下载更新包失败：{last.Message}", last);

        return target;
    }

    /// <summary>删除未下载完成的更新包残片（用户取消后调用）。</summary>
    public void CleanupPartial()
    {
        try
        {
            var dir = Path.Combine(ConfigService.CacheDirectory, "updates");
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "*.part"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("清理更新包残片失败", ex);
        }
    }

    private static UpdateInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
        var version = tag.TrimStart('v', 'V');
        if (string.IsNullOrWhiteSpace(version)) return null;
        return ParseReleaseElement(root, tag, version);
    }

    /// <summary>从 releases 列表（含 Pre-release）里取版本号最大的一个（排除 draft）。</summary>
    private static UpdateInfo? ParseLatestFromReleases(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        UpdateInfo? best = null;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True) continue;
            var tag = item.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            var version = tag.TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(version)) continue;
            var info = ParseReleaseElement(item, tag, version);
            if (info is null) continue;
            if (best is null || VersionComparer.Compare(version, best.Version) > 0) best = info;
        }
        return best;
    }

    private static UpdateInfo? ParseReleaseElement(JsonElement root, string tag, string version)
    {
        var notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
        var page = root.TryGetProperty("html_url", out var pageEl) ? pageEl.GetString() ?? "" : "";

        var assets = new List<UpdateAsset>();
        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsEl.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                var url = item.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() ?? "" : "";
                var size = item.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out var value) ? value : 0;
                // GitHub API 的 digest 形如 "sha256:<hex>"。
                var digest = item.TryGetProperty("digest", out var digestEl) ? digestEl.GetString() ?? "" : "";
                var sha256 = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                    ? digest.Substring("sha256:".Length).Trim()
                    : null;
                if (name.Length > 0 && url.Length > 0)
                    assets.Add(new UpdateAsset(name, url, size, null, string.IsNullOrWhiteSpace(sha256) ? null : sha256));
            }
        }

        return new UpdateInfo(version, tag, notes, page, assets);
    }

    /// <summary>核对文件的 SHA-256（流式，不整读进内存）。</summary>
    private static bool VerifySha256(string path, string expected)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(SHA256.HashData(stream));
            return actual.Equals(expected.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warn($"计算 SHA-256 失败：{path}", ex);
            return false;
        }
    }

    private static bool IsNewer(string remote) => VersionComparer.IsNewer(remote, AppInfo.Version);
}
