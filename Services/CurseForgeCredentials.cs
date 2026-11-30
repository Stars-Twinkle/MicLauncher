using System.Text;

namespace MicLauncher.Services;

internal static class CurseForgeCredentials
{
    private const string Encoded = "g5XGg5aXg9KU9O7k9onIlc3k9P3j4NPexd7M/tL+zZ7gluXU5s7MwNDL0+aW8s3ikZ+IxpXJ79Xj1t/w";
    private static string? _value;

    public static string ApiKey => _value ??= Decode();

    private static string Decode()
    {
        var data = Convert.FromBase64String(Encoded);
        for (var i = 0; i < data.Length; i++) data[i] ^= 0xA7;
        return Encoding.UTF8.GetString(data);
    }
}