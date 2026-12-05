using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>发布资产（安装包 / 便携包）。</summary>
public sealed record UpdateAsset(string Name, string Url, long Size);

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

    private readonly ConfigService _config;

    public UpdateService(ConfigService config) => _config = config;

    public string CurrentVersion => AppInfo.Version;

    private bool UseMirror =>
        string.Equals(_config.Settings.UpdateSource, "Mirror", StringComparison.OrdinalIgnoreCase);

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
    /// </summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        var urls = new List<string>();
        if (UseMirror) urls.Add(Map(LatestApi));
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
            catch (Exception ex)
            {
                last = ex;
                Log.Warn($"检查更新失败：{url}", ex);
            }
        }

        throw new InvalidOperationException(
            "无法连接到更新服务器。" + (UseMirror ? "镜像不可用时可切换到 GitHub 官方源。" : "可在设置里切换到镜像源后重试。") +
            (last is null ? "" : $"\n{last.Message}"));
    }

    /// <summary>下载安装包到缓存目录；已存在且大小一致时直接复用。</summary>
    public async Task<string> DownloadInstallerAsync(UpdateInfo info, IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        var asset = info.Installer ?? throw new InvalidOperationException("该版本没有提供 Setup 安装包，可在 Releases 页面手动下载。");
        var dir = Path.Combine(ConfigService.CacheDirectory, "updates");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, asset.Name);

        if (File.Exists(target) && asset.Size > 0 && new FileInfo(target).Length == asset.Size)
        {
            Log.Info($"更新包已存在，直接使用：{target}");
            return target;
        }

        var url = Map(asset.Url);
        var total = asset.Size;
        long done = 0;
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
                if (name.Length > 0 && url.Length > 0) assets.Add(new UpdateAsset(name, url, size));
            }
        }

        return new UpdateInfo(version, tag, notes, page, assets);
    }

    private static bool IsNewer(string remote)
    {
        if (!Version.TryParse(remote, out var remoteVersion)) return false;
        if (!Version.TryParse(AppInfo.Version, out var localVersion)) return true;
        return remoteVersion > localVersion;
    }
}
