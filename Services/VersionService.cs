using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicLauncher.Models;

namespace MicLauncher.Services;

public sealed class InstallProgress
{
    public string Stage { get; init; } = "";
    public string Detail { get; init; } = "";
    public double Fraction { get; init; }
    public long BytesDone { get; init; }
    public long BytesTotal { get; init; }
    public double BytesPerSecond { get; init; }
}

/// <summary>
/// 版本资源同步结果。<see cref="Added"/> 是本次复制进版本目录的资源，
/// <see cref="Removed"/> 是从版本目录卸载的资源（全局目录不受影响）。
/// </summary>
public sealed record ResourceSyncResult(IReadOnlyList<string> Added, IReadOnlyList<string> Removed);

/// <summary>一次资源改动的结果（卸载数 / 纳入数）。</summary>
public sealed record ResourceChangeResult(int Removed, int Added);

public sealed class ResolvedVersion
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "release";
    public string MainClass { get; set; } = "";
    public string JarId { get; set; } = "";
    public string ClientJar { get; set; } = "";
    public DownloadInfo? ClientDownload { get; set; }
    public string VersionDirectory { get; set; } = "";
    public string AssetsId { get; set; } = "legacy";
    public AssetIndexInfo? AssetIndex { get; set; }
    public int JavaMajor { get; set; } = 8;
    public List<Library> Libraries { get; set; } = new();
    public List<VersionArgument> GameArguments { get; set; } = new();
    public List<VersionArgument> JvmArguments { get; set; } = new();
    public string? MinecraftArguments { get; set; }
    public LoggingClient? Logging { get; set; }
    public string? LoggingPath { get; set; }
    public string? InheritsFrom { get; set; }
    public DateTime ReleaseTime { get; set; }
}

public static class RuleEvaluator
{
    public static bool IsAllowed(IEnumerable<Rule>? rules, IReadOnlyDictionary<string, bool>? features = null)
    {
        if (rules is null) return true;
        var list = rules.ToList();
        if (list.Count == 0) return true;
        var allowed = false;
        foreach (var rule in list)
        {
            if (!Matches(rule, features)) continue;
            allowed = string.Equals(rule.Action, "allow", StringComparison.OrdinalIgnoreCase);
        }
        return allowed;
    }

    private static bool Matches(Rule rule, IReadOnlyDictionary<string, bool>? features = null)
    {
        if (rule.Os is not null)
        {
            if (!string.IsNullOrWhiteSpace(rule.Os.Name) &&
                !rule.Os.Name.Equals("windows", StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(rule.Os.Arch))
            {
                var arch = rule.Os.Arch;
                var is64 = Environment.Is64BitOperatingSystem;
                if (arch.EndsWith("64", StringComparison.OrdinalIgnoreCase) && !is64) return false;
                if (arch.EndsWith("86", StringComparison.OrdinalIgnoreCase) && is64) return false;
            }
            if (!string.IsNullOrWhiteSpace(rule.Os.Version))
            {
                try
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(Environment.OSVersion.VersionString, rule.Os.Version))
                        return false;
                }
                catch { }
            }
        }

        if (rule.Features is not null)
        {
            foreach (var feature in rule.Features)
            {
                // 启动期 features（如 quick play、demo、custom resolution）：未显式启用的一律视为 false。
                // 之前一律把 true 的 feature 当作不匹配，导致 1.20+ 的 --quickPlayMultiplayer 参数被过滤。
                var enabled = features is not null && features.TryGetValue(feature.Key, out var v) && v;
                if (feature.Value != enabled) return false;
            }
        }

        return true;
    }
}

public sealed class VersionService
{
    // 正在安装的版本（key = 基础版本 id）：同一版本已有安装任务时直接报错，不启动第二次下载。
    private static readonly ConcurrentDictionary<string, byte> ActiveInstalls = new(StringComparer.OrdinalIgnoreCase);
    // 同一异步调用链内的重入（如 Fabric 安装 → InstallVanillaAsync 安装同一个基础版本）直接放行。
    private static readonly AsyncLocal<HashSet<string>?> HeldInstalls = new();

    private static IDisposable BeginInstall(string versionKey, string displayName)
    {
        var key = (versionKey ?? "").Trim().ToLowerInvariant();
        var held = HeldInstalls.Value;
        if (held is not null && held.Contains(key)) return NoopDisposable.Instance;
        if (!ActiveInstalls.TryAdd(key, 0))
            throw new InstallInProgressException(displayName);
        held ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        held.Add(key);
        HeldInstalls.Value = held;
        return new InstallLease(key, held);
    }

