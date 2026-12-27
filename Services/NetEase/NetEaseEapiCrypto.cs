using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>网易云桌面端 EAPI 协议的最小加密实现（AES-128-ECB + PKCS7）。</summary>
internal static class NetEaseEapiCrypto
{
    private const string EapiKey = "e82ckenh8dichen8";
    private const string Md5Separator = "-36cd479b6b5-";
    private const string EncryptedPrefix = "#14";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 生成 params：payload = path-36cd479b6b5-json-36cd479b6b5-md5("nobody"+path+"use"+json+"md5forencrypt")，
    /// 再用 e82ckenh8dichen8 做 AES-128-ECB/PKCS7，输出大写十六进制。
    /// </summary>
    public static string Encrypt(string apiPath, IReadOnlyDictionary<string, object?> payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var digest = Md5HexLower($"nobody{apiPath}use{json}md5forencrypt");
        var plain = $"{apiPath}{Md5Separator}{json}{Md5Separator}{digest}";
        var plainBytes = Encoding.UTF8.GetBytes(plain);

        using var aes = Aes.Create();
        aes.Key = Encoding.ASCII.GetBytes(EapiKey);
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        var cipher = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
        return Convert.ToHexString(cipher);
    }

    /// <summary>若响应以 #14 开头则解密其后的十六进制 AES-ECB 密文，否则原样返回（去除首尾空白）。</summary>
    public static string DecryptIfWrapped(string body)
    {
        var trimmed = body.Trim();
        if (!trimmed.StartsWith(EncryptedPrefix, StringComparison.Ordinal)) return trimmed;

        var hex = trimmed[EncryptedPrefix.Length..];
        if (hex.Any(char.IsWhiteSpace)) hex = string.Concat(hex.Where(c => !char.IsWhiteSpace(c)));
        try
        {
            var cipher = Convert.FromHexString(hex);
            using var aes = Aes.Create();
            aes.Key = Encoding.ASCII.GetBytes(EapiKey);
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.PKCS7;
            using var decryptor = aes.CreateDecryptor();
            var plain = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new NetEaseApiException("接口响应解密失败，返回内容可能已损坏。", null, null, ex);
        }
    }

    /// <summary>UTF-8 文本的小写 MD5 十六进制摘要（登录密码同样使用该形式）。</summary>
    internal static string Md5HexLower(string text) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
