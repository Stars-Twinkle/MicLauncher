using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MicLauncher.Services;

public sealed class ApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string Body { get; }

    public ApiException(HttpStatusCode statusCode, string body)
        : base($"HTTP {(int)statusCode}: {body}")
    {
        StatusCode = statusCode;
        Body = body;
    }
}

public static class HttpService
{
    public static HttpClient Client { get; } = CreateClient(decompress: true);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// 专用于文件下载的客户端：**不启用自动解压缩**。
    ///
    /// 原因：一旦请求带上 <c>Accept-Encoding</c>，部分 CDN（实测 Mojang 的 piston-meta）
    /// 会返回压缩变体并**忽略 Range**，断点续传就退化成整份重下。jar / zip 本身已压缩，
    /// 再协商一次也没有收益。
    /// </summary>
    private static HttpClient DownloadClient { get; } = CreateClient(decompress: false);

    private static HttpClient CreateClient(bool decompress)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = decompress ? DecompressionMethods.All : DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = 64,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        };
        var client = new HttpClient(handler)
        {
            // Some CDNs are more reliable over HTTP/1.1, and large asset files can
            // be tens of megabytes on a slow link. The UI provides explicit cancellation.
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            // 下载通道放宽超时：8 分钟会掐断大文件（整合包/Java 动辄几十上百 MB），
            // 取消由 UI 的 CancellationToken 负责。
            Timeout = decompress ? TimeSpan.FromMinutes(8) : TimeSpan.FromMinutes(60)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"MicLauncher/{AppInfo.Version} (Windows; +https://github.com/Stars-Twinkle/MicLauncher)");
        if (decompress) client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    public static async Task<T> GetJsonAsync<T>(string url, CancellationToken ct = default)
    {
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new ApiException(response.StatusCode, body);
        return JsonSerializer.Deserialize<T>(body, JsonOptions)
               ?? throw new InvalidOperationException("服务器返回了空 JSON。");
    }

    public static async Task<T> PostFormAsync<T>(string url, IEnumerable<KeyValuePair<string, string>> values,
        CancellationToken ct = default)
    {
        using var content = new FormUrlEncodedContent(values);
        using var response = await Client.PostAsync(url, content, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new ApiException(response.StatusCode, body);
        return JsonSerializer.Deserialize<T>(body, JsonOptions)
               ?? throw new InvalidOperationException("服务器返回了空 JSON。");
    }

    public static async Task<string> PostJsonRawAsync(string url, string json, CancellationToken ct = default,
        string? bearer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(bearer))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new ApiException(response.StatusCode, body);
        return body;
    }

    public static async Task<string> GetRawAsync(string url, string? bearer = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(bearer))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new ApiException(response.StatusCode, body);
        return body;
    }

    /// <summary>
    /// 下载单个文件。
    ///
    /// 支持断点续传：中断时保留 <c>.part</c> 残片，下次请求用 <c>Range</c> 只取剩余字节。
    /// 这样整合包 / Java 这类大文件在断网或超时后不必从头再来。
    /// <paramref name="expectedSize"/> 大于 0 时，会在残片已够大时直接落地。
    /// </summary>
    public static async Task DownloadFileAsync(string url, string targetPath, Action<long>? bytesProgress = null,
        CancellationToken ct = default, long expectedSize = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var tmp = targetPath + ".part";

        long existing = 0;
        try
        {
            if (File.Exists(tmp)) existing = new FileInfo(tmp).Length;
        }
        catch { existing = 0; }

        // 残片其实已经下完（上次只差改名）：直接落地。
        if (expectedSize > 0 && existing >= expectedSize)
        {
            try
            {
                File.Move(tmp, targetPath, true);
                return;
            }
            catch { existing = 0; }
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);

            using var response = await DownloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            // 续传起点已超过服务器上的文件长度：残片不可信，丢弃后从头再来一次。
            if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                try { File.Delete(tmp); } catch { }
                existing = 0;
                continue;
            }

            // 只有明确返回 206 才追加，否则（服务器不支持 Range 或文件已变）重写整个文件。
            var appending = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
            if (!appending) response.EnsureSuccessStatusCode();

            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(tmp, appending ? FileMode.Append : FileMode.Create,
                             FileAccess.Write, FileShare.None, 128 * 1024, true))
            {
                var buffer = new byte[128 * 1024];
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    bytesProgress?.Invoke(read);
                }
            }

            File.Move(tmp, targetPath, true);
            return;
        }

        throw new IOException("下载失败：无法确定续传起点，请重试。");
    }
}