    private sealed class InstallLease : IDisposable
    {
        private readonly string _key;
        private readonly HashSet<string> _held;
        private int _disposed;
        public InstallLease(string key, HashSet<string> held) { _key = key; _held = held; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            ActiveInstalls.TryRemove(_key, out _);
            lock (_held) _held.Remove(_key);
            if (_held.Count == 0) HeldInstalls.Value = null;
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private readonly ConfigService _config;
    private readonly Dictionary<string, (VersionManifest Manifest, DateTime Fetched)> _manifests = new();
    private readonly object _manifestGate = new();

    private readonly JavaService? _java;

    public VersionService(ConfigService config, JavaService? java = null)
    {
        _config = config;
        _java = java;
    }

    public string MinecraftDirectory => _config.Settings.GameDirectory;
    private string VersionsDirectory => Path.Combine(MinecraftDirectory, "versions");
    private string LibrariesDirectory => Path.Combine(MinecraftDirectory, "libraries");
    private string AssetsDirectory => Path.Combine(MinecraftDirectory, "assets");
    private bool UseMirror => _config.Settings.DownloadSource == "BMCLAPI";

    public async Task<VersionManifest> GetManifestAsync(bool force = false, CancellationToken ct = default)
    {
        var source = _config.Settings.DownloadSource;
        lock (_manifestGate)
        {
            if (!force && _manifests.TryGetValue(source, out var cached) &&
                DateTime.UtcNow - cached.Fetched < TimeSpan.FromMinutes(20))
                return cached.Manifest;
        }

        // piston-meta 偶发 502；launchermeta 是 Mojang 的旧清单域名（内容相同）且通常仍可用，放在首位。
        // BMCLAPI 源先走镜像，失败再回退 Mojang 两个域名。
        var urls = source == "BMCLAPI"
            ? new[]
            {
                "https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json",
                "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json",
                "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json"
            }
            : new[]
            {
                "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json",
                "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json"
            };

        Exception? last = null;
        foreach (var url in urls)
        {
            try
            {
                var manifest = await HttpService.GetJsonAsync<VersionManifest>(url, ct).ConfigureAwait(false);
                if (manifest.Versions.Count == 0) throw new InvalidOperationException("版本清单为空。");
                lock (_manifestGate) _manifests[source] = (manifest, DateTime.UtcNow);
                SaveManifestCache(manifest);
                return manifest;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex;
                Log.Warn($"获取版本清单失败：{url}", ex);
            }
        }

        // 所有在线源都失败：退回上次成功获取后写入磁盘的清单缓存（允许过期），
        // 这样离线 / 镜像故障时仍能识别服务器版本并展开区间里的全部版本。
        var disk = TryLoadManifestCache();
        if (disk is not null)
        {
            lock (_manifestGate) _manifests[source] = (disk, DateTime.UtcNow);
            Log.Info($"版本清单在线获取失败，已使用本地缓存（{disk.Versions.Count} 个版本）");
            return disk;
        }
        throw new InvalidOperationException("无法获取 Minecraft 版本清单，请检查网络或切换下载源。", last);
    }

    private static string ManifestCacheFile => Path.Combine(ConfigService.CacheDirectory, "version_manifest_v2.json");

    private static void SaveManifestCache(VersionManifest manifest)
    {
        try
        {
            Directory.CreateDirectory(ConfigService.CacheDirectory);
            var json = JsonSerializer.Serialize(manifest);
            var tmp = ManifestCacheFile + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, ManifestCacheFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn("写入版本清单缓存失败", ex);
        }
    }

    private static VersionManifest? TryLoadManifestCache()
    {
        try
        {
            if (!File.Exists(ManifestCacheFile)) return null;
            var manifest = JsonSerializer.Deserialize<VersionManifest>(
                File.ReadAllText(ManifestCacheFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return manifest is { Versions.Count: > 0 } ? manifest : null;
        }
        catch (Exception ex)
        {
            Log.Warn("读取版本清单缓存失败", ex);
            return null;
        }
    }

    public async Task<VersionSummary> FindSummaryAsync(string id, CancellationToken ct = default)
    {
        var manifest = await GetManifestAsync(false, ct).ConfigureAwait(false);
        return manifest.Versions.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException($"版本清单中找不到 {id}。");
    }

    public async Task<List<FabricLoaderInfo>> GetFabricLoadersAsync(string gameVersion, CancellationToken ct = default)
    {
        var url = $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(gameVersion)}";
        var list = await HttpService.GetJsonAsync<List<FabricLoaderInfo>>(url, ct).ConfigureAwait(false);
        return list.Where(x => x.Loader is not null).ToList();
    }

    public async Task<VersionDetail> GetVersionDetailAsync(VersionSummary summary, CancellationToken ct = default)
    {
        var detail = await HttpService.GetJsonAsync<VersionDetail>(summary.Url, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(detail.Id)) detail.Id = summary.Id;
        return detail;
    }

    /// <summary>
    /// 原版底座是否**真正**装好：json 与客户端 jar 都在。
    /// 只看 json 会把"下载中途取消留下的半成品"误判为已安装，
    /// 连带让继承它的加载器 / 整合包版本因为找不到 jar 而从版本列表里消失。
    /// </summary>
    private static bool HasVanillaBase(string vanillaDir, string gameVersion)
        => File.Exists(Path.Combine(vanillaDir, gameVersion + ".json"))
           && File.Exists(Path.Combine(vanillaDir, gameVersion + ".jar"));

    public async Task InstallVanillaAsync(VersionSummary summary, IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        using var installSlot = BeginInstall(summary.Id, summary.Id);
        var id = summary.Id;
        var versionDir = Path.Combine(VersionsDirectory, id);
        var jsonPath = Path.Combine(versionDir, id + ".json");
        Directory.CreateDirectory(versionDir);
        MarkInstalling(versionDir);
        Log.Info($"开始安装原版 {id}（来源：{_config.Settings.DownloadSource}）");

        var reporter = new ProgressReporter(progress);
        reporter.Report("准备安装", "正在获取版本元数据…", 0.01, 0, 0);

        var rawJson = await HttpService.GetRawAsync(summary.Url, null, ct).ConfigureAwait(false);
        var detail = JsonSerializer.Deserialize<VersionDetail>(rawJson)
                     ?? throw new InvalidOperationException("版本 JSON 格式无效。");
        await File.WriteAllTextAsync(jsonPath, rawJson, Encoding.UTF8, ct).ConfigureAwait(false);
        reporter.Report("版本信息", "已写入版本清单", 0.04, 0, 0);

        long totalClient = detail.Downloads?.Client?.Size ?? 0;
        long totalLibraries = detail.Libraries.Where(x => RuleEvaluator.IsAllowed(x.Rules))
            .Sum(x => x.Downloads?.Artifact?.Size ?? 0);
        reporter.SetEstimatedBytes(totalClient + totalLibraries);

        // Client jar
        if (detail.Downloads?.Client is { } client && !string.IsNullOrWhiteSpace(client.Url))
        {
            var clientPath = Path.Combine(versionDir, id + ".jar");
            await DownloadFilesAsync(new List<DownloadTask>
            {
                new(client.Url, clientPath, client.Size, client.Sha1, "客户端")
            }, "下载客户端", 0.05, 0.20, reporter, ct).ConfigureAwait(false);
        }

        // Libraries (including native classifiers)
        var libTasks = new List<DownloadTask>();
        foreach (var library in detail.Libraries.Where(x => RuleEvaluator.IsAllowed(x.Rules)))
        {
            var artifact = library.Downloads?.Artifact;
            var path = artifact?.Path ?? library.MavenPath;
            if (!string.IsNullOrWhiteSpace(artifact?.Url))
            {
                libTasks.Add(new DownloadTask(artifact.Url, Path.Combine(LibrariesDirectory, path.Replace('/', '\\')),
                    artifact.Size, artifact.Sha1, "运行库"));
            }
            else if (!string.IsNullOrWhiteSpace(library.Url))
            {
                var url = library.Url.TrimEnd('/') + "/" + path;
                libTasks.Add(new DownloadTask(url, Path.Combine(LibrariesDirectory, path.Replace('/', '\\')), 0, "",
                    "运行库"));
            }

            if (library.Natives is not null && library.Natives.TryGetValue("windows", out var classifier))
            {
                classifier = classifier.Replace("${arch}", Environment.Is64BitOperatingSystem ? "64" : "32");
                var native = library.Downloads?.Classifiers != null &&
                             library.Downloads.Classifiers.TryGetValue(classifier, out var info)
                    ? info
                    : null;
                if (native is not null && !string.IsNullOrWhiteSpace(native.Url))
                {
                    var nativePath = native.Path ?? MavenPathWithClassifier(library.Name, classifier);
                    libTasks.Add(new DownloadTask(native.Url,
                        Path.Combine(LibrariesDirectory, nativePath.Replace('/', '\\')), native.Size, native.Sha1,
                        "本地库"));
                }
                else if (string.IsNullOrWhiteSpace(library.Url) ||
                         library.Url.Contains("libraries.minecraft.net", StringComparison.OrdinalIgnoreCase))
                {
                    var nativePath = MavenPathWithClassifier(library.Name, classifier);
                    var baseUrl = UseMirror
                        ? "https://bmclapi2.bangbang93.com/maven/"
                        : "https://libraries.minecraft.net/";
                    libTasks.Add(new DownloadTask(baseUrl + nativePath,
                        Path.Combine(LibrariesDirectory, nativePath.Replace('/', '\\')), 0, "", "本地库"));
                }
            }
        }

        await DownloadFilesAsync(libTasks, "下载运行库", 0.20, 0.38, reporter, ct).ConfigureAwait(false);

        // Asset index + objects
        if (detail.AssetIndex is { } index && !string.IsNullOrWhiteSpace(index.Url))
        {
            var indexPath = Path.Combine(AssetsDirectory, "indexes", index.Id + ".json");
            await DownloadFilesAsync(new List<DownloadTask>
            {
                new(index.Url, indexPath, index.Size, index.Sha1, "资源索引")
            }, "获取资源索引", 0.38, 0.41, reporter, ct).ConfigureAwait(false);

            var assetJson = await File.ReadAllTextAsync(indexPath, ct).ConfigureAwait(false);
            var assetIndex = JsonSerializer.Deserialize<AssetIndex>(assetJson) ??
                             throw new InvalidOperationException("资源索引格式无效。");
            var assetTasks = new List<DownloadTask>(assetIndex.Objects.Count);
            foreach (var obj in assetIndex.Objects.Values)
            {
                if (string.IsNullOrWhiteSpace(obj.Hash)) continue;
                var sub = obj.Hash[..2];
                var root = UseMirror
                    ? "https://bmclapi2.bangbang93.com/assets/"
                    : "https://resources.download.minecraft.net/";
                assetTasks.Add(new DownloadTask($"{root}{sub}/{obj.Hash}",
                    Path.Combine(AssetsDirectory, "objects", sub, obj.Hash), obj.Size, obj.Hash, "资源文件"));
            }

            reporter.SetEstimatedBytes(totalClient + totalLibraries + assetTasks.Sum(x => x.Size));
            await DownloadFilesAsync(assetTasks, "下载游戏资源", 0.41, 0.97, reporter, ct,
                verifyHash: false).ConfigureAwait(false);
        }

        // Logging configuration
        if (detail.Logging?.Client?.File is { } logFile && !string.IsNullOrWhiteSpace(logFile.Url))
        {
            var logPath = Path.Combine(versionDir, logFile.Id);
            await DownloadFilesAsync(new List<DownloadTask>
            {
                new(logFile.Url, logPath, logFile.Size, logFile.Sha1, "日志配置")
            }, "下载日志配置", 0.97, 1.0, reporter, ct).ConfigureAwait(false);
        }

        MarkComplete(versionDir);
        reporter.Report("安装完成", $"{id} 已准备就绪", 1.0, reporter.BytesDone, reporter.BytesTotal);
        Log.Info($"原版 {id} 安装完成。");
    }

    public async Task<InstalledVersion> InstallFabricAsync(string gameVersion, string? loaderVersion,
        IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        using var installSlot = BeginInstall(gameVersion, gameVersion);
        var reporter = new ProgressReporter(progress);
        reporter.Report("准备 Fabric", "正在获取加载器版本…", 0.01, 0, 0);
        var loaders = await GetFabricLoadersAsync(gameVersion, ct).ConfigureAwait(false);
        var loader = loaderVersion is not null
            ? loaders.FirstOrDefault(x => x.Loader!.Version == loaderVersion)
            : loaders.FirstOrDefault(x => x.Loader!.Stable) ?? loaders.FirstOrDefault();
        if (loader is null) throw new InvalidOperationException($"没有找到可用于 {gameVersion} 的 Fabric 加载器。");

        var summary = await FindSummaryAsync(gameVersion, ct).ConfigureAwait(false);
        var vanillaDir = Path.Combine(VersionsDirectory, gameVersion);
        // 不能只看 json 在不在：下载中途取消会留下"只有 json、没有 jar"的半成品，
        // 之后继承它的加载器与整合包版本都会因为找不到客户端 jar 而从列表里消失。
        if (!HasVanillaBase(vanillaDir, gameVersion))
        {
            await InstallVanillaAsync(summary, new Progress<InstallProgress>(p =>
            {
                reporter.Report("安装原版 " + gameVersion, p.Detail, p.Fraction * 0.78, p.BytesDone, p.BytesTotal);
            }), ct).ConfigureAwait(false);
        }

        reporter.Report("获取 Fabric 配置", "正在请求加载器档案…", 0.79, 0, 0);
        var url = $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(gameVersion)}/" +
                  $"{Uri.EscapeDataString(loader.Loader!.Version)}/profile/json";
        var profileJson = await HttpService.GetRawAsync(url, null, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(profileJson);
        var profileId = doc.RootElement.TryGetProperty("id", out var idEl)
            ? idEl.GetString()
            : $"fabric-loader-{loader.Loader.Version}-{gameVersion}";
        profileId ??= $"fabric-loader-{loader.Loader.Version}-{gameVersion}";
        var detail = JsonSerializer.Deserialize<VersionDetail>(profileJson)
                     ?? throw new InvalidOperationException("Fabric 返回了无效的版本档案。");

        var versionDir = Path.Combine(VersionsDirectory, profileId);
        Directory.CreateDirectory(versionDir);
        MarkInstalling(versionDir);
        await File.WriteAllTextAsync(Path.Combine(versionDir, profileId + ".json"), profileJson, Encoding.UTF8, ct)
            .ConfigureAwait(false);

        var tasks = new List<DownloadTask>();
        foreach (var library in detail.Libraries.Where(x => RuleEvaluator.IsAllowed(x.Rules)))
        {
            var artifact = library.Downloads?.Artifact;
            var path = artifact?.Path ?? library.MavenPath;
            var baseUrl = library.Url;
            if (string.IsNullOrWhiteSpace(baseUrl) && artifact is not null) baseUrl = artifact.Url;
            if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://maven.fabricmc.net/";
            if (artifact?.Url is { Length: > 0 } direct)
                tasks.Add(new DownloadTask(direct, Path.Combine(LibrariesDirectory, path.Replace('/', '\\')),
                    artifact.Size, artifact.Sha1, "Fabric 运行库"));
            else
                tasks.Add(new DownloadTask(baseUrl.TrimEnd('/') + "/" + path,
                    Path.Combine(LibrariesDirectory, path.Replace('/', '\\')), artifact?.Size ?? 0,
                    artifact?.Sha1 ?? "", "Fabric 运行库"));
        }

        reporter.SetEstimatedBytes(tasks.Sum(x => x.Size));
        await DownloadFilesAsync(tasks, "下载 Fabric 运行库", 0.80, 0.99, reporter, ct).ConfigureAwait(false);
        MarkComplete(versionDir);
        reporter.Report("安装完成", $"Fabric {loader.Loader.Version} 已安装", 1.0, reporter.BytesDone, reporter.BytesTotal);
        Log.Info($"Fabric {loader.Loader.Version} / {gameVersion} 安装完成。");
        return (await ScanInstalledAsync(ct).ConfigureAwait(false)).FirstOrDefault(x => x.Id == profileId)
               ?? new InstalledVersion
               {
                   Id = profileId, DisplayName = profileId, Loader = "Fabric", InheritsFrom = gameVersion,
                   VersionJson = Path.Combine(versionDir, profileId + ".json")
               };
    }

    /// <summary>
    /// PCL-style pre-launch completion: verify client, libraries and every asset object,
    /// downloading only what is missing before the game starts.
    /// </summary>
    public async Task EnsureFilesAsync(InstalledVersion version, IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        var reporter = new ProgressReporter(progress);
        reporter.Report("检查游戏文件", "正在解析版本…", 0.01, 0, 0);
        var resolved = await ResolveAsync(version.Id, ct).ConfigureAwait(false);

        try
        {
            var client = resolved.ClientDownload;
            if (!ValidDownload(resolved.ClientJar, client?.Size ?? 0, client?.Sha1))
            {
                if (client is null || string.IsNullOrWhiteSpace(client.Url))
                {
                    var baseSummary = await FindSummaryAsync(resolved.JarId, ct).ConfigureAwait(false);
                    var baseDetail = await GetVersionDetailAsync(baseSummary, ct).ConfigureAwait(false);
                    client = baseDetail.Downloads?.Client;
                }
                if (client is null || string.IsNullOrWhiteSpace(client.Url))
                    throw new InvalidOperationException("版本缺少客户端下载信息，无法补全。");
                await DownloadFilesAsync(new List<DownloadTask>
                {
                    new(client.Url, resolved.ClientJar, client.Size, client.Sha1, "客户端")
                }, "补全客户端", 0.02, 0.12, reporter, ct).ConfigureAwait(false);
            }

            var libraryTasks = new List<DownloadTask>();
            foreach (var library in resolved.Libraries.Where(x => RuleEvaluator.IsAllowed(x.Rules)))
            {
                var artifact = library.Downloads?.Artifact;
                var path = artifact?.Path ?? library.MavenPath;
                var destination = Path.Combine(LibrariesDirectory, path.Replace('/', '\\'));
                if (!ValidDownload(destination, artifact?.Size ?? 0, artifact?.Sha1))
                {
                    var url = artifact?.Url;
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        var baseUrl = library.Url?.TrimEnd('/');
                        if (string.IsNullOrWhiteSpace(baseUrl))
                            baseUrl = UseMirror
                                ? "https://bmclapi2.bangbang93.com/maven"
                                : "https://libraries.minecraft.net";
                        url = baseUrl + "/" + path;
                    }
                    libraryTasks.Add(new DownloadTask(url, destination, artifact?.Size ?? 0,
                        artifact?.Sha1 ?? "", "运行库"));
                }

                if (library.Natives is not null && library.Natives.TryGetValue("windows", out var classifier))
                {
                    classifier = classifier.Replace("${arch}", Environment.Is64BitOperatingSystem ? "64" : "32");
                    var native = library.Downloads?.Classifiers != null &&
                                 library.Downloads.Classifiers.TryGetValue(classifier, out var nativeInfo)
                        ? nativeInfo
                        : null;
                    var nativePath = native?.Path ?? MavenPathWithClassifier(library.Name, classifier);
                    var nativeDest = Path.Combine(LibrariesDirectory, nativePath.Replace('/', '\\'));
                    if (!ValidDownload(nativeDest, native?.Size ?? 0, native?.Sha1))
                    {
                        var nativeUrl = native?.Url;
                        if (string.IsNullOrWhiteSpace(nativeUrl))
                        {
                            var baseUrl = UseMirror
                                ? "https://bmclapi2.bangbang93.com/maven"
                                : "https://libraries.minecraft.net";
                            nativeUrl = baseUrl + "/" + nativePath;
                        }
                        libraryTasks.Add(new DownloadTask(nativeUrl, nativeDest, native?.Size ?? 0,
                            native?.Sha1 ?? "", "本地库"));
                    }
                }
            }

            reporter.SetEstimatedBytes(libraryTasks.Sum(x => x.Size));
            await DownloadFilesAsync(libraryTasks, "检查运行库", 0.12, 0.44, reporter, ct).ConfigureAwait(false);

            if (resolved.AssetIndex is { } index && !string.IsNullOrWhiteSpace(index.Id))
            {
                var indexPath = Path.Combine(AssetsDirectory, "indexes", index.Id + ".json");
                if (!File.Exists(indexPath))
                {
                    if (string.IsNullOrWhiteSpace(index.Url))
                        throw new InvalidOperationException("缺少资源索引下载地址，无法补全资源。");
                    await DownloadFilesAsync(new List<DownloadTask>
                    {
                        new(index.Url, indexPath, index.Size, index.Sha1, "资源索引")
                    }, "补全资源索引", 0.44, 0.5, reporter, ct).ConfigureAwait(false);
                }

                if (File.Exists(indexPath))
                {
                    var assetIndex = JsonSerializer.Deserialize<AssetIndex>(
                        await File.ReadAllTextAsync(indexPath, ct).ConfigureAwait(false));
                    if (assetIndex is null) throw new InvalidOperationException("资源索引格式无效。");
                    var assetTasks = new List<DownloadTask>(assetIndex.Objects.Count);
                    foreach (var obj in assetIndex.Objects.Values)
                    {
                        if (string.IsNullOrWhiteSpace(obj.Hash)) continue;
                        var sub = obj.Hash[..2];
                        var root = UseMirror
                            ? "https://bmclapi2.bangbang93.com/assets/"
                            : "https://resources.download.minecraft.net/";
                        var destination = Path.Combine(AssetsDirectory, "objects", sub, obj.Hash);
                        if (!File.Exists(destination) || new FileInfo(destination).Length != obj.Size)
                            assetTasks.Add(new DownloadTask($"{root}{sub}/{obj.Hash}", destination, obj.Size,
                                obj.Hash, "资源文件"));
                    }

                    reporter.SetEstimatedBytes(assetTasks.Sum(x => x.Size));
                    await DownloadFilesAsync(assetTasks, "检查游戏资源", 0.5, 0.98, reporter, ct,
                        verifyHash: false).ConfigureAwait(false);
                }
            }

            if (!string.IsNullOrWhiteSpace(resolved.LoggingPath) && !File.Exists(resolved.LoggingPath) &&
                resolved.Logging?.File is { } logFile && !string.IsNullOrWhiteSpace(logFile.Url))
            {
                await DownloadFilesAsync(new List<DownloadTask>
                {
                    new(logFile.Url, resolved.LoggingPath, logFile.Size, logFile.Sha1, "日志配置")
                }, "补全日志配置", 0.98, 1.0, reporter, ct).ConfigureAwait(false);
            }

            reporter.Report("检查完成", "游戏文件完整", 1.0, reporter.BytesDone, reporter.BytesTotal);
        }
        catch
        {
            throw;
        }
    }

    public async Task<List<LoaderVersionInfo>> GetForgeVersionsAsync(string mcVersion, CancellationToken ct = default)
    {
        var result = new List<LoaderVersionInfo>();
        try
        {
            var json = await HttpService.GetRawAsync(
                "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json", null, ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("promos", out var promos)) return result;
            foreach (var key in new[] { mcVersion + "-recommended", mcVersion + "-latest" })
            {
                if (!promos.TryGetProperty(key, out var value)) continue;
                var version = value.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(version) || result.Any(x => x.Version == version)) continue;
                result.Add(new LoaderVersionInfo
                {
                    Version = version,
                    Label = $"Forge {version}" + (key.EndsWith("-recommended") ? "  ·  推荐" : "  ·  最新"),
                    Stable = key.EndsWith("-recommended")
                });
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"获取 Forge 版本失败：{mcVersion}", ex);
        }
        return result;
    }

