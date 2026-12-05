using System.Reflection;

namespace MicLauncher.Services;

/// <summary>
/// 应用版本号的唯一来源，避免界面与启动参数里散落硬编码字符串。
/// 取 &lt;Version&gt; 生成的 AssemblyInformationalVersion；.NET 8 SDK 在 git 仓库中
/// 可能追加 "+&lt;commit&gt;" 后缀，这里统一截断。
/// </summary>
internal static class AppInfo
{
    public static string Version { get; } = Resolve();

    private static string Resolve()
    {
        var assembly = typeof(AppInfo).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var cut = informational.IndexOf('+');
            if (cut > 0) informational = informational[..cut];
            if (!string.IsNullOrWhiteSpace(informational)) return informational.Trim();
        }

        var version = assembly.GetName().Version;
        return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }
}
