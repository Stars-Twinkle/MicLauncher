using System.Diagnostics;
using MicLauncher.Models;

namespace MicLauncher.Services;

/// <summary>启动器在游戏成功启动后通过命令行传给伴生 Overlay 进程的只读上下文。</summary>
public sealed class OverlayLaunchContext
{
    public int GamePid { get; init; }
    public string VersionDisplay { get; init; } = "";
    public string McName { get; init; } = "";
    public string McKind { get; init; } = "";
    public string MlName { get; init; } = "";
    public string MlEmail { get; init; } = "";
    public bool MlSignedIn { get; init; }
    public string ServerName { get; init; } = "";
    public string ServerLabel { get; init; } = "";
    public string ServerAddress { get; init; } = "";
    public long StartedAtUnix { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public string LogPath { get; init; } = "";

    public DateTimeOffset StartedAt =>
        StartedAtUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(StartedAtUnix) : DateTimeOffset.UtcNow;

    /// <summary>命令行是否带 --overlay（由 OverlayLauncher 在游戏成功启动后拉起时传入）。</summary>
    public static bool HasOverlayFlag(string[] args) =>
        args.Any(a => string.Equals(a, "--overlay", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 仅当带 --overlay 且带有效 --game-pid 时返回上下文；否则返回 null。
    /// 悬浮面板只能随实际启动的游戏进程启用，不存在无游戏 PID 的桌面预览模式。
    /// </summary>
    public static OverlayLaunchContext? TryParse(string[] args)
    {
        if (!HasOverlayFlag(args)) return null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal)) continue;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                map[arg] = args[++i];
            }
            else
            {
                map[arg] = "1";
            }
        }
        string Get(string key) => map.TryGetValue(key, out var v) ? v : "";
        var pid = int.TryParse(Get("--game-pid"), out var p) && p > 0 ? p : 0;
        if (pid <= 0) return null;
        var started = long.TryParse(Get("--started-at"), out var s) && s > 0 ? s : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new OverlayLaunchContext
        {
            GamePid = pid,
            VersionDisplay = Get("--version-display"),
            McName = Get("--mc-name"),
            McKind = Get("--mc-kind"),
            MlName = Get("--ml-name"),
            MlEmail = Get("--ml-email"),
            MlSignedIn = Get("--ml-signed-in") == "1",
            ServerName = Get("--server-name"),
            ServerLabel = Get("--server-label"),
            ServerAddress = Get("--server-address"),
            StartedAtUnix = started,
            LogPath = Get("--log-path")
        };
    }
}

/// <summary>在 Minecraft 进程成功启动后拉起同目录 MicLauncher.exe 的 --overlay 伴生进程。</summary>
public static class OverlayLauncher
{
    /// <summary>启动提示里展示的默认热键（实际热键被占用时 Overlay 会内部降级并自行显示）。</summary>
    public const string HotkeyLabel = "Shift+Tab";

    public static bool TryStart(AppState state, InstalledVersion version, Account account,
        GameServer? server, ServerAddress? address, LaunchResult result, out string error)
    {
        error = "";
        try
        {
            // 优先使用同目录的 apphost（即使当前进程由 dotnet 宿主拉起，也不会把 --overlay 传给 dotnet）。
            var exe = Path.Combine(AppContext.BaseDirectory, "MicLauncher.exe");
            if (!File.Exists(exe))
                exe = Environment.ProcessPath ?? "";
            if (!File.Exists(exe))
            {
                error = "找不到 MicLauncher.exe";
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory
            };
            void Add(string key, string? value)
            {
                psi.ArgumentList.Add(key);
                psi.ArgumentList.Add(value ?? "");
            }
            psi.ArgumentList.Add("--overlay");
            Add("--game-pid", result.Process.Id.ToString());
            Add("--version-display", version.DisplayName);
            Add("--mc-name", account.Name);
            Add("--mc-kind", account.KindName);
            Add("--ml-name", state.MlAuth.DisplayName);
            Add("--ml-email", state.MlAuth.Email);
            Add("--ml-signed-in", state.MlAuth.IsSignedIn ? "1" : "0");
            Add("--server-name", server?.Name ?? "");
            Add("--server-label", address?.DisplayLabel ?? "");
            Add("--server-address", address?.DisplayAddress ?? "");
            Add("--started-at", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
            Add("--log-path", result.LogPath);

            var process = Process.Start(psi);
            if (process is null)
            {
                error = "Overlay 进程未能启动";
                return false;
            }
            Log.Info($"悬浮面板已启动：pid={process.Id}, gamePid={result.Process.Id}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Warn("启动悬浮面板失败", ex);
            return false;
        }
    }
}