    public async Task<List<LoaderVersionInfo>> GetNeoForgeVersionsAsync(string mcVersion, CancellationToken ct = default)
    {
        var result = new List<LoaderVersionInfo>();
        try
        {
            var parts = mcVersion.Split('.');
            if (parts.Length < 2) return result;
            var prefix = parts[0] == "1" && parts.Length >= 3
                ? $"{parts[1]}.{parts[2]}."
                : $"{parts[0]}.{parts[1]}.";
            var json = await HttpService.GetRawAsync(
                "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/neoforge", null, ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("versions", out var versions)) return result;
            foreach (var item in versions.EnumerateArray())
            {
                var version = item.GetString() ?? "";
                if (!version.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new LoaderVersionInfo { Version = version, Label = $"NeoForge {version}", Stable = true });
            }
            if (result.Count == 0)
            {
                var xml = await HttpService.GetRawAsync(
                    "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml", null, ct)
                    .ConfigureAwait(false);
                foreach (System.Text.RegularExpressions.Match match in
                         System.Text.RegularExpressions.Regex.Matches(xml, "<version>([^<]+)</version>"))
                {
                    var version = match.Groups[1].Value.Trim();
                    if (!version.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    result.Add(new LoaderVersionInfo { Version = version, Label = $"NeoForge {version}", Stable = true });
                }
            }
            result = result.OrderByDescending(x => x.Version, StringComparer.OrdinalIgnoreCase).Take(20).ToList();
        }
        catch (Exception ex)
        {
            Log.Warn($"获取 NeoForge 版本失败：{mcVersion}", ex);
        }
        return result;
    }

    public async Task<List<LoaderVersionInfo>> GetQuiltLoadersAsync(string mcVersion, CancellationToken ct = default)
    {
        var result = new List<LoaderVersionInfo>();
        try
        {
            var url = $"https://meta.quiltmc.org/v3/versions/loader/{Uri.EscapeDataString(mcVersion)}";
            var json = await HttpService.GetRawAsync(url, null, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("loader", out var loader)) continue;
                var version = loader.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
                var stable = loader.TryGetProperty("stable", out var s) && s.GetBoolean();
                if (string.IsNullOrWhiteSpace(version)) continue;
                result.Add(new LoaderVersionInfo
                {
                    Version = version,
                    Label = $"Quilt {version}" + (stable ? "  ·  稳定版" : "  ·  测试版"),
                    Stable = stable
                });
            }
            result = result.OrderByDescending(x => x.Stable)
                .ThenByDescending(x => x.Version, StringComparer.OrdinalIgnoreCase).Take(30).ToList();
        }
        catch (Exception ex)
        {
            Log.Warn($"获取 Quilt 版本失败：{mcVersion}", ex);
        }
        return result;
    }

