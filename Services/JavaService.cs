using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MicLauncher.Services;

public sealed class JavaInfo
{
    public string Path { get; set; } = "";
    public string Version { get; set; } = "";
    public int Major { get; set; }
    public string Vendor { get; set; } = "";
    public bool Is64Bit { get; set; }
    public string Display => $"Java {Version}{(string.IsNullOrWhiteSpace(Vendor) ? "" : " · " + Vendor)}";
}

public sealed class JavaService
{
    private readonly List<JavaInfo> _candidates = new();
    private readonly object _gate = new();

    public IReadOnlyList<JavaInfo> Candidates
    {
        get { lock (_gate) return _candidates.ToList(); }
    }

    public async Task<IReadOnlyList<JavaInfo>> ScanAsync(string preferredPath, string? minecraftDirectory = null,
        CancellationToken ct = default)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddJavaPath(paths, preferredPath);
        AddJavaPath(paths, Environment.GetEnvironmentVariable("JAVA_HOME") ?? "");
        foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            AddJavaPath(paths, p);

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            foreach (var root in new[] { "SOFTWARE\\JavaSoft\\JDK", "SOFTWARE\\JavaSoft\\Java Runtime Environment",
                         "SOFTWARE\\Eclipse Adoptium\\JDK", "SOFTWARE\\Eclipse Adoptium\\JRE",
                         "SOFTWARE\\Microsoft\\JDK", "SOFTWARE\\Azul Systems\\Zulu",
                         "SOFTWARE\\BellSoft\\LibericaJDK", "SOFTWARE\\Amazon Corretto" })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view).OpenSubKey(root);
                    if (baseKey is null) continue;
                    foreach (var sub in baseKey.GetSubKeyNames())
                    {
                        using var key = baseKey.OpenSubKey(sub);
                        var home = key?.GetValue("JavaHome") as string;
                        if (!string.IsNullOrWhiteSpace(home)) AddJavaPath(paths, home);
                    }
                }
                catch { }
            }
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Java"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Eclipse Adoptium"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Zulu"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BellSoft"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Amazon Corretto"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Minecraft Launcher", "runtime"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Minecraft Launcher", "runtime"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Java"),
            Path.Combine(localAppData, "Programs", "Eclipse Adoptium"),
            Path.Combine(appData, ".minecraft", "runtime"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".jdks"),
            Path.Combine(ConfigService.RootDirectory, "java"),
        };
        if (!string.IsNullOrWhiteSpace(minecraftDirectory))
            roots.Add(Path.Combine(minecraftDirectory, "runtime"));

        // The Microsoft Store Java launcher stores its managed runtime under a package cache.
        try
        {
            foreach (var package in Directory.EnumerateDirectories(
                         Path.Combine(localAppData, "Packages"), "Microsoft.4297127D64EC6*"))
                roots.Add(Path.Combine(package, "LocalCache", "Local", "runtime"));
        }
        catch { }

        foreach (var root in roots.Where(Directory.Exists))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                    AddJavaPath(paths, dir);
            }
            catch { }
        }

        var found = new List<JavaInfo>();
        foreach (var path in paths.Take(80))
        {
            ct.ThrowIfCancellationRequested();
            var info = await ProbeAsync(path, ct).ConfigureAwait(false);
            if (info is not null && found.All(x => !x.Path.Equals(info.Path, StringComparison.OrdinalIgnoreCase)))
                found.Add(info);
        }

        lock (_gate)
        {
            _candidates.Clear();
            _candidates.AddRange(found.OrderByDescending(x => x.Major).ThenBy(x => x.Vendor));
        }

        Log.Info($"Java 扫描完成，共发现 {found.Count} 个运行时。");
        return Candidates;
    }

    /// <summary>
    /// 删除 Java 下载残片（用户取消后调用）。完整的 zip 缓存会保留，
    /// 因为那是有效内容；只清掉不可能再用到的 <c>.part</c>。
    /// </summary>
    public void CleanupPartialDownloads()
    {
        try
        {
            var dir = Path.Combine(ConfigService.CacheDirectory, "java");
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "*.part"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("清理 Java 下载残片失败", ex);
        }
    }

    public async Task<JavaInfo> InstallJavaRuntimeAsync(int major, IProgress<JavaInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        var managedRoot = Path.Combine(ConfigService.RootDirectory, "java");
        var installDir = Path.Combine(managedRoot, $"zulu-{major}");
        var existingJava = Path.Combine(installDir, "bin", "java.exe");
        if (File.Exists(existingJava))
        {
            var existing = await ProbeAsync(existingJava, ct).ConfigureAwait(false);
            if (existing is not null && existing.Major >= major) return existing;
        }

        progress?.Report(new JavaInstallProgress { Stage = "获取 Java 版本信息", Fraction = 0.02 });
        var api = $"https://api.azul.com/metadata/v1/zulu/packages/?java_version={major}" +
                  "&os=windows&arch=x64&archive_type=zip&java_package_type=jre&latest=true" +
                  "&release_status=ga&availability_types=CA";
        var releases = await HttpService.GetJsonAsync<List<AzulPackage>>(api, ct).ConfigureAwait(false);
        var package = releases.FirstOrDefault(x => !x.Name.Contains("-fx-", StringComparison.OrdinalIgnoreCase))
                      ?? releases.FirstOrDefault();
        if (package is null || string.IsNullOrWhiteSpace(package.DownloadUrl))
            throw new InvalidOperationException($"无法从 Azul 获取 Java {major} 的 Windows x64 JRE。");

        var packageDir = Path.Combine(ConfigService.CacheDirectory, "java");
        Directory.CreateDirectory(packageDir);
        var zipPath = Path.Combine(packageDir, package.Name);
        var total = 0L;
        try
        {
            using var head = await HttpService.Client.SendAsync(
                new HttpRequestMessage(HttpMethod.Head, package.DownloadUrl), ct).ConfigureAwait(false);
            total = head.Content.Headers.ContentLength ?? 0;
        }
        catch { }

        var done = 0L;
        var clock = Stopwatch.StartNew();
        var lastReport = DateTime.MinValue;
        if (!File.Exists(zipPath) || total <= 0 || new FileInfo(zipPath).Length != total)
        {
            progress?.Report(new JavaInstallProgress
            {
                Stage = $"下载 Zulu JRE {major}",
                Fraction = 0.08,
                BytesTotal = total
            });
            await HttpService.DownloadFileAsync(package.DownloadUrl, zipPath, n =>
            {
                done = Interlocked.Add(ref done, n);
                var now = DateTime.UtcNow;
                if ((now - lastReport).TotalMilliseconds < 120) return;
                lastReport = now;
                var fraction = total > 0 ? 0.08 + 0.72 * Math.Min(1, (double)done / total) : 0.4;
                progress?.Report(new JavaInstallProgress
                {
                    Stage = $"下载 Zulu JRE {major}",
                    Detail = total > 0
                        ? $"{done / 1024d / 1024:0.0} / {total / 1024d / 1024:0.0} MB"
                        : $"{done / 1024d / 1024:0.0} MB",
                    Fraction = fraction,
                    BytesDone = done,
                    BytesTotal = total,
                    BytesPerSecond = clock.Elapsed.TotalSeconds > 0 ? done / clock.Elapsed.TotalSeconds : 0
                });
            }, ct).ConfigureAwait(false);
        }

        progress?.Report(new JavaInstallProgress { Stage = "解压 Java 运行时", Fraction = 0.88 });
        var extractDir = Path.Combine(ConfigService.CacheDirectory, "java", $"extract-{Guid.NewGuid():N}");
        try
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, extractDir), ct).ConfigureAwait(false);
            var javaExe = Directory.EnumerateFiles(extractDir, "java.exe", SearchOption.AllDirectories)
                .FirstOrDefault(x => string.Equals(Path.GetFileName(Path.GetDirectoryName(x)), "bin",
                    StringComparison.OrdinalIgnoreCase));
            if (javaExe is null) throw new InvalidOperationException("Java 安装包中未找到 bin\\java.exe。");
            var home = Directory.GetParent(Path.GetDirectoryName(javaExe)!)!.FullName;
            Directory.CreateDirectory(managedRoot);
            if (Directory.Exists(installDir)) Directory.Delete(installDir, true);
            await Task.Run(() => Directory.Move(home, installDir), ct).ConfigureAwait(false);
        }
        finally
        {
            try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true); } catch { }
        }

        var installedPath = Path.Combine(installDir, "bin", "java.exe");
        var info = await ProbeAsync(installedPath, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException("Java 已解压，但无法启动。");
        progress?.Report(new JavaInstallProgress
        {
            Stage = "Java 安装完成",
            Detail = info.Display,
            Fraction = 1.0
        });
        Log.Info($"已安装 Azul Zulu Java {info.Version}：{installedPath}");
        return info;
    }

    public JavaInfo? ChooseBest(int requiredMajor, string preferredPath)
    {
        var list = Candidates;
        if (!string.IsNullOrWhiteSpace(preferredPath))
        {
            var normalized = NormalizeJavaPath(preferredPath);
            var preferred = list.FirstOrDefault(x => x.Path.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null && preferred.Major >= requiredMajor) return preferred;
        }

        return list.Where(x => x.Major == requiredMajor).OrderByDescending(x => x.Version).FirstOrDefault()
               ?? list.Where(x => x.Major > requiredMajor).OrderBy(x => x.Major).ThenByDescending(x => x.Version).FirstOrDefault()
               ?? list.Where(x => x.Major < requiredMajor).OrderByDescending(x => x.Major).FirstOrDefault();
    }

    public static string NormalizeJavaPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        path = path.Trim().Trim('"');
        try
        {
            if (Directory.Exists(path))
            {
                var java = Path.Combine(path, "bin", "java.exe");
                if (File.Exists(java)) return java;
                var javaw = Path.Combine(path, "bin", "javaw.exe");
                if (File.Exists(javaw)) return javaw;
                var direct = Directory.EnumerateFiles(path, "java.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (direct is not null) return direct;
            }
            else if (File.Exists(path))
            {
                if (path.EndsWith("javaw.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var java = Path.Combine(Path.GetDirectoryName(path)!, "java.exe");
                    if (File.Exists(java)) return java;
                }
                return path;
            }
        }
        catch { }
        return path;
    }

    private static void AddJavaPath(ISet<string> set, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            var path = raw.Trim().Trim('"');
            if (Directory.Exists(path))
            {
                var java = Path.Combine(path, "bin", "java.exe");
                var javaw = Path.Combine(path, "bin", "javaw.exe");
                if (File.Exists(java)) set.Add(java);
                else if (File.Exists(javaw)) set.Add(javaw);
            }
            else if (File.Exists(path) && Path.GetFileName(path).StartsWith("java", StringComparison.OrdinalIgnoreCase))
            {
                set.Add(path);
            }
        }
        catch { }
    }

    public static async Task<JavaInfo?> ProbeAsync(string path, CancellationToken ct = default)
    {
        path = NormalizeJavaPath(path);
        if (!File.Exists(path)) return null;
        try
        {
            var psi = new ProcessStartInfo(path, "-XshowSettings:properties -version")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var process = Process.Start(psi);
            if (process is null) return null;
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { }
                return null;
            }

            var text = await stdout.ConfigureAwait(false) + "\n" + await stderr.ConfigureAwait(false);
            var versionMatch = Regex.Match(text, @"java\.version\s*=\s*([^\r\n]+)");
            var version = versionMatch.Success ? versionMatch.Groups[1].Value.Trim() : "";
            if (string.IsNullOrEmpty(version))
            {
                var vm = Regex.Match(text, @"(?:java|openjdk) version ""([^""]+)""");
                if (vm.Success) version = vm.Groups[1].Value;
            }
            if (string.IsNullOrEmpty(version)) return null;
            var major = ParseMajor(version);
            var vendorMatch = Regex.Match(text, @"java\.vendor\s*=\s*([^\r\n]+)");
            var archMatch = Regex.Match(text, @"os\.arch\s*=\s*([^\r\n]+)");
            return new JavaInfo
            {
                Path = path,
                Version = version,
                Major = major,
                Vendor = CleanVendor(vendorMatch.Success ? vendorMatch.Groups[1].Value.Trim() : ""),
                Is64Bit = !archMatch.Success || !archMatch.Groups[1].Value.Contains("86", StringComparison.Ordinal)
            };
        }
        catch
        {
            return null;
        }
    }

    private static string CleanVendor(string vendor)
    {
        if (string.IsNullOrWhiteSpace(vendor)) return "";
        if (vendor.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)) return "Microsoft";
        if (vendor.Contains("Adoptium", StringComparison.OrdinalIgnoreCase) ||
            vendor.Contains("Eclipse", StringComparison.OrdinalIgnoreCase)) return "Temurin";
        if (vendor.Contains("Azul", StringComparison.OrdinalIgnoreCase)) return "Zulu";
        if (vendor.Contains("BellSoft", StringComparison.OrdinalIgnoreCase)) return "Liberica";
        if (vendor.Contains("Amazon", StringComparison.OrdinalIgnoreCase)) return "Corretto";
        return vendor.Length > 28 ? vendor[..28] : vendor;
    }

    private static int ParseMajor(string version)
    {
        if (version.StartsWith("1."))
        {
            var rest = version[2..].Split('.', '-', '_', '+');
            return int.TryParse(rest.FirstOrDefault(), out var old) ? old : 8;
        }
        var first = version.Split('.', '-', '_', '+').FirstOrDefault();
        return int.TryParse(first, out var major) ? major : 0;
    }
}

public sealed class JavaInstallProgress
{
    public string Stage { get; init; } = "";
    public string Detail { get; init; } = "";
    public double Fraction { get; init; }
    public long BytesDone { get; init; }
    public long BytesTotal { get; init; }
    public double BytesPerSecond { get; init; }
}

internal sealed class AzulPackage
{
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("download_url")]
    public string DownloadUrl { get; set; } = "";
}
