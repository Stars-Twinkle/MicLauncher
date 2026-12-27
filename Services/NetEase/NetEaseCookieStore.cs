using System.Text;

namespace MicLauncher.Services;

/// <summary>
/// 网易云音乐登录 Cookie 的本地持久化（DPAPI 加密，仅当前 Windows 用户可解密）。
/// 与启动器 config.json 分开存放，Overlay 进程可以独立保存而不会覆盖主窗口的配置。
/// </summary>
internal static class NetEaseCookieStore
{
    private static string FilePath => Path.Combine(ConfigService.RootDirectory, "netease-music.dat");

    public static string Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return "";
            var protectedText = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (protectedText.Length == 0) return "";
            return SecretProtector.Unprotect(protectedText);
        }
        catch (Exception ex)
        {
            Log.Warn("读取网易云音乐登录态失败", ex);
            return "";
        }
    }

    public static void Save(string cookieJson)
    {
        if (string.IsNullOrWhiteSpace(cookieJson)) return;
        var protectedText = SecretProtector.Protect(cookieJson);
        if (string.IsNullOrWhiteSpace(protectedText))
            throw new InvalidOperationException("无法加密保存网易云音乐登录态。");
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, protectedText, new UTF8Encoding(false));
    }

    public static void Clear()
    {
        try
        {
            var path = FilePath;
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Warn("清除网易云音乐登录态失败", ex);
        }
    }
}
