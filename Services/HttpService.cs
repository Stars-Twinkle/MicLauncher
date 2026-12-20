using System.Collections.Concurrent;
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

    // 正在下载的目标文件（完整路径）：同一目标只允许一个任务写入，避免两个任务并发写同一个 .part
    // （典型场景：同时安装 Fabric 26.2 与“为服务器安装原版 26.2”）。
    private static readonly ConcurrentDictionary<string, byte> ActiveDownloads = new(StringComparer.OrdinalIgnoreCase);
    // 下载空闲超时：超过这么久没有收到任何数据就中断本次尝试，由上层续传 / 切换镜像重试。
    private const int IdleTimeoutSeconds = 20;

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
        var key = Path.GetFullPath(targetPath);
        // 同一目标文件已被其他任务下载：直接报明确的“占用”错误，不并发写同一个 .part，也不当作网络错误重试。
        if (!ActiveDownloads.TryAdd(key, 0))
            throw new FileInUseException($"文件正被其他任务下载：{Path.GetFileName(targetPath)}，请等待该任务完成后再试。");
        try
        {
            await DownloadFileCoreAsync(url, targetPath, bytesProgress, ct, expectedSize).ConfigureAwait(false);
        }
        catch (Exception ex) when (InstallErrors.IsFileBusy(ex))
        {
            throw; // 已经是明确的占用错误，保留原文
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            // 其它进程/程序占用了目标文件或 .part：明确告知占用，不伪装成“下载失败 / 请检查网络”。
            throw new FileInUseException($"文件正被其他程序占用：{Path.GetFileName(targetPath)}，请关闭占用该文件的程序后再试。", ex);
        }
        finally
        {
            ActiveDownloads.TryRemove(key, out _);
        }
    }

    private static bool IsSharingViolation(IOException ex)
    {
        var code = ex.HResult & 0xFFFF;
        if (code == 32 || code == 33) return true; // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
        var m = ex.Message;
        return m.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
               || m.Contains("正由另一进程使用", StringComparison.Ordinal)
               || m.Contains("被另一进程使用", StringComparison.Ordinal);
    }

    private static async Task DownloadFileCoreAsync(string url, string targetPath, Action<long>? bytesProgress,
        CancellationToken ct, long expectedSize)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var tmp = targetPath + ".part";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            long existing = 0;
            try
            {
                if (File.Exists(tmp)) existing = new FileInfo(tmp).Length;
            }
            catch { existing = 0; }

            // 残片比目标还大：不可信，删掉重下。
            if (expectedSize > 0 && existing > expectedSize)
            {
                try { File.Delete(tmp); } catch { }
                existing = 0;
            }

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

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);

            // 空闲超时：下载过程中超过 IdleTimeoutSeconds 未收到任何数据 → 中断本次尝试，
            // 保留 .part 继续续传 / 由上层切换镜像重试，避免连接假死时无限等待。
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                idle.CancelAfter(TimeSpan.FromSeconds(IdleTimeoutSeconds));
                using var response = await DownloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token)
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

                await using (var input = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false))
                await using (var output = new FileStream(tmp, appending ? FileMode.Append : FileMode.Create,
                                 FileAccess.Write, FileShare.None, 128 * 1024, true))
                {
                    var buffer = new byte[128 * 1024];
                    while (true)
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(IdleTimeoutSeconds)); // 每读到数据就重置空闲计时
                        var read = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                        if (read <= 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), idle.Token).ConfigureAwait(false);
                        bytesProgress?.Invoke(read);
                    }
                }

                File.Move(tmp, targetPath, true);
                return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 空闲超时（不是用户取消）：首次 → 保留 .part 续传再试一次；
                // 再次超时 → 抛普通 IO 错误，交给上层按网络/镜像回退逻辑重试。
                if (attempt == 0) continue;
                throw new IOException($"下载超时：超过 {IdleTimeoutSeconds} 秒未收到数据", new TimeoutException());
            }
        }

        throw new IOException("下载失败：无法确定续传起点，请重试。");
    }
}