    public async Task<InstalledVersion> InstallQuiltAsync(string gameVersion, string loaderVersion,
        IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        using var installSlot = BeginInstall(gameVersion, gameVersion);
        var reporter = new ProgressReporter(progress);
        reporter.Report("准备 Quilt", "正在获取加载器档案…", 0.01, 0, 0);
        var summary = await FindSummaryAsync(gameVersion, ct).ConfigureAwait(false);
        var vanillaDir = Path.Combine(VersionsDirectory, gameVersion);
        if (!HasVanillaBase(vanillaDir, gameVersion))
            await InstallVanillaAsync(summary, new Progress<InstallProgress>(p =>
                reporter.Report("安装原版 " + gameVersion, p.Detail, p.Fraction * 0.78, p.BytesDone, p.BytesTotal)),
                ct).ConfigureAwait(false);

        var url = $"https://meta.quiltmc.org/v3/versions/loader/{Uri.EscapeDataString(gameVersion)}/" +
                  $"{Uri.EscapeDataString(loaderVersion)}/profile/json";
        var profileJson = await HttpService.GetRawAsync(url, null, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(profileJson);
        var profileId = doc.RootElement.TryGetProperty("id", out var idEl)
            ? idEl.GetString()
            : $"quilt-loader-{loaderVersion}-{gameVersion}";
        profileId ??= $"quilt-loader-{loaderVersion}-{gameVersion}";
        var detail = JsonSerializer.Deserialize<VersionDetail>(profileJson)
                     ?? throw new InvalidOperationException("Quilt 返回了无效的版本档案。");

        var versionDir = Path.Combine(VersionsDirectory, profileId);
        Directory.CreateDirectory(versionDir);
        MarkInstalling(versionDir);
        await File.WriteAllTextAsync(Path.Combine(versionDir, profileId + ".json"), profileJson, Encoding.UTF8, ct)
            .ConfigureAwait(false);

        var tasks = new List<DownloadTask>();
        foreach (var library in detail.Libraries.Where(x => RuleEvaluator.IsAllowed(x.Rules)))
        {
            var artifact = library.Downloads?.Artifact;
            var path = artifact?.Path ?? library.MavenPath;
            var baseUrl = library.Url;
            if (string.IsNullOrWhiteSpace(baseUrl) && artifact is not null) baseUrl = artifact.Url;
            if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://maven.quiltmc.org/repository/release/";
            if (artifact?.Url is { Length: > 0 } direct)
                tasks.Add(new DownloadTask(direct, Path.Combine(LibrariesDirectory, path.Replace('/', '\\')),
                    artifact.Size, artifact.Sha1, "Quilt 运行库"));
            else
                tasks.Add(new DownloadTask(baseUrl.TrimEnd('/') + "/" + path,
                    Path.Combine(LibrariesDirectory, path.Replace('/', '\\')), artifact?.Size ?? 0,
                    artifact?.Sha1 ?? "", "Quilt 运行库"));
        }
        reporter.SetEstimatedBytes(tasks.Sum(x => x.Size));
        await DownloadFilesAsync(tasks, "下载 Quilt 运行库", 0.80, 0.99, reporter, ct).ConfigureAwait(false);
        MarkComplete(versionDir);
        reporter.Report("安装完成", $"Quilt {loaderVersion} 已安装", 1.0, reporter.BytesDone, reporter.BytesTotal);
        return (await ScanInstalledAsync(ct).ConfigureAwait(false)).FirstOrDefault(x => x.Id == profileId)
               ?? new InstalledVersion
               {
                   Id = profileId, DisplayName = profileId, Loader = "Quilt", InheritsFrom = gameVersion,
                   VersionJson = Path.Combine(versionDir, profileId + ".json")
               };
    }

    public async Task<InstalledVersion> InstallForgeAsync(VersionSummary summary, string forgeVersion,
        IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
        => await InstallWithInstallerAsync(summary, "Forge", forgeVersion, ct, progress).ConfigureAwait(false);

    public async Task<InstalledVersion> InstallNeoForgeAsync(VersionSummary summary, string neoVersion,
        IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
        => await InstallWithInstallerAsync(summary, "NeoForge", neoVersion, ct, progress).ConfigureAwait(false);

    private async Task<InstalledVersion> InstallWithInstallerAsync(VersionSummary summary, string loader,
        string loaderVersion, CancellationToken ct, IProgress<InstallProgress>? progress)
    {
        using var installSlot = BeginInstall(summary.Id, summary.Id);
        var reporter = new ProgressReporter(progress);
        reporter.Report($"安装 {loader}", "正在准备基础版本…", 0.02, 0, 0);
        var versionJson = Path.Combine(VersionsDirectory, summary.Id, summary.Id + ".json");
        if (!File.Exists(versionJson))
            await InstallVanillaAsync(summary, new Progress<InstallProgress>(p =>
                reporter.Report("安装原版 " + summary.Id, p.Detail, p.Fraction * 0.5, p.BytesDone, p.BytesTotal)),
                ct).ConfigureAwait(false);

        var resolved = await ResolveAsync(summary.Id, ct).ConfigureAwait(false);
        var java = _java?.ChooseBest(resolved.JavaMajor, _config.Settings.JavaPath)
                   ?? throw new InvalidOperationException("没有可用的 Java，无法运行安装器。");

        var isNeo = loader == "NeoForge";
        var fileName = isNeo
            ? $"neoforge-{loaderVersion}-installer.jar"
            : $"forge-{summary.Id}-{loaderVersion}-installer.jar";
        var url = isNeo
            ? $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{loaderVersion}/{fileName}"
            : $"https://maven.minecraftforge.net/net/minecraftforge/forge/{summary.Id}-{loaderVersion}/{fileName}";
        var installer = Path.Combine(ConfigService.CacheDirectory, "installers", fileName);
        await DownloadFilesAsync(new List<DownloadTask>
        {
            new(url, installer, 0, "", loader + " 安装器")
        }, $"下载 {loader} 安装器", 0.5, 0.62, reporter, ct).ConfigureAwait(false);

        var profiles = Path.Combine(MinecraftDirectory, "launcher_profiles.json");
        if (!File.Exists(profiles))
            await File.WriteAllTextAsync(profiles,
                "{\"profiles\":{},\"settings\":{},\"version\":3}", Encoding.UTF8, ct).ConfigureAwait(false);

        reporter.Report($"正在运行 {loader} 安装器", "安装器会补齐自身运行库…", 0.65, 0, 0);
        var psi = new ProcessStartInfo(java.Path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = MinecraftDirectory
        };
        psi.ArgumentList.Add("-jar");
        psi.ArgumentList.Add(installer);
        psi.ArgumentList.Add("--installClient");
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动安装器。");
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        var exitTask = process.WaitForExitAsync(ct);
        var finished = await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromMinutes(15), ct)).ConfigureAwait(false);
        if (finished != exitTask)
        {
            try { process.Kill(true); } catch { }
            throw new TimeoutException($"{loader} 安装器运行超时。");
        }
        await exitTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"{loader} 安装器退出码 {process.ExitCode}。\r\n{output.ToString()[^Math.Min(2000, output.Length)..]}");

        var installed = (await ScanInstalledAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(x => x.InheritsFrom.Equals(summary.Id, StringComparison.OrdinalIgnoreCase) &&
                                 x.Loader.Equals(loader, StringComparison.OrdinalIgnoreCase));
        if (installed is null)
            throw new InvalidOperationException($"{loader} 安装器结束，但没有找到生成的版本。");
        MarkComplete(Path.Combine(VersionsDirectory, installed.Id));
        reporter.Report("安装完成", $"{loader} {loaderVersion} 已安装", 1.0, 0, 0);
        return installed;
    }

    /// <summary>
    /// Imports a Modrinth .mrpack and creates a dedicated version for it.
    /// The loader is installed first, then the pack's files and overrides are
    /// written into that version's isolated directory.
    /// </summary>
    public async Task<InstalledVersion> ImportModpackAsync(string packPath,
        IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        using var archive = ZipFile.OpenRead(packPath);
        if (archive.GetEntry("modrinth.index.json") is not null)
            return await ImportMrpackAsync(packPath, progress, ct).ConfigureAwait(false);
        if (archive.GetEntry("manifest.json") is not null)
            return await ImportCurseForgeAsync(packPath, progress, ct).ConfigureAwait(false);
        if (archive.GetEntry("mmc-pack.json") is not null)
            throw new InvalidOperationException(
                "这是 MultiMC/Prism 整合包。当前先支持 Modrinth 格式；MultiMC 导入下一步接。");
        throw new InvalidOperationException("无法识别的整合包：没有 modrinth.index.json、manifest.json 或 mmc-pack.json。");
    }

    private async Task<InstalledVersion> ImportCurseForgeAsync(string packPath,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var apiKey = CurseForgeCredentials.ApiKey;

        var reporter = new ProgressReporter(progress);
        reporter.Report("读取整合包", "正在解析 CurseForge manifest.json…", 0.01, 0, 0);
        using var zip = ZipFile.OpenRead(packPath);
        var manifestEntry = zip.GetEntry("manifest.json")
                            ?? throw new InvalidOperationException("压缩包缺少 manifest.json。");
        JsonDocument manifestDoc;
        using (var stream = manifestEntry.Open())
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            manifestDoc = JsonDocument.Parse(await reader.ReadToEndAsync(ct).ConfigureAwait(false));
        using var _ = manifestDoc;
        var root = manifestDoc.RootElement;
        if (!root.TryGetProperty("minecraft", out var minecraft) ||
            minecraft.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("manifest.json 缺少 minecraft 节点。");
        var mcVersion = GetString(minecraft, "version") ?? "";
        if (string.IsNullOrWhiteSpace(mcVersion))
            throw new InvalidOperationException("manifest.json 没有声明 Minecraft 版本。");

        var loaderLabel = "原版";
        var loaderVersion = "";
        if (minecraft.ValueKind == JsonValueKind.Object &&
            minecraft.TryGetProperty("modLoaders", out var loaders) &&
            loaders.ValueKind == JsonValueKind.Array)
        {
            var primary = loaders.EnumerateArray().FirstOrDefault(x =>
                x.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True);
            if (primary.ValueKind == JsonValueKind.Undefined && loaders.GetArrayLength() > 0)
                primary = loaders.EnumerateArray().First();
            var id = primary.ValueKind == JsonValueKind.Object ? GetString(primary, "id") ?? "" : "";
            var dash = id.IndexOf('-');
            if (dash > 0)
            {
                loaderLabel = id[..dash] switch
                {
                    "forge" => "Forge",
                    "neoforge" => "NeoForge",
                    "fabric" => "Fabric",
                    "quilt" => "Quilt",
                    _ => "原版"
                };
                loaderVersion = id[(dash + 1)..];
            }
        }

        var summary = await FindSummaryAsync(mcVersion, ct).ConfigureAwait(false);
        InstalledVersion baseVersion;
        if (loaderLabel == "Fabric" && !string.IsNullOrWhiteSpace(loaderVersion))
            baseVersion = await InstallFabricAsync(mcVersion, loaderVersion, new Progress<InstallProgress>(p =>
                reporter.Report("安装 Fabric", p.Detail, 0.02 + p.Fraction * 0.36, p.BytesDone, p.BytesTotal)), ct)
                .ConfigureAwait(false);
        else if (loaderLabel == "Quilt" && !string.IsNullOrWhiteSpace(loaderVersion))
            baseVersion = await InstallQuiltAsync(mcVersion, loaderVersion, new Progress<InstallProgress>(p =>
                reporter.Report("安装 Quilt", p.Detail, 0.02 + p.Fraction * 0.36, p.BytesDone, p.BytesTotal)), ct)
                .ConfigureAwait(false);
        else if (loaderLabel == "Forge" && !string.IsNullOrWhiteSpace(loaderVersion))
            baseVersion = await InstallForgeAsync(summary, loaderVersion, new Progress<InstallProgress>(p =>
                reporter.Report("安装 Forge", p.Detail, 0.02 + p.Fraction * 0.36, p.BytesDone, p.BytesTotal)), ct)
                .ConfigureAwait(false);
        else if (loaderLabel == "NeoForge" && !string.IsNullOrWhiteSpace(loaderVersion))
            baseVersion = await InstallNeoForgeAsync(summary, loaderVersion, new Progress<InstallProgress>(p =>
                reporter.Report("安装 NeoForge", p.Detail, 0.02 + p.Fraction * 0.36, p.BytesDone, p.BytesTotal)), ct)
                .ConfigureAwait(false);
        else
        {
            await InstallVanillaAsync(summary, new Progress<InstallProgress>(p =>
                reporter.Report("安装原版", p.Detail, 0.02 + p.Fraction * 0.36, p.BytesDone, p.BytesTotal)), ct)
                .ConfigureAwait(false);
            baseVersion = (await ScanInstalledAsync(ct).ConfigureAwait(false))
                .First(x => x.Id.Equals(mcVersion, StringComparison.OrdinalIgnoreCase));
        }

        var packName = GetString(root, "name") ?? Path.GetFileNameWithoutExtension(packPath);
        var installed = baseVersion;
        if (!string.IsNullOrWhiteSpace(packName) &&
            !packName.Equals(baseVersion.Id, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                installed = await CreateAliasAsync(baseVersion, packName, loaderLabel, loaderVersion, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"CurseForge 整合包名称“{packName}”不可用", ex);
            }
        }

        var packDir = VersionDirectory(installed.Id);
        Directory.CreateDirectory(packDir);
        if (!installed.Id.Equals(baseVersion.Id, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(Path.Combine(packDir, ".mic-complete")); } catch { }
            File.WriteAllText(Path.Combine(packDir, ".mic-installing"), DateTime.UtcNow.ToString("O"));
        }
        File.WriteAllText(Path.Combine(packDir, ".mic-pack"),
            JsonSerializer.Serialize(new { name = packName, source = packPath, loaderLabel, loaderVersion }));

        var files = root.TryGetProperty("files", out var fileArray) && fileArray.ValueKind == JsonValueKind.Array
            ? fileArray.EnumerateArray().ToList()
            : new List<JsonElement>();
        var classCache = new Dictionary<int, int>();
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = files[i];
            if (!entry.TryGetProperty("projectID", out var pidEl) || !pidEl.TryGetInt32(out var projectId)) continue;
            if (!entry.TryGetProperty("fileID", out var fidEl) || !fidEl.TryGetInt32(out var fileId)) continue;
            reporter.Report("下载整合包文件", $"CurseForge 文件 {i + 1}/{files.Count}",
                0.4 + 0.5 * i / Math.Max(1, files.Count), 0, 0);

            int classId;
            if (!classCache.TryGetValue(projectId, out classId))
            {
                using var projectDoc = await CurseForgeGetAsync(
                    $"https://api.curseforge.com/v1/mods/{projectId}", apiKey, ct).ConfigureAwait(false);
                classId = projectDoc.RootElement.TryGetProperty("data", out var projectData) &&
                          projectData.TryGetProperty("classId", out var classEl)
                    ? classEl.GetInt32()
                    : 6;
                classCache[projectId] = classId;
            }

            using var fileDoc = await CurseForgeGetAsync(
                $"https://api.curseforge.com/v1/mods/{projectId}/files/{fileId}", apiKey, ct).ConfigureAwait(false);
            if (!fileDoc.RootElement.TryGetProperty("data", out var fileData)) continue;
            var downloadUrl = GetString(fileData, "downloadUrl") ?? "";
            var fileName = Path.GetFileName(GetString(fileData, "fileName") ?? "");
            if (string.IsNullOrWhiteSpace(fileName)) fileName = $"{projectId}-{fileId}.jar";
            if (string.IsNullOrWhiteSpace(downloadUrl))
            {
                if (fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                    fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    downloadUrl = $"https://mediafilez.forgecdn.net/files/{fileId / 1000}/{fileId % 1000}/{Uri.EscapeDataString(fileName)}";
                else continue;
            }

            var folder = classId switch
            {
                12 => "resourcepacks",
                6552 => "shaderpacks",
                6945 => "datapacks",
                _ => "mods"
            };
            var destination = Path.Combine(packDir, folder, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination) && new FileInfo(destination).Length > 0) continue;
            try
            {
                await HttpService.DownloadFileAsync(downloadUrl, destination, null, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"下载 CurseForge 文件失败：{projectId}/{fileId}", ex);
            }
        }

        var overrides = GetString(root, "overrides") ?? "overrides";
        reporter.Report("释放覆盖文件", "正在应用 overrides…", 0.93, 0, 0);
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith(overrides.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(entry.Name)) continue;
            var relative = entry.FullName[(overrides.TrimEnd('/').Length + 1)..]
                .Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(x => x == ".."))
                continue;
            var destination = Path.Combine(packDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, true);
        }

