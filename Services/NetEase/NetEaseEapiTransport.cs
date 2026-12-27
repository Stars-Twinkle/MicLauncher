using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>
/// 网易云 EAPI 传输层：设备指纹、Cookie 吸收、串行节流、拒绝重定向与一次风控重试都在这里完成。
/// 同一实例上的请求严格串行，且两次请求完成之间至少间隔 160 ms。
/// </summary>
internal sealed class NetEaseEapiTransport : IDisposable
{
    private const string DefaultHost = "https://interface.music.163.com";
    private const string DesktopUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36 Edg/124.0.0.0";
    private const int MinRequestIntervalMs = 160;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RiskRetryDelay = TimeSpan.FromSeconds(8);

    private readonly HttpClient _http;
    private readonly NetEaseCookieJar _jar;
    private readonly string _fallbackDeviceId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _lastCompletedAt;
    private int _disposed;

    public NetEaseEapiTransport(NetEaseCookieJar jar)
    {
        ArgumentNullException.ThrowIfNull(jar);
        _jar = jar;
        var existing = jar.Get("deviceId");
        _fallbackDeviceId = string.IsNullOrWhiteSpace(existing) ? GenerateDeviceId() : existing!;
        ApplyFingerprint();

        var handler = new SocketsHttpHandler
        {
            // 拒绝重定向：避免 307/308 重发 POST 时把会话 Cookie 带到其他地址。
            AllowAutoRedirect = false,
            // Cookie 统一由 NetEaseCookieJar 维护，禁止 HttpClient 自己保存一份。
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            // 超时由每次请求的 CancellationTokenSource 控制，便于区分用户取消与超时。
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>发送 EAPI POST。apiPath 为 /api/... 形式；返回已解包的 JSON 对象（克隆，独立于文档生命周期）。</summary>
    public async Task<JsonElement> PostAsync(
        string apiPath,
        IReadOnlyDictionary<string, object?>? body,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrEmpty(apiPath) || !apiPath.StartsWith("/api/", StringComparison.Ordinal))
            throw new ArgumentException("EAPI 路径必须以 /api/ 开头。", nameof(apiPath));

        try
        {
            return await SendOnceAsync(apiPath, body, ct).ConfigureAwait(false);
        }
        catch (NetEaseApiException ex) when (IsRiskCode(ex.Code))
        {
            // 触发风控（-462 / -460 / 406）时等待 8 秒只重试一次；等待期间响应取消。
            await Task.Delay(RiskRetryDelay, ct).ConfigureAwait(false);
            return await SendOnceAsync(apiPath, body, ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonElement> SendOnceAsync(
        string apiPath,
        IReadOnlyDictionary<string, object?>? body,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var wait = _lastCompletedAt + MinRequestIntervalMs - Environment.TickCount64;
            if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), ct).ConfigureAwait(false);

            ApplyFingerprint();
            var header = BuildHeader();
            var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (body is not null)
            {
                foreach (var (key, value) in body) payload[key] = value;
            }
            payload["header"] = header;

            var encrypted = NetEaseEapiCrypto.Encrypt(apiPath, payload);
            var url = DefaultHost + "/eapi" + apiPath["/api".Length..];

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
            request.Headers.TryAddWithoutValidation("Referer", "https://music.163.com");
            request.Headers.TryAddWithoutValidation("Origin", "https://music.163.com");
            request.Headers.TryAddWithoutValidation("User-Agent", DesktopUserAgent);
            var cookie = BuildCookieHeader();
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);

            var content = new ByteArrayContent(Encoding.ASCII.GetBytes("params=" + Uri.EscapeDataString(encrypted)));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
            request.Content = content;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);
            try
            {
                using var response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
                AbsorbCookies(response);

                var status = (int)response.StatusCode;
                var raw = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                var text = NetEaseEapiCrypto.DecryptIfWrapped(raw);
                var root = ParseLooseObject(text, apiPath, status);
                var code = NetEaseJson.GetInt(root, "code");
                var serverMessage = NetEaseJson.GetString(root, "message", "msg");

                if (status < 200 || status >= 300)
                {
                    throw new NetEaseApiException(
                        NetEaseApiErrors.BuildMessage(DescribePath(apiPath), code ?? status, status, serverMessage),
                        code ?? status, status);
                }
                if (code is int apiCode && (apiCode < 0 || apiCode == 406))
                {
                    throw new NetEaseApiException(
                        NetEaseApiErrors.BuildMessage(DescribePath(apiPath), apiCode, status, serverMessage),
                        apiCode, status);
                }
                return root;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new NetEaseApiException(
                    $"{DescribePath(apiPath)}超时（{RequestTimeout.TotalSeconds:0} 秒内未响应），请检查网络后重试。",
                    408);
            }
            catch (HttpRequestException ex)
            {
                throw new NetEaseApiException(
                    $"{DescribePath(apiPath)}失败：网络错误，无法连接网易云音乐接口（{ex.Message}）",
                    null, null, ex);
            }
            catch (IOException ex)
            {
                throw new NetEaseApiException(
                    $"{DescribePath(apiPath)}失败：读取响应时网络中断（{ex.Message}）",
                    null, null, ex);
            }
        }
        finally
        {
            _lastCompletedAt = Environment.TickCount64;
            _gate.Release();
        }
    }

    /// <summary>风控要求完整的设备指纹。已有值（例如从持久化恢复的 deviceId）优先保留，只补缺失项。</summary>
    private void ApplyFingerprint()
    {
        SetIfMissing("os", "pc");
        SetIfMissing("appver", "3.1.17.204416");
        SetIfMissing("osver", "Microsoft-Windows-10-Professional-build-19045-64bit");
        SetIfMissing("channel", "netease");
        SetIfMissing("deviceId", _fallbackDeviceId);
        SetIfMissing("versioncode", "140");
    }

    private void SetIfMissing(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(_jar.Get(name))) _jar.Set(name, value);
    }

    /// <summary>参与加密请求体与 Cookie 头的设备指纹；MUSIC_U / MUSIC_A 仅在已登录时附加。</summary>
    private Dictionary<string, string> BuildHeader()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nowText = now.ToString(CultureInfo.InvariantCulture);
        var header = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["osver"] = _jar.Get("osver") ?? "Microsoft-Windows-10-Professional-build-19045-64bit",
            ["deviceId"] = _jar.Get("deviceId") ?? _fallbackDeviceId,
            ["os"] = _jar.Get("os") ?? "pc",
            ["appver"] = _jar.Get("appver") ?? "3.1.17.204416",
            ["versioncode"] = _jar.Get("versioncode") ?? "140",
            ["mobilename"] = _jar.Get("mobilename") ?? "",
            ["buildver"] = nowText[..10],
            ["resolution"] = "1920x1080",
            ["__csrf"] = _jar.Get("__csrf") ?? "",
            ["channel"] = _jar.Get("channel") ?? "netease",
            ["requestId"] = $"{nowText}_{Random.Shared.Next(1000):D4}",
        };
        if (_jar.Get("MUSIC_U") is { Length: > 0 } musicU) header["MUSIC_U"] = musicU;
        if (_jar.Get("MUSIC_A") is { Length: > 0 } musicA) header["MUSIC_A"] = musicA;
        return header;
    }

    /// <summary>Cookie 头 = 容器原样内容 + 指纹字段（不含 requestId / __csrf / MUSIC_U / MUSIC_A，与参考实现一致）。</summary>
    private string BuildCookieHeader()
    {
        if (_jar.IsEmpty) return "";
        var header = BuildHeader();
        var parts = new List<string> { _jar.Header() };
        foreach (var (name, value) in header)
        {
            if (name is "requestId" or "__csrf" or "MUSIC_U" or "MUSIC_A") continue;
            parts.Add($"{name}={Uri.EscapeDataString(value)}");
        }
        return string.Join("; ", parts.Where(part => part.Length > 0));
    }

    private void AbsorbCookies(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            _jar.AbsorbSetCookie(setCookies);
        // 个别代理会把 Set-Cookie 放进内容头，兜底吸收一次。
        if (response.Content.Headers.TryGetValues("Set-Cookie", out var contentCookies))
            _jar.AbsorbSetCookie(contentCookies);
    }

    private static JsonElement ParseLooseObject(string text, string apiPath, int status)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            throw new NetEaseApiException(
                $"{DescribePath(apiPath)}失败：接口返回了空响应（HTTP {status}）。", null, status);
        }

        try
        {
            return ParseObjectCore(trimmed);
        }
        catch (JsonException)
        {
            // 服务端偶发把两个 JSON 对象拼在一起（如 {...}{...}），只取第一个对象。
            var boundary = trimmed.IndexOf("}{", StringComparison.Ordinal);
            if (boundary > 0)
            {
                try
                {
                    return ParseObjectCore(trimmed[..(boundary + 1)]);
                }
                catch (JsonException)
                {
                    // 落到下方统一错误。
                }
            }
            throw new NetEaseApiException(
                $"{DescribePath(apiPath)}失败：接口返回了无法解析的内容（HTTP {status}）。", null, status);
        }
    }

    private static JsonElement ParseObjectCore(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("根节点不是 JSON 对象。");
        return document.RootElement.Clone();
    }

    private static bool IsRiskCode(int? code) => code is -462 or -460 or 406;

    private static string DescribePath(string apiPath)
    {
        if (apiPath.StartsWith("/api/v1/album/", StringComparison.Ordinal)) return "获取专辑详情";
        return apiPath switch
        {
            "/api/cloudsearch/pc" => "搜索歌曲",
            "/api/song/enhance/player/url/v1" => "获取播放地址",
            "/api/song/lyric" => "获取歌词",
            "/api/login/qrcode/unikey" => "生成登录二维码",
            "/api/login/qrcode/client/login" => "查询二维码登录状态",
            "/api/nuser/account/get" => "获取账号信息",
            "/api/user/playlist" => "获取歌单列表",
            "/api/v6/playlist/detail" => "获取歌单详情",
            "/api/personalized/playlist" => "获取推荐歌单",
            "/api/v3/discovery/recommend/songs" => "获取每日推荐",
            "/api/v3/song/detail" => "获取歌曲详情",
            "/api/radio/like" => "收藏歌曲",
            "/api/playlist/manipulate/tracks" => "编辑歌单歌曲",
            "/api/playlist/create" => "新建歌单",
            "/api/music-vip-membership/front/vip/info" => "获取会员信息",
            "/api/w/login/cellphone" => "手机号登录",
            "/api/w/login" => "邮箱登录",
            "/api/sms/captcha/sent" => "发送短信验证码",
            _ => "调用网易云接口",
        };
    }

    private static string GenerateDeviceId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(26));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // 只释放 HttpClient；SemaphoreSlim 不持有非托管句柄，刻意不 Dispose，避免与进行中的请求竞争。
        _http.Dispose();
    }
}
