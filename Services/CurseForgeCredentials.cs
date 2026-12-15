using System.Text;

namespace MicLauncher.Services;

/// <summary>
/// CurseForge API 凭据。
///
/// **密钥不进仓库**：构建前由 <c>tools/gen-secrets.ps1</c> 从环境变量
/// （<c>CURSEFORGE_API_KEY</c>）或密钥目录（<c>AIKey</c> / <c>F:\Key</c> 下的
/// <c>CurseForge.txt</c>）读取，逐字节 XOR 0xA7 后 Base64，写入
/// <c>Services/CurseForgeCredentials.Generated.cs</c>（已 gitignore），再编译进程序集。
/// 这个文件只保留解码逻辑，仓库里没有任何 key 的编码值。
///
/// 注意：这只防"明文被 grep"和随手翻源码，**不能防反编译** ——
/// 任何客户端内的凭据最终都可能被提取。
/// </summary>
internal static partial class CurseForgeCredentials
{
    private static string? _value;

    /// <summary>为空表示本次构建没有注入密钥（CurseForge 相关功能不可用）。</summary>
    public static string ApiKey => _value ??= Decode();

    public static bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);

    private static string Decode()
    {
        // Encoded 定义在 CurseForgeCredentials.Generated.cs（构建时生成）。
        var encoded = Encoded;
        if (string.IsNullOrWhiteSpace(encoded)) return "";

        var data = Convert.FromBase64String(encoded);
        for (var i = 0; i < data.Length; i++) data[i] ^= 0xA7;
        return Encoding.UTF8.GetString(data);
    }
}
