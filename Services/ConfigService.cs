using System.Text.Encodings.Web;
using System.Text.Json;
using MicLauncher.Models;

namespace MicLauncher.Services;

public sealed class ConfigService
{
    // Portable by default: data lives next to the launcher, which also avoids
    // restrictions some Windows accounts place on Roaming AppData.
    public static string RootDirectory { get; } = ResolveRootDirectory();

    public static string LogDirectory { get; } = Path.Combine(RootDirectory, "logs");
    public static string CacheDirectory { get; } = Path.Combine(RootDirectory, "cache");
    public static string ConfigFile { get; } = Path.Combine(RootDirectory, "config.json");

    private static string ResolveRootDirectory()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "data"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MicLauncher"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MicLauncher")
        };

        foreach (var candidate in candidates)
        {
            try
            {
                Directory.CreateDirectory(candidate);
                var probe = Path.Combine(candidate, ".write-test");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return candidate;
            }
            catch
            {
                // Try the next writable location.
            }
        }

        var fallback = Path.Combine(Path.GetTempPath(), "MicLauncher");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _gate = new();

    public AppSettings Settings { get; private set; } = new();

    public void Load()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(CacheDirectory);
        try
        {
            if (!File.Exists(ConfigFile))
            {
                Settings = new AppSettings();
                return;
            }

            var json = File.ReadAllText(ConfigFile);
            Settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            Sanitize();
        }
        catch (Exception ex)
        {
            Log.Warn("读取配置失败，已使用默认配置。", ex);
            TryBackupBrokenConfig();
            Settings = new AppSettings();
        }
    }

    private static void TryBackupBrokenConfig()
    {
        try
        {
            if (File.Exists(ConfigFile))
                File.Copy(ConfigFile, ConfigFile + ".broken", true);
        }
        catch
        {
            // ignored
        }
    }

    private void Sanitize()
    {
        if (string.IsNullOrWhiteSpace(Settings.GameDirectory))
            Settings.GameDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        Settings.MemoryMb = Math.Clamp(Settings.MemoryMb, 1024, 65536);
        Settings.DownloadThreads = Math.Clamp(Settings.DownloadThreads, 4, 64);
        if (Settings.DownloadSource is not ("Official" or "BMCLAPI"))
            Settings.DownloadSource = "Official";
        if (Settings.UpdateSource is not ("GitHub" or "Mirror" or "Official"))
            Settings.UpdateSource = "Official";
        if (string.IsNullOrWhiteSpace(Settings.UpdateMirror))
            Settings.UpdateMirror = "https://gh-proxy.com/";
        if (Settings.UpdateChannel is not ("Latest" or "Beta" or "Priority"))
            Settings.UpdateChannel = "Latest";
        Settings.LicenseDeviceId ??= "";
        Settings.Accounts ??= new List<Account>();
        Settings.Servers ??= new List<GameServer>();
        Settings.RecentServers ??= new List<RecentServer>();
        Settings.LastPlayed ??= new Dictionary<string, DateTime>();
        Settings.FavoriteVersions ??= new List<string>();
        Settings.VersionResources ??= new Dictionary<string, List<string>>();
    }

    public void Save()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(RootDirectory);
                var json = JsonSerializer.Serialize(Settings, JsonOptions);
                var tmp = ConfigFile + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, ConfigFile, true);
            }
            catch (Exception ex)
            {
                Log.Warn("保存配置失败。", ex);
            }
        }
    }
}