        MarkComplete(packDir);
        reporter.Report("导入完成", $"{packName} 已创建独立版本", 1, 0, 0);
        return installed;
    }

    private static async Task<JsonDocument> CurseForgeGetAsync(string url, string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("x-api-key", apiKey);
        using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"CurseForge 请求失败：{(int)response.StatusCode}");
        return JsonDocument.Parse(body);
    }

    public async Task<InstalledVersion> ImportMrpackAsync(string packPath,
        IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        var reporter = new ProgressReporter(progress);
        reporter.Report("读取整合包", "正在解析 modrinth.index.json…", 0.01, 0, 0);
        using var zip = ZipFile.OpenRead(packPath);
        var indexEntry = zip.GetEntry("modrinth.index.json")
                         ?? throw new InvalidOperationException("这不是有效的 Modrinth 整合包：缺少 modrinth.index.json。");
        ModpackIndex index;
        using (var stream = indexEntry.Open())
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            index = JsonSerializer.Deserialize<ModpackIndex>(await reader.ReadToEndAsync(ct).ConfigureAwait(false))
                    ?? throw new InvalidOperationException("modrinth.index.json 格式无效。");

        if (!index.Dependencies.TryGetValue("minecraft", out var mcVersion))
            throw new InvalidOperationException("整合包没有声明 Minecraft 版本。");

        var summary = await FindSummaryAsync(mcVersion, ct).ConfigureAwait(false);
        InstalledVersion baseVersion;
        var loaderLabel = "原版";
        var loaderVersion = "";
        if (index.Dependencies.TryGetValue("fabric-loader", out var fabric))
        {
            loaderLabel = "Fabric";
            loaderVersion = fabric;
            baseVersion = await InstallFabricAsync(mcVersion, fabric, new Progress<InstallProgress>(p =>
                reporter.Report("安装 Fabric", p.Detail, 0.02 + p.Fraction * 0.38, p.BytesDone, p.BytesTotal)),
                ct).ConfigureAwait(false);
        }
        else if (index.Dependencies.TryGetValue("quilt-loader", out var quilt))
        {
            loaderLabel = "Quilt";
            loaderVersion = quilt;
            baseVersion = await InstallQuiltAsync(mcVersion, quilt, new Progress<InstallProgress>(p =>
                reporter.Report("安装 Quilt", p.Detail, 0.02 + p.Fraction * 0.38, p.BytesDone, p.BytesTotal)),
                ct).ConfigureAwait(false);
        }
        else if (index.Dependencies.TryGetValue("forge", out var forge))
        {
            loaderLabel = "Forge";
            loaderVersion = forge;
            baseVersion = await InstallForgeAsync(summary, forge, new Progress<InstallProgress>(p =>
                reporter.Report("安装 Forge", p.Detail, 0.02 + p.Fraction * 0.38, p.BytesDone, p.BytesTotal)),
                ct).ConfigureAwait(false);
        }
        else if (index.Dependencies.TryGetValue("neoforge", out var neo))
        {
            loaderLabel = "NeoForge";
            loaderVersion = neo;
            baseVersion = await InstallNeoForgeAsync(summary, neo, new Progress<InstallProgress>(p =>
                reporter.Report("安装 NeoForge", p.Detail, 0.02 + p.Fraction * 0.38, p.BytesDone, p.BytesTotal)),
                ct).ConfigureAwait(false);
        }
        else
        {
            await InstallVanillaAsync(summary, new Progress<InstallProgress>(p =>
                reporter.Report("安装原版", p.Detail, 0.02 + p.Fraction * 0.38, p.BytesDone, p.BytesTotal)),
                ct).ConfigureAwait(false);
            baseVersion = (await ScanInstalledAsync(ct).ConfigureAwait(false))
                .First(x => x.Id.Equals(mcVersion, StringComparison.OrdinalIgnoreCase));
        }

        var packName = string.IsNullOrWhiteSpace(index.Name) ? index.VersionId : index.Name;
        var installed = baseVersion;
        if (!string.IsNullOrWhiteSpace(packName) &&
            !packName.Equals(baseVersion.Id, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                installed = await CreateAliasAsync(baseVersion, packName, loaderLabel, loaderVersion, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"整合包名称“{packName}”不可用，保留加载器版本名", ex);
            }
        }

        var packDir = VersionDirectory(installed.Id);
        Directory.CreateDirectory(packDir);
        if (!installed.Id.Equals(baseVersion.Id, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(Path.Combine(packDir, ".mic-complete")); } catch { }
            File.WriteAllText(Path.Combine(packDir, ".mic-installing"), DateTime.UtcNow.ToString("O"));
        }
        File.WriteAllText(Path.Combine(packDir, ".mic-pack"),
            JsonSerializer.Serialize(new { name = packName, source = packPath, loaderLabel, loaderVersion }));

        var files = index.Files.Where(x =>
            x.Env is null || !x.Env.TryGetValue("client", out var client) ||
            !client.Equals("unsupported", StringComparison.OrdinalIgnoreCase)).ToList();
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[i];
            var relative = file.Path.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(x => x == ".."))
                continue;
            var destination = Path.Combine(packDir, relative);
            if (File.Exists(destination) && file.FileSize > 0 &&
                new FileInfo(destination).Length == file.FileSize) continue;
            var url = file.Downloads.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(url)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            reporter.Report("下载整合包文件", Path.GetFileName(relative), 0.4 + 0.5 * i / Math.Max(1, files.Count), 0, 0);
            await HttpService.DownloadFileAsync(url, destination, null, ct).ConfigureAwait(false);
        }

        reporter.Report("释放覆盖文件", "正在应用 overrides…", 0.93, 0, 0);
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(entry.Name)) continue;
            var relative = entry.FullName["overrides/".Length..]
                .Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(x => x == ".."))
                continue;
            var destination = Path.Combine(packDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, true);
        }

        MarkComplete(packDir);
        reporter.Report("导入完成", $"{packName} 已创建独立版本", 1, 0, 0);
        return installed;
    }

    /// <summary>
    /// Returns the game directory for the version. When resources are selected
    /// for this version, an isolated version directory is used and the selected
    /// global files are copied into it. Saves are shared through a junction.
    /// </summary>
    public async Task<string> PrepareGameDirectoryAsync(InstalledVersion version, CancellationToken ct = default)
    {
        var versionDir = Path.Combine(VersionsDirectory, version.Id);
        var isModpack = File.Exists(Path.Combine(versionDir, ".mic-pack"));
        List<string> selected = new();
        if (!isModpack)
        {
            if (!_config.Settings.VersionResources.TryGetValue(version.Id, out var configured) ||
                configured.Count == 0)
            {
                // 取消全部勾选时也要清掉上次复制进版本目录的资源，
                // 否则那些 Mod 会一直留在这个版本里且再也无法被管理。
                await RemoveVersionResourcesAsync(versionDir, Array.Empty<string>(), ct).ConfigureAwait(false);
                return MinecraftDirectory;
            }
            selected = configured;
        }

        Directory.CreateDirectory(versionDir);
        foreach (var folder in new[] { "mods", "resourcepacks", "shaderpacks", "datapacks", "logs" })
            Directory.CreateDirectory(Path.Combine(versionDir, folder));

        var globalSaves = Path.Combine(MinecraftDirectory, "saves");
        var localSaves = Path.Combine(versionDir, "saves");
        Directory.CreateDirectory(globalSaves);
        if (!Directory.Exists(localSaves))
        {
            try
            {
                // 不再经 cmd.exe mklink（版本名/路径中的 & ^ % 等字符可被 cmd 解释为命令注入）；
                // 改用 Win32 DeviceIoControl(FSCTL_SET_REPARSE_POINT) 创建 NTFS junction，不经过 shell。
                if (!JunctionHelper.TryCreate(localSaves, globalSaves))
                    Log.Warn($"创建版本存档目录链接失败（junction）：{localSaves} -> {globalSaves}");
            }
            catch (Exception ex)
            {
                Log.Warn("创建版本存档目录链接失败", ex);
            }
        }

        foreach (var name in new[] { "options.txt", "servers.dat" })
        {
            var source = Path.Combine(MinecraftDirectory, name);
            var destination = Path.Combine(versionDir, name);
            if (File.Exists(source) && !File.Exists(destination))
                File.Copy(source, destination);
        }

        // 整合包版本的 mods 是导入时直接放进去的，不经过"版本资源"清单；
        // 若这里用空集合去比对，会把用户在资源页勾选复制进来的内容一起删掉。
        if (!isModpack)
            await RemoveVersionResourcesAsync(versionDir, selected, ct).ConfigureAwait(false);

        foreach (var relative in selected) CopyVersionResource(versionDir, relative);

        await WriteResourceManifestAsync(versionDir, selected, ct).ConfigureAwait(false);
        return versionDir;
    }

    /// <summary>
    /// 立即把选中的资源同步进版本隔离目录，返回新增与被卸载的相对路径。
    /// 用于用户在「版本资源」页保存后马上看到结果，而不必等下一次启动。
    ///
    /// 只读写 <c>versions/&lt;id&gt;/</c> 与全局资源目录的**读取**：
    /// 全局 <c>mods/</c> 等目录里的原文件永远不会被修改或删除。
    ///
    /// <paramref name="progress"/> 每处理完一个资源回调一次相对路径，供任务列表显示进度。
    /// </summary>
    public async Task<ResourceSyncResult> ApplyVersionResourcesAsync(InstalledVersion version,
        IReadOnlyCollection<string> selected, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var versionDir = Path.Combine(VersionsDirectory, version.Id);
        Directory.CreateDirectory(versionDir);

        var removed = await RemoveVersionResourcesAsync(versionDir, selected, ct).ConfigureAwait(false);

        var added = new List<string>();
        foreach (var relative in selected)
        {
            ct.ThrowIfCancellationRequested();
            if (CopyVersionResource(versionDir, relative)) added.Add(relative);
            progress?.Report(relative);
        }

        await WriteResourceManifestAsync(versionDir, selected, ct).ConfigureAwait(false);
        return new ResourceSyncResult(added, removed);
    }

    /// <summary>
    /// 删除版本目录内的单个资源（用户在「版本资源」里取消勾选）。
    /// 路径必须落在版本目录内，绝不触碰全局游戏目录。
    /// </summary>
    public bool RemoveVersionFile(string versionDir, string relative)
    {
        var path = VersionResourcePaths.ResolveInside(versionDir, relative);
        if (path is null) return false;
        try
        {
            if (File.Exists(path)) { File.Delete(path); return true; }
            if (Directory.Exists(path)) { Directory.Delete(path, true); return true; }
        }
        catch (Exception ex)
        {
            Log.Warn($"卸载版本内资源失败：{relative}", ex);
        }
        return false;
    }

    /// <summary>
    /// 应用一次资源改动。
    ///
    /// 被移除的项先**移动到备份目录**再算删除；如果任务在过程中被取消，
    /// 会把已经处理的部分整体回退（备份移回、本次新增删掉），
    /// 保证「取消 = 回到操作前」。成功完成后备份即清理，不再支持回退。
    /// </summary>
    public async Task<ResourceChangeResult> ApplyVersionResourceChangesAsync(InstalledVersion version,
        IReadOnlyCollection<string> remove, IReadOnlyCollection<string> add,
        IReadOnlyCollection<string> manifest, IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var versionDir = Path.Combine(VersionsDirectory, version.Id);
        Directory.CreateDirectory(versionDir);

        var backupRoot = Path.Combine(versionDir, ".mic-resource-backup", Guid.NewGuid().ToString("N"));
        var staging = Path.Combine(backupRoot, "staging");
        var moved = new List<(string Relative, string Backup, bool IsDirectory)>();
        var added = new List<string>();
        var rollbackComplete = true;

        try
        {
            foreach (var relative in remove)
            {
                ct.ThrowIfCancellationRequested();
                var path = VersionResourcePaths.ResolveInside(versionDir, relative);
                if (path is not null)
                {
                    try
                    {
                        var backup = Path.Combine(backupRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                        // 资源还可能是一整个目录（例如资源包目录），两种都要能备份。
                        if (File.Exists(path))
                        {
                            File.Move(path, backup);
                            moved.Add((relative, backup, false));
                        }
                        else if (Directory.Exists(path))
                        {
                            Directory.Move(path, backup);
                            moved.Add((relative, backup, true));
                        }
                    }
                    catch (Exception ex)
                    {
                        throw new IOException($"备份待卸载资源失败：{relative}", ex);
                    }
                }
                progress?.Report(relative);
            }

            foreach (var relative in add)
            {
                ct.ThrowIfCancellationRequested();
                var target = VersionResourcePaths.ResolveInside(versionDir, relative)
                    ?? throw new IOException($"无效资源路径：{relative}");
                if (!CopyVersionResource(staging, relative))
                    throw new IOException($"无法复制资源：{relative}");
                var staged = VersionResourcePaths.ResolveInside(staging, relative)!;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (Directory.Exists(staged)) Directory.Move(staged, target);
                else File.Move(staged, target);
                added.Add(relative);
                progress?.Report(relative);
            }

            // 清单要写"这个版本当前拥有的全部资源"（含原本就在版本内的），
            // 只写本次新增的话，下次启动时旧资源会脱离清单管理。
            await WriteResourceManifestAsync(versionDir, manifest, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            rollbackComplete = await RollbackAsync(versionDir, moved, added).ConfigureAwait(false);
            if (!rollbackComplete)
                throw new IOException($"资源回退未完成，请检查备份：{backupRoot}", ex);
            throw;
        }
        finally
        {
            if (rollbackComplete)
            {
                await TryDeleteDirectoryAsync(backupRoot).ConfigureAwait(false);
                // 父目录可能包含以前未能恢复的备份，不递归删除。
            }
            else
            {
                // 回退没能把所有文件放回去（文件被占用等）：**保留备份**，
                // 否则这些文件就永久丢了。路径写进日志，用户还能手动找回。
                Log.Warn($"回退未完全成功，备份已保留：{backupRoot}");
            }
        }

        return new ResourceChangeResult(moved.Count, added.Count);
    }

    /// <summary>回退已处理的改动；返回是否**全部**恢复成功。</summary>
    private async Task<bool> RollbackAsync(string versionDir,
        List<(string Relative, string Backup, bool IsDirectory)> moved, List<string> added)
    {
        var restored = 0;
        var deleted = 0;
        var complete = true;

        foreach (var (relative, backup, isDirectory) in moved)
        {
            try
            {
                var target = VersionResourcePaths.ResolveInside(versionDir, relative)
                    ?? throw new IOException($"无效资源路径：{relative}");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (isDirectory)
                {
                    Directory.Move(backup, target);
                    restored++;
                }
                else
                {
                    File.Move(backup, target);
                    restored++;
                }
            }
            catch (Exception ex)
            {
                complete = false;
                Log.Warn($"回退资源失败：{relative}", ex);
            }
        }

        foreach (var relative in added)
        {
            if (RemoveVersionFile(versionDir, relative)) deleted++;
            else complete = false;
        }

        Log.Info($"资源改动已回退：恢复 {restored} 项，删除本次新增 {deleted} 项，{(complete ? "已完整恢复" : "存在失败项")}。");
        await Task.CompletedTask;
        return complete;
    }

    private static async Task TryDeleteDirectoryAsync(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) await Task.Run(() => Directory.Delete(dir, true)).ConfigureAwait(false);
        }
        catch
        {
            // 目录非空（还有别的备份）或正被占用，忽略。
        }
    }

    /// <summary>
    /// 删除版本目录里已登记、但不在 <paramref name="keep"/> 中的资源，返回被删除的相对路径。
    /// 路径必须落在版本目录内，绝不触碰全局游戏目录。
    /// </summary>
    private async Task<List<string>> RemoveVersionResourcesAsync(string versionDir, IReadOnlyCollection<string> keep,
        CancellationToken ct)
    {
        var removed = new List<string>();
        var manifestPath = Path.Combine(versionDir, ".mic-resources.json");
        if (!File.Exists(manifestPath)) return removed;

        List<string> previous;
        try
        {
            previous = JsonSerializer.Deserialize<List<string>>(
                await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false)) ?? new List<string>();
        }
        catch (Exception ex)
        {
            Log.Warn("读取版本资源清单失败", ex);
            return removed;
        }

        foreach (var relative in previous.Except(keep, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                // 越界路径（..、绝对路径）一律跳过：只允许动当前版本目录内的副本。
                var path = VersionResourcePaths.ResolveInside(versionDir, relative);
                if (path is null) continue;
                if (File.Exists(path)) { File.Delete(path); removed.Add(relative); }
                else if (Directory.Exists(path)) { Directory.Delete(path, true); removed.Add(relative); }
            }
            catch (Exception ex)
            {
                Log.Warn($"卸载版本资源失败：{relative}", ex);
            }
        }

        if (keep.Count == 0)
        {
            try { if (File.Exists(manifestPath)) File.Delete(manifestPath); } catch { }
        }
        return removed;
    }

    /// <summary>把全局目录里的单个资源复制进版本目录；返回是否成功复制。</summary>
    private bool CopyVersionResource(string versionDir, string relative)
    {
        var clean = relative.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        if (clean.Split(Path.DirectorySeparatorChar).Any(x => x == "..")) return false;
        var source = Path.Combine(MinecraftDirectory, clean);
        var destination = Path.Combine(versionDir, clean);
        try
        {
            if (File.Exists(source))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination, true);
                return true;
            }
            if (Directory.Exists(source))
            {
                CopyDirectory(source, destination);
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"复制版本资源失败：{relative}", ex);
        }
        return false;
    }

    private static async Task WriteResourceManifestAsync(string versionDir, IReadOnlyCollection<string> selected,
        CancellationToken ct)
    {
        var manifestPath = Path.Combine(versionDir, ".mic-resources.json");
        ct.ThrowIfCancellationRequested();
        if (selected.Count == 0)
        {
            File.Delete(manifestPath);
            return;
        }
        var temp = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(selected), Encoding.UTF8, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, manifestPath, true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) { Log.Warn("清理临时资源清单失败", ex); }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }

    private readonly List<string> _skipped = new();

    /// <summary>
    /// 最近一次扫描中因为不完整而被跳过的版本（"id（原因）"）。
    /// 界面用它提示"为什么我装好的版本不见了"，而不是让用户去翻日志。
    /// </summary>
    public IReadOnlyList<string> SkippedVersions
    {
        get { lock (_skipped) return _skipped.ToList(); }
    }

    public async Task<List<InstalledVersion>> ScanInstalledAsync(CancellationToken ct = default)
    {
        var result = new List<InstalledVersion>();
        lock (_skipped) _skipped.Clear();
        if (!Directory.Exists(VersionsDirectory)) return result;
        foreach (var dir in Directory.GetDirectories(VersionsDirectory))
        {
            ct.ThrowIfCancellationRequested();
            var folder = Path.GetFileName(dir);
            var installingMarker = Path.Combine(dir, ".mic-installing");
            var completeMarker = Path.Combine(dir, ".mic-complete");
            if (File.Exists(Path.Combine(dir, ".mic-hidden"))) continue;
            if (File.Exists(installingMarker) && !File.Exists(completeMarker))
            {
                Log.Info($"跳过未完成的版本：{folder}");
                lock (_skipped) _skipped.Add($"{folder}（安装未完成）");
                continue;
            }
            var jsonPath = Path.Combine(dir, folder + ".json");
            if (!File.Exists(jsonPath))
            {
                var any = Directory.GetFiles(dir, "*.json").FirstOrDefault();
                if (any is null) continue;
                jsonPath = any;
            }

            try
            {
                var json = await File.ReadAllTextAsync(jsonPath, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var id = GetString(root, "id") ?? folder;
                var type = GetString(root, "type") ?? "release";
                var inherits = GetString(root, "inheritsFrom") ?? "";
                var mainClass = GetString(root, "mainClass") ?? "";
                var explicitLoader = GetString(root, "micLoader");
                var loader = explicitLoader ?? "原版";
                if (explicitLoader is null)
                {
                    if (id.StartsWith("fabric", StringComparison.OrdinalIgnoreCase) ||
                        mainClass.Contains("fabric", StringComparison.OrdinalIgnoreCase) ||
                        inherits.StartsWith("fabric", StringComparison.OrdinalIgnoreCase)) loader = "Fabric";
                    else if (id.StartsWith("quilt", StringComparison.OrdinalIgnoreCase) ||
                             mainClass.Contains("quilt", StringComparison.OrdinalIgnoreCase)) loader = "Quilt";
                    else if (id.Contains("neoforge", StringComparison.OrdinalIgnoreCase) ||
                             mainClass.Contains("neoforge", StringComparison.OrdinalIgnoreCase)) loader = "NeoForge";
                    else if (id.Contains("forge", StringComparison.OrdinalIgnoreCase) ||
                             mainClass.Contains("forge", StringComparison.OrdinalIgnoreCase)) loader = "Forge";
                }

                DateTime? release = null;
                if (root.TryGetProperty("releaseTime", out var rt) && rt.TryGetDateTime(out var dt)) release = dt;
                var display = explicitLoader is not null
                    ? id
                    : loader switch
                    {
                        "Fabric" => $"Fabric · {inherits}",
                        "Quilt" => $"Quilt · {inherits}",
                        _ => id
                    };
                var jarPath = FindVersionJar(folder);
                if (jarPath is null)
                {
                    // 区分两种常见原因，提示才有用：父版本被删，还是自身文件没下全。
                    var reason = !string.IsNullOrWhiteSpace(inherits) &&
                                 !Directory.Exists(Path.Combine(VersionsDirectory, inherits))
                        ? $"依赖的父版本 {inherits} 不存在"
                        : "缺少客户端 JAR";
                    Log.Info($"跳过缺少客户端 JAR 的版本：{folder}（{reason}）");
                    lock (_skipped) _skipped.Add($"{folder}（{reason}）");
                    continue;
                }

                result.Add(new InstalledVersion
                {
                    Id = folder,
                    DisplayName = display,
                    Type = type,
                    Loader = loader,
                    InheritsFrom = inherits,
                    VersionJson = jsonPath,
                    VersionJar = jarPath,
                    ReleaseTime = release,
                    SizeBytes = SafeDirectorySize(dir)
                });
            }
            catch (Exception ex)
            {
                Log.Warn($"跳过无法读取的版本：{jsonPath}", ex);
            }
        }

        var lastPlayed = _config.Settings.LastPlayed;
        return result
            .OrderByDescending(x => lastPlayed.TryGetValue(x.Id, out var t) ? t : x.ReleaseTime ?? DateTime.MinValue)
            .ThenBy(x => x.DisplayName)
            .ToList();
    }

    public async Task<ResolvedVersion> ResolveAsync(string versionId, CancellationToken ct = default)
    {
        var chain = new List<(VersionDetail Detail, string Folder, string JsonPath)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = versionId;
        while (!string.IsNullOrWhiteSpace(current) && seen.Add(current))
        {
            var dir = Path.Combine(VersionsDirectory, current);
            var jsonPath = Path.Combine(dir, current + ".json");
            if (!File.Exists(jsonPath))
            {
                var candidate = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").FirstOrDefault() : null;
                if (candidate is null) throw new FileNotFoundException($"找不到版本 {current} 的 JSON 文件。", jsonPath);
                jsonPath = candidate;
            }

            var json = await File.ReadAllTextAsync(jsonPath, ct).ConfigureAwait(false);
            var detail = JsonSerializer.Deserialize<VersionDetail>(json)
                         ?? throw new InvalidOperationException($"版本 {current} 的 JSON 无法解析。");
            chain.Add((detail, current, jsonPath));
            current = detail.InheritsFrom ?? "";
        }

        if (chain.Count == 0) throw new InvalidOperationException("版本链为空。");
        var top = chain[0];
        var detailList = chain.Select(x => x.Detail).ToList();
        var mergedLibraries = new List<Library>();
        var libIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var detail in detailList.AsEnumerable().Reverse())
        {
            foreach (var lib in detail.Libraries)
            {
                if (libIndex.TryGetValue(lib.MergeKey, out var at)) mergedLibraries[at] = lib;
                else
                {
                    libIndex[lib.MergeKey] = mergedLibraries.Count;
                    mergedLibraries.Add(lib);
                }
            }
        }

        var gameArgs = new List<VersionArgument>();
        var jvmArgs = new List<VersionArgument>();
        foreach (var detail in detailList.AsEnumerable().Reverse())
        {
            if (detail.Arguments is null) continue;
            gameArgs.AddRange(detail.Arguments.Game);
            jvmArgs.AddRange(detail.Arguments.Jvm);
        }

        var primary = detailList[0];
        var jarDetail = chain.FirstOrDefault(x => x.Detail.Downloads?.Client is not null);
        var jarId = jarDetail.Detail?.Id ?? top.Detail.Id;
        var assetDetail = chain.FirstOrDefault(x => x.Detail.AssetIndex is not null);
        var logDetail = chain.FirstOrDefault(x => x.Detail.Logging?.Client is not null);
        string? logPath = null;
        if (logDetail.Detail?.Logging?.Client?.File is { } lf)
            logPath = Path.Combine(VersionsDirectory, logDetail.Folder, lf.Id);

        var javaMajor = detailList.Select(x => x.JavaVersion?.MajorVersion ?? 0).FirstOrDefault(x => x > 0);
        if (javaMajor <= 0) javaMajor = 8;

        var resolved = new ResolvedVersion
        {
            Id = top.Detail.Id,
            Type = primary.Type,
            MainClass = detailList.Select(x => x.MainClass)
                .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "",
            JarId = jarId,
            ClientDownload = jarDetail.Detail?.Downloads?.Client,
            VersionDirectory = Path.Combine(VersionsDirectory, top.Folder),
            ClientJar = Path.Combine(VersionsDirectory, jarId, jarId + ".jar"),
            AssetIndex = assetDetail.Detail?.AssetIndex,
            AssetsId = assetDetail.Detail?.AssetIndex?.Id ?? assetDetail.Detail?.Assets ?? "legacy",
            JavaMajor = javaMajor,
            Libraries = mergedLibraries,
            GameArguments = gameArgs,
            JvmArguments = jvmArgs,
            MinecraftArguments = detailList.Select(x => x.MinecraftArguments).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
            Logging = logDetail.Detail?.Logging?.Client,
            LoggingPath = logPath,
            InheritsFrom = primary.InheritsFrom,
            ReleaseTime = primary.ReleaseTime
        };

        if (string.IsNullOrWhiteSpace(resolved.MainClass))
            throw new InvalidOperationException($"版本 {versionId} 缺少 mainClass。");
        if (string.IsNullOrWhiteSpace(resolved.JarId))
            throw new InvalidOperationException($"版本 {versionId} 缺少客户端 JAR。");
        return resolved;
    }

    public async Task DeleteVersionAsync(string versionId)
    {
        var dir = Path.Combine(VersionsDirectory, versionId);
        // 别名版本（自定义名字的壳）删除后，要把被它隐藏的源版本放出来，
        // 否则源目录永远带着 .mic-hidden，在版本列表里消失。
        var hiddenParent = FindHiddenParent(dir);
        if (Directory.Exists(dir))
        {
            await Task.Run(() =>
            {
                var version = new DirectoryInfo(dir);
                if (version.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    version.Delete(recursive: false);
                    return;
                }
                // 隔离版本可能通过 saves 联接共享存档。只解除联接，普通目录随版本删除。
                var saves = new DirectoryInfo(Path.Combine(dir, "saves"));
                if (saves.Exists && saves.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    saves.Delete(recursive: false);
                version.Delete(recursive: true);
            }).ConfigureAwait(false);
        }
        ReleaseHidden(hiddenParent);
        Log.Info($"已删除版本 {versionId}。");
    }

    private string? FindHiddenParent(string versionDir)
    {
        try
        {
            var json = Path.Combine(versionDir, Path.GetFileName(versionDir) + ".json");
            if (!File.Exists(json)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(json));
            var root = doc.RootElement;
            // 只有别名壳（带 micLoader）才有隐藏的源目录。
            if (!root.TryGetProperty("micLoader", out _)) return null;
            var inherits = root.TryGetProperty("inheritsFrom", out var el) ? el.GetString() : null;
            if (string.IsNullOrWhiteSpace(inherits)) return null;
            var parentDir = Path.Combine(VersionsDirectory, inherits);
            return Directory.Exists(parentDir) ? parentDir : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ReleaseHidden(string? parentDir)
    {
        if (parentDir is null) return;
        try
        {
            var marker = Path.Combine(parentDir, ".mic-hidden");
            if (!File.Exists(marker)) return;
            File.Delete(marker);
            Log.Info($"已恢复被别名隐藏的版本：{Path.GetFileName(parentDir)}");
        }
        catch (Exception ex)
        {
            Log.Warn("恢复被隐藏的版本失败", ex);
        }
    }

    public string VersionDirectory(string versionId) => Path.Combine(VersionsDirectory, versionId);
    public string LibrariesPath => LibrariesDirectory;
    public string AssetsPath => AssetsDirectory;

    /// <summary>快照当前所有版本目录，配合 <see cref="CleanupIncompleteVersions"/> 做取消后的清理。</summary>
    public IReadOnlyCollection<string> SnapshotVersionDirectories()
    {
        try
        {
            return Directory.Exists(VersionsDirectory)
                ? Directory.GetDirectories(VersionsDirectory)
                : Array.Empty<string>();
        }
        catch (Exception ex)
        {
            Log.Warn("读取版本目录失败", ex);
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 删除本次任务期间新建、且仍带 <c>.mic-installing</c> 标记的版本目录。
    /// 用于用户取消安装 / 导入后不留半成品：开始前就存在的目录一律不动。
    /// 返回被删除的目录数量。
    /// </summary>
    public int CleanupIncompleteVersions(IReadOnlyCollection<string> known)
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(VersionsDirectory)) return 0;
            foreach (var dir in Directory.GetDirectories(VersionsDirectory))
            {
                if (known.Contains(dir, StringComparer.OrdinalIgnoreCase)) continue;
                // 已经装好的目录一律不动：MarkComplete 有可能只写成了 complete、
                // 没来得及删掉 installing，旧逻辑会把这种版本误删。
                if (File.Exists(Path.Combine(dir, ".mic-complete"))) continue;
                // 只删明确处于"安装中"的目录，避免误伤别的并发任务。
                if (!File.Exists(Path.Combine(dir, ".mic-installing"))) continue;
                try
                {
                    // 别名版本被删掉时，要把被它隐藏的源版本放出来。
                    var hiddenParent = FindHiddenParent(dir);
                    Directory.Delete(dir, true);
                    ReleaseHidden(hiddenParent);
                    removed++;
                    Log.Info($"取消后已删除未完成的版本目录：{Path.GetFileName(dir)}");
                }
                catch (Exception ex)
                {
                    Log.Warn($"删除未完成的版本目录失败：{dir}", ex);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("清理未完成版本失败", ex);
        }
        return removed;
    }

    private sealed record DownloadTask(string Url, string Path, long Size, string Sha1, string Kind);

    private async Task DownloadFilesAsync(List<DownloadTask> tasks, string stage, double from, double to,
        ProgressReporter reporter, CancellationToken ct, bool verifyHash = true)
    {
        if (tasks.Count == 0) return;
        tasks = tasks.GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        var total = tasks.Sum(x => Math.Max(0, x.Size));
        reporter.SetEstimatedBytes(total);
        var outstanding = new List<DownloadTask>();
        long done = 0;
        foreach (var task in tasks)
        {
            ct.ThrowIfCancellationRequested();
            if (ValidDownload(task.Path, task.Size, verifyHash ? task.Sha1 : null))
                done += Math.Max(0, task.Size);
            else
                outstanding.Add(task);
        }
        reporter.ReportStage(stage, tasks.Count, 0, done, total, from, to);
        if (outstanding.Count == 0)
        {
            reporter.ReportStage(stage, tasks.Count, tasks.Count, total, total, from, to);
            return;
        }

        var concurrency = Math.Clamp(_config.Settings.DownloadThreads, 1, 32);
        if (stage.Contains("运行库", StringComparison.Ordinal)) concurrency = Math.Min(concurrency, 8);
        var semaphore = new SemaphoreSlim(concurrency);
        var counter = 0;
        var failed = new List<Exception>();
        var jobs = outstanding.Select(async task =>
        {
            await semaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Exception? last = null;
                var url = task.Url;
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    try
                    {
                        await HttpService.DownloadFileAsync(url, task.Path, n =>
                        {
                            var value = Interlocked.Add(ref done, n);
                            reporter.ReportStage(stage, tasks.Count, Volatile.Read(ref counter), value, total, from, to);
                        }, ct, task.Size).ConfigureAwait(false);
                        // 大小校验对资源文件也执行（成本极低）；哈希校验只在 verifyHash 时做。
                        if (task.Size > 0)
                        {
                            var fi = new FileInfo(task.Path);
                            if (fi.Length != task.Size) throw new IOException($"文件大小不符：{fi.Length} != {task.Size}");
                        }
                        // 大小对不代表内容对：有 sha1 就核对，坏文件删掉让下一次重试重下。
                        if (verifyHash && !string.IsNullOrWhiteSpace(task.Sha1) &&
                            !VerifySha1(task.Path, task.Sha1))
                        {
                            try { File.Delete(task.Path); } catch { }
                            throw new IOException($"SHA-1 校验失败：{Path.GetFileName(task.Path)}");
                        }

                        Interlocked.Increment(ref counter);
                        return;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (InstallErrors.IsFileBusy(ex) || InstallErrors.IsDuplicate(ex))
                    {
                        // 文件被其他任务占用 / 重复安装：不重试、不切换镜像、不当作网络错误。
                        last = ex;
                        break;
                    }
                    catch (Exception ex)
                    {
                        last = ex;
                        if (attempt == 1)
                        {
                            var mirror = MirrorFallback(url);
                            if (mirror is not null) url = mirror;
                        }
                        await Task.Delay(650 * (attempt + 1), ct).ConfigureAwait(false);
                    }
                }

                if (last is not null && (InstallErrors.IsFileBusy(last) || InstallErrors.IsDuplicate(last)))
                    throw last;
                throw new IOException($"下载失败：{Path.GetFileName(task.Path)}", last);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Cancellation is a normal user action, not a download failure.
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) lock (failed) failed.Add(ex);
            }
            finally
            {
                semaphore.Release();
            }
        }).ToList();

        await Task.WhenAll(jobs).ConfigureAwait(false);
        semaphore.Dispose();
        ct.ThrowIfCancellationRequested();
        if (failed.Count > 0)
        {
            var busy = failed.Any(x => InstallErrors.IsFileBusy(x) || InstallErrors.IsDuplicate(x));
            throw new AggregateException(busy
                ? "部分文件正被其他任务占用，请等待对应任务完成后再试。"
                : "部分游戏文件下载失败，请检查网络后重试。", failed);
        }
        reporter.ReportStage(stage, tasks.Count, tasks.Count, total, total, from, to);
    }

    private string? FindVersionJar(string id, int depth = 0)
    {
        if (depth > 10) return null;
        var dir = Path.Combine(VersionsDirectory, id);
        var own = Path.Combine(dir, id + ".jar");
        if (File.Exists(own)) return own;
        var jsonPath = Path.Combine(dir, id + ".json");
        if (!File.Exists(jsonPath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            var parent = GetString(doc.RootElement, "inheritsFrom") ?? "";
            return string.IsNullOrWhiteSpace(parent) ? null : FindVersionJar(parent, depth + 1);
        }
        catch
        {
            return null;
        }
    }

    public async Task<InstalledVersion> CreateAliasAsync(InstalledVersion source, string displayName,
        string loader, string loaderVersion, CancellationToken ct = default)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var id = new string(displayName.Trim().Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(id) || id is "." or "..")
            throw new InvalidOperationException("版本名称无效。");
        if (id.Length > 64) id = id[..64];
        id = id.Trim().TrimEnd('.', ' ');
        if (id.Length == 0 || id is "." or "..")
            throw new InvalidOperationException("版本名称无效。");
        // 防命令/参数注入与路径歧义：版本名会成为目录名并进入启动参数；拒绝 shell 元字符与控制字符。
        if (id.IndexOfAny(new[] { '&', '|', '<', '>', '^', '%', '!', '(', ')', '"', '\'', '`', '\r', '\n', '\t' }) >= 0)
            throw new InvalidOperationException("版本名称不能包含 & | < > ^ % ! ( ) 引号等特殊字符。");
        if (id.Equals(source.Id, StringComparison.OrdinalIgnoreCase)) return source;

        var dir = Path.Combine(VersionsDirectory, id);
        if (Directory.Exists(dir))
            throw new InvalidOperationException($"版本名称“{id}”已经存在。");
        Directory.CreateDirectory(dir);
        var wrapper = JsonSerializer.Serialize(new
        {
            id,
            inheritsFrom = source.Id,
            type = source.Type,
            releaseTime = DateTime.UtcNow,
            time = DateTime.UtcNow,
            micLoader = loader,
            micLoaderVersion = loaderVersion
        }, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(dir, id + ".json"), wrapper, Encoding.UTF8, ct)
            .ConfigureAwait(false);
        File.WriteAllText(Path.Combine(dir, ".mic-complete"), DateTime.UtcNow.ToString("O"));
        try { File.WriteAllText(Path.Combine(VersionsDirectory, source.Id, ".mic-hidden"), ""); } catch { }

        return (await ScanInstalledAsync(ct).ConfigureAwait(false)).FirstOrDefault(x => x.Id == id)
               ?? new InstalledVersion
               {
                   Id = id, DisplayName = id, Loader = loader, InheritsFrom = source.Id,
                   VersionJson = Path.Combine(dir, id + ".json"), VersionJar = FindVersionJar(id) ?? ""
               };
    }

    private static void MarkInstalling(string versionDir)
    {
        try { File.WriteAllText(Path.Combine(versionDir, ".mic-installing"), DateTime.UtcNow.ToString("O")); }
        catch { }
    }

    private static void MarkComplete(string versionDir)
    {
        try
        {
            // 先写完成标记、再删"安装中"标记。顺序反过来的话，
            // 删标记抛异常（文件被占用等）会导致既没有 complete 又留着 installing，
            // 已装好的版本会被扫描隐藏、甚至被取消清理误删。
            File.WriteAllText(Path.Combine(versionDir, ".mic-complete"), DateTime.UtcNow.ToString("O"));
            File.Delete(Path.Combine(versionDir, ".mic-installing"));
        }
        catch { }
    }

    private static string? MirrorFallback(string url)
    {
        const string libraries = "https://libraries.minecraft.net/";
        const string assets = "https://resources.download.minecraft.net/";
        if (url.StartsWith(libraries, StringComparison.OrdinalIgnoreCase))
            return "https://bmclapi2.bangbang93.com/maven/" + url[libraries.Length..];
        if (url.StartsWith(assets, StringComparison.OrdinalIgnoreCase))
            return "https://bmclapi2.bangbang93.com/assets/" + url[assets.Length..];
        return null;
    }

    private static string MavenPathWithClassifier(string name, string classifier)
    {
        var parts = name.Split(':');
        if (parts.Length < 3) return Library.NameToPath(name + ":" + classifier);
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        return $"{group}/{artifact}/{version}/{artifact}-{version}-{classifier}.jar";
    }

    private static string? GetString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>检查非空、已知长度和可用摘要。</summary>
    private static bool ValidDownload(string path, long size, string? sha1)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length == 0 || (size > 0 && file.Length != size)) return false;
            return string.IsNullOrWhiteSpace(sha1) || VerifySha1(path, sha1);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>核对文件的 SHA-1（流式计算，不整读进内存）。</summary>
    private static bool VerifySha1(string path, string expected)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(SHA1.HashData(stream));
            return actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warn($"计算 SHA-1 失败：{path}", ex);
            return false;
        }
    }

    private static long SafeDirectorySize(string dir)
    {
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(dir);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current))
                {
                    try { total += new FileInfo(file).Length; } catch { }
                }
                foreach (var sub in Directory.EnumerateDirectories(current))
                {
                    try
                    {
                        // ReparsePoint 就是 junction / symlink，直接跳过。
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                        pending.Push(sub);
                    }
                    catch { }
                }
            }
            catch
            {
                // 权限不足或目录刚被删：跳过这一段，别让整个扫描失败。
            }
        }
        return total;
    }

    private sealed class ProgressReporter
    {
        private readonly IProgress<InstallProgress>? _progress;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private DateTime _last = DateTime.MinValue;
        private long _lastBytes;
        private double _speed;
        public long BytesDone { get; private set; }
        public long BytesTotal { get; private set; }

        public ProgressReporter(IProgress<InstallProgress>? progress) => _progress = progress;

        public void SetEstimatedBytes(long total)
        {
            if (total > 0) BytesTotal = total;
        }

        public void Report(string stage, string detail, double fraction, long bytesDone, long bytesTotal)
        {
            BytesDone = bytesDone;
            if (bytesTotal > 0) BytesTotal = bytesTotal;
            var now = DateTime.UtcNow;
            if ((now - _last).TotalMilliseconds < 80) return;
            if (_speed <= 0 || (now - _last).TotalSeconds > 0.4)
            {
                var delta = bytesDone - _lastBytes;
                var seconds = Math.Max(0.001, (now - _last).TotalSeconds);
                _speed = _speed <= 0 ? delta / seconds : _speed * 0.7 + delta / seconds * 0.3;
                _lastBytes = bytesDone;
                _last = now;
            }

            _progress?.Report(new InstallProgress
            {
                Stage = stage,
                Detail = detail,
                Fraction = Math.Clamp(fraction, 0, 1),
                BytesDone = bytesDone,
                BytesTotal = bytesTotal,
                BytesPerSecond = Math.Max(0, _speed)
            });
        }

        public void ReportStage(string stage, int totalFiles, int doneFiles, long done, long total, double from, double to)
        {
            var stageFraction = total > 0 ? (double)done / total : totalFiles > 0 ? (double)doneFiles / totalFiles : 0;
            var detail = totalFiles > 0 ? $"{Math.Min(doneFiles, totalFiles):N0} / {totalFiles:N0} 个文件" : "正在处理…";
            Report(stage, detail, from + (to - from) * Math.Clamp(stageFraction, 0, 1), done, total);
        }
    }
}

public sealed class FabricLoaderInfo
{
    [System.Text.Json.Serialization.JsonPropertyName("loader")]
    public FabricLoaderVersion? Loader { get; set; }
}

public sealed class FabricLoaderVersion
{
    [System.Text.Json.Serialization.JsonPropertyName("version")] public string Version { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("stable")] public bool Stable { get; set; }
}
