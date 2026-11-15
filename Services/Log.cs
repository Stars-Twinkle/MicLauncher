using System.Text;

namespace MicLauncher.Services;

public static class Log
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(ConfigService.LogDirectory, "launcher.log");

    public static event Action<string>? LineWritten;

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message, Exception? ex = null) => Write("WARN", ex is null ? message : $"{message}\r\n{ex}");
    public static void Error(string message, Exception? ex = null) => Write("ERROR", ex is null ? message : $"{message}\r\n{ex}");
    public static void Game(string message) => Write("GAME", message);

    private static void Write(string level, string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {message}";
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, line + Environment.NewLine, Encoding.UTF8);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 4 * 1024 * 1024)
                    File.Move(FilePath, FilePath + ".old", true);
            }
        }
        catch
        {
            // Logging must never take the launcher down.
        }

        try { LineWritten?.Invoke(line); } catch { }
    }
}
