using System.Globalization;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>
/// 网易云音乐 EAPI 客户端（桌面端加密协议，不依赖浏览器或额外 NuGet 包）。
/// 覆盖：歌曲搜索、播放地址（默认 exhigh → higher → standard 自动降级）、歌词、二维码登录与账号信息。
///
/// 使用方式：
/// <code>
/// using var client = new NetEaseMusicClient();
/// client.ImportCookieJson(savedJson);                 // 可选：恢复上次的 Cookie 与 deviceId
/// var tracks = await client.SearchSongsAsync("晴天");
/// var play = await client.GetPlayUrlAsync(tracks[0].Id); // play.Url 可能为空，需看 play.Message
/// var qr = await client.CreateQrLoginAsync();          // 把 qr.Url 编码成二维码
/// var state = await client.PollQrLoginAsync(qr.Key);   // 约每 2 秒轮询，Code==803 即登录成功
/// var account = await client.GetAccountAsync();        // 未登录返回 null，不抛异常
/// savedJson = client.ExportCookieJson();               // 由调用方负责安全持久化
/// </code>
///
/// 线程安全：可被多个线程同时调用，内部请求严格串行并至少间隔 160 ms。
/// Dispose 只释放内部 HttpClient，不会清空或接管传入的 Cookie 容器。
/// 异常：接口/网络/解析错误统一为 <see cref="NetEaseApiException"/>（中文消息）；
/// 调用方取消时抛出 <see cref="OperationCanceledException"/>，不会被吞掉。
/// </summary>
public sealed partial class NetEaseMusicClient : IDisposable
{
    private static readonly string[] DefaultPlayLevels = { "exhigh", "higher", "standard" };

    private readonly NetEaseCookieJar _cookies;
    private readonly NetEaseEapiTransport _transport;
    private int _disposed;

    /// <summary>当前 Cookie 容器（包含设备指纹与登录票据）。</summary>
    public NetEaseCookieJar Cookies => _cookies;

    /// <summary>Cookie 容器里存在非空的 MUSIC_U 即视为已登录；票据实际有效性以接口为准。</summary>
    public bool IsLoggedIn => _cookies.IsLoggedIn;

    public NetEaseMusicClient()
        : this(new NetEaseCookieJar())
    {
    }

    /// <summary>使用调用方提供的容器（可与持久化解耦）；容器不会被复制，客户端 Dispose 也不会清空它。</summary>
    public NetEaseMusicClient(NetEaseCookieJar jar)
    {
        ArgumentNullException.ThrowIfNull(jar);
        _cookies = jar;
        _transport = new NetEaseEapiTransport(jar);
    }

    /// <summary>导出 Cookie 容器为 JSON（包含 MUSIC_U 与设备指纹，属于登录凭据，请勿写入日志或明文上传）。</summary>
    public string ExportCookieJson() => _cookies.ToJson();

    /// <summary>用导出的 JSON 替换当前 Cookie 容器；数据无效时抛 FormatException 且保留原容器。</summary>
    public void ImportCookieJson(string json) => _cookies.LoadJson(json);

    /// <summary>
    /// 搜索歌曲（/api/cloudsearch/pc，type=1）。返回空列表表示没有匹配结果；接口错误抛 NetEaseApiException。
    /// </summary>
    /// <param name="keyword">搜索关键词，不能为空白。</param>
    /// <param name="limit">返回数量，1–100，默认 30。</param>
    public async Task<IReadOnlyList<NetEaseTrack>> SearchSongsAsync(
        string keyword,
        int limit = 30,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSearchArguments(keyword, limit);

        var body = new Dictionary<string, object?>
        {
            ["s"] = keyword.Trim(),
            ["type"] = 1,
            ["limit"] = limit,
            ["offset"] = 0,
        };
        var root = await _transport.PostAsync("/api/cloudsearch/pc", body, ct).ConfigureAwait(false);
        EnsureSuccess(root, "搜索歌曲");

        var result = NetEaseJson.GetObject(root, "result");
        var songs = result is { } r ? NetEaseJson.GetArray(r, "songs") : null;
        if (songs is not { } array) return Array.Empty<NetEaseTrack>();

        var tracks = new List<NetEaseTrack>();
        foreach (var item in array.EnumerateArray())
        {
            var track = NormalizeTrack(item);
            if (track is not null) tracks.Add(track);
        }
        return tracks;
    }

    /// <summary>
    /// 取播放地址（/api/song/enhance/player/url/v1，encodeType=flac），按 exhigh → higher → standard 依次尝试：
    /// 某档没有可用地址时自动降级，返回第一个有地址的结果（实际 level 以接口返回为准）。
    /// 全部档次都没有地址时返回 Url 为空字符串、Message 说明原因的结果，不抛异常。
    /// </summary>
    public Task<NetEasePlayUrl> GetPlayUrlAsync(long songId, CancellationToken ct = default)
        => GetPlayUrlCoreAsync(songId, DefaultPlayLevels, ct);

    /// <summary>只请求指定音质，不自动降级；没有地址时同样返回空 Url 与 Message。</summary>
    public Task<NetEasePlayUrl> GetPlayUrlAsync(long songId, NetEaseQuality quality, CancellationToken ct = default)
        => GetPlayUrlCoreAsync(songId, new[] { quality.ToApiValue() }, ct);

    /// <summary>
    /// 按参考插件的 QUALITY_CHAIN 依次尝试：某档 url 为空才降级，一旦拿到地址立即返回；
    /// 即使是试听片段（Trial=true）也不再降级。全部档次都没有地址时返回最后一次结果（Url 为空、Message 可读）。
    /// 降级顺序见 <see cref="GetQualityChain"/>。
    /// </summary>
    public async Task<NetEasePlayUrl> GetPlayUrlWithFallbackAsync(
        long songId,
        NetEaseQuality preferredQuality,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (songId <= 0) throw new ArgumentOutOfRangeException(nameof(songId), songId, "歌曲 ID 必须为正整数。");

        NetEasePlayUrl? last = null;
        foreach (var quality in GetQualityChain(preferredQuality))
        {
            ct.ThrowIfCancellationRequested();
            var result = await GetPlayUrlAsync(songId, quality, ct).ConfigureAwait(false);
            if (result.Url.Length > 0) return result;
            last = result;
        }
        return last ?? new NetEasePlayUrl { Message = "该歌曲需要会员或购买后才能播放" };
    }

    /// <summary>
    /// 与插件 sidebarView.ts 的 QUALITY_CHAIN 完全一致的降级顺序（越靠前音质越高）：
    /// jymaster→hires→lossless→exhigh→higher→standard；sky→jymaster→…；
    /// jyeffect→hires→…；hires→lossless→…；lossless→exhigh→…；exhigh→higher→standard；higher→standard；standard。
    /// </summary>
    internal static NetEaseQuality[] GetQualityChain(NetEaseQuality preferredQuality) => preferredQuality switch
    {
        NetEaseQuality.JYMaster => new[]
        {
            NetEaseQuality.JYMaster, NetEaseQuality.HiRes, NetEaseQuality.Lossless,
            NetEaseQuality.ExHigh, NetEaseQuality.Higher, NetEaseQuality.Standard,
        },
        NetEaseQuality.Sky => new[]
        {
            NetEaseQuality.Sky, NetEaseQuality.JYMaster, NetEaseQuality.HiRes, NetEaseQuality.Lossless,
            NetEaseQuality.ExHigh, NetEaseQuality.Higher, NetEaseQuality.Standard,
        },
        NetEaseQuality.JyeEffect => new[]
        {
            NetEaseQuality.JyeEffect, NetEaseQuality.HiRes, NetEaseQuality.Lossless,
            NetEaseQuality.ExHigh, NetEaseQuality.Higher, NetEaseQuality.Standard,
        },
        NetEaseQuality.HiRes => new[]
        {
            NetEaseQuality.HiRes, NetEaseQuality.Lossless, NetEaseQuality.ExHigh,
            NetEaseQuality.Higher, NetEaseQuality.Standard,
        },
        NetEaseQuality.Lossless => new[]
        {
            NetEaseQuality.Lossless, NetEaseQuality.ExHigh, NetEaseQuality.Higher, NetEaseQuality.Standard,
        },
        NetEaseQuality.ExHigh => new[]
        {
            NetEaseQuality.ExHigh, NetEaseQuality.Higher, NetEaseQuality.Standard,
        },
        NetEaseQuality.Higher => new[] { NetEaseQuality.Higher, NetEaseQuality.Standard },
        NetEaseQuality.Standard => new[] { NetEaseQuality.Standard },
        _ => throw new ArgumentOutOfRangeException(nameof(preferredQuality), preferredQuality, "未知的音质等级。"),
    };

    private async Task<NetEasePlayUrl> GetPlayUrlCoreAsync(long songId, string[] levels, CancellationToken ct)
    {
        ThrowIfDisposed();
        if (songId <= 0) throw new ArgumentOutOfRangeException(nameof(songId), songId, "歌曲 ID 必须为正整数。");

        NetEasePlayUrl? last = null;
        foreach (var level in levels)
        {
            ct.ThrowIfCancellationRequested();
            var body = new Dictionary<string, object?>
            {
                ["ids"] = "[" + songId.ToString(CultureInfo.InvariantCulture) + "]",
                ["level"] = level,
                ["encodeType"] = "flac",
            };
            // 参考实现：请求沉浸环绕声时附带 immerseType=c51。
            if (level == "sky") body["immerseType"] = "c51";
            var root = await _transport.PostAsync("/api/song/enhance/player/url/v1", body, ct).ConfigureAwait(false);
            EnsureSuccess(root, "获取播放地址");

            var data = NetEaseJson.GetArray(root, "data");
            JsonElement? picked = null;
            if (data is { } array)
            {
                foreach (var entry in array.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    picked = entry;
                    break;
                }
            }
            if (picked is not { } item)
                throw new NetEaseApiException("获取播放地址失败：接口未返回歌曲数据。");

            var url = NetEaseJson.NormalizeHttpsUrl(NetEaseJson.GetString(item, "url"));
            var actualLevel = NetEaseJson.GetString(item, "level") ?? level;
            var trial = NetEaseJson.TryGet(item, "freeTrialInfo", out var trialInfo) && NetEaseJson.IsTruthy(trialInfo);
            var itemCode = NetEaseJson.GetInt(item, "code");

            string message;
            if (url.Length == 0)
            {
                var serverMessage = NetEaseApiErrors.CleanServerMessage(
                    NetEaseJson.GetString(item, "message", "msg") ?? NetEaseJson.GetString(root, "message", "msg"));
                message = itemCode == 404 ? "该歌曲暂无版权" : "该歌曲需要会员或购买后才能播放";
                if (serverMessage is not null && !IsGenericSuccessMessage(serverMessage)) message = serverMessage;
            }
            else if (trial)
            {
                message = "当前仅能试听片段";
            }
            else
            {
                message = "";
            }

            last = new NetEasePlayUrl { Url = url, Level = actualLevel, Trial = trial, Message = message };
            if (url.Length > 0) return last;
        }

        return last ?? new NetEasePlayUrl { Message = "该歌曲需要会员或购买后才能播放" };
    }

    /// <summary>
    /// 取原始 LRC 歌词（内部调用 <see cref="GetLyricWithTranslationAsync"/>）。
    /// 歌曲没有歌词（如纯音乐 nolyric）时返回 null；接口错误抛 NetEaseApiException。
    /// </summary>
    public async Task<string?> GetLyricAsync(long songId, CancellationToken ct = default)
    {
        var lyric = await GetLyricWithTranslationAsync(songId, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(lyric.Lrc) ? null : lyric.Lrc;
    }

    /// <summary>
    /// 取歌词与翻译（/api/song/lyric，lv=-1,kv=-1,tv=-1）：Lrc 取自 lrc.lyric，Translation 取自 tlyric.lyric。
    /// 没有歌词或没有翻译时对应字段为空字符串；接口错误抛 NetEaseApiException。
    /// </summary>
    public async Task<NetEaseLyric> GetLyricWithTranslationAsync(long songId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (songId <= 0) throw new ArgumentOutOfRangeException(nameof(songId), songId, "歌曲 ID 必须为正整数。");

        var body = new Dictionary<string, object?>
        {
            ["id"] = songId,
            ["lv"] = -1,
            ["kv"] = -1,
            ["tv"] = -1,
        };
        var root = await _transport.PostAsync("/api/song/lyric", body, ct).ConfigureAwait(false);
        EnsureSuccess(root, "获取歌词");

        var lrc = NetEaseJson.GetObject(root, "lrc");
        var translation = NetEaseJson.GetObject(root, "tlyric");
        return new NetEaseLyric
        {
            Lrc = (lrc is { } l ? NetEaseJson.GetString(l, "lyric") : null) ?? "",
            Translation = (translation is { } t ? NetEaseJson.GetString(t, "lyric") : null) ?? "",
        };
    }

    /// <summary>
    /// 申请二维码登录 key（/api/login/qrcode/unikey，type=1）。
    /// 返回的 Url 形如 https://music.163.com/login?codekey=KEY，请交给界面生成二维码。
    /// </summary>
    public async Task<NetEaseQrLogin> CreateQrLoginAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var body = new Dictionary<string, object?> { ["type"] = 1 };
        var root = await _transport.PostAsync("/api/login/qrcode/unikey", body, ct).ConfigureAwait(false);
        EnsureSuccess(root, "生成登录二维码");

        var key = NetEaseJson.GetString(root, "unikey");
        if (string.IsNullOrWhiteSpace(key))
            throw new NetEaseApiException("生成登录二维码失败：接口未返回 unikey。");

        return new NetEaseQrLogin
        {
            Key = key,
            Url = "https://music.163.com/login?codekey=" + Uri.EscapeDataString(key),
        };
    }

    /// <summary>
    /// 轮询二维码登录状态（/api/login/qrcode/client/login，key + type=1）。
    /// Code 800 已过期 / 801 等待扫码 / 802 已扫码待确认 / 803 登录成功，这些状态都正常返回而不抛异常。
    /// 803 时响应里的 Set-Cookie 已被吸收到 <see cref="Cookies"/>，此时 <see cref="IsLoggedIn"/> 变为 true。
    /// 其他业务码或网络错误抛 NetEaseApiException。建议每 2 秒轮询一次，并在收到 803/800 后停止。
    /// </summary>
    public async Task<NetEaseQrPollResult> PollQrLoginAsync(string key, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("二维码 key 不能为空。", nameof(key));

        var body = new Dictionary<string, object?> { ["key"] = key.Trim(), ["type"] = 1 };
        var root = await _transport.PostAsync("/api/login/qrcode/client/login", body, ct).ConfigureAwait(false);
        var code = NetEaseJson.GetInt(root, "code");
        var serverMessage = NetEaseJson.GetString(root, "message", "msg");
        if (code is null)
            throw new NetEaseApiException("查询二维码登录状态失败：响应缺少 code 字段。");

        if (code is 800 or 801 or 802 or 803)
        {
            var fallback = code.Value switch
            {
                800 => "二维码已过期，请重新生成",
                801 => "等待扫码",
                802 => "已扫码，请在手机上确认登录",
                _ => "登录成功",
            };
            return new NetEaseQrPollResult
            {
                Code = code.Value,
                Message = string.IsNullOrWhiteSpace(serverMessage) ? fallback : serverMessage.Trim(),
                Nickname = NetEaseJson.GetString(root, "nickname"),
            };
        }

        throw new NetEaseApiException(
            NetEaseApiErrors.BuildMessage("查询二维码登录状态", code, null, serverMessage), code);
    }

    /// <summary>
    /// 获取当前账号（/api/nuser/account/get）与会员等级。未登录（code=301 或 account/profile 为空）时返回 null，不抛异常；
    /// 已登录时再调用 /api/music-vip-membership/front/vip/info 填充 VipTier / VipLevel / VipExpireAt
    /// （redplus=SVIP，associator/familyVip=VIP，musicPackage=音乐包，均按 expireTime 判断是否过期）；
    /// 会员接口失败时退回 profile.vipType > 0 即 VIP，不影响账号展示。风控、网络等真正的故障仍抛 NetEaseApiException。
    /// </summary>
    public async Task<NetEaseAccount?> GetAccountAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var root = await _transport.PostAsync("/api/nuser/account/get", null, ct).ConfigureAwait(false);
        var code = NetEaseJson.GetInt(root, "code");
        // 未登录时接口常见返回 code=301，或 code=200 但 account/profile 为 null。
        if (code != 200) return null;

        var basic = ReadAccountBasics(root, out var hasProfile, out var vipType);
        if (basic is null) return null;
        // 响应没有 profile 时与参考实现一致：只展示基础信息，不请求会员接口。
        if (!hasProfile) return basic;

        try
        {
            var vip = await FetchVipInfoAsync(ct).ConfigureAwait(false);
            return WithVip(basic, vip.Tier, vip.Level, vip.ExpireAt);
        }
        catch (NetEaseApiException)
        {
            // 会员接口失败不影响账号展示：退回 profile.vipType > 0 即视为 VIP（具体等级与到期时间未知）。
            return vipType > 0 ? WithVip(basic, NetEaseVipTier.Vip, 0, 0) : basic;
        }
    }

    /// <summary>释放内部 HttpClient。可重复调用；不会清空 Cookie 容器，调用后网络方法抛 ObjectDisposedException。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _transport.Dispose();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static void EnsureSuccess(JsonElement root, string what)
    {
        var code = NetEaseJson.GetInt(root, "code");
        if (code == 200) return;
        var serverMessage = NetEaseJson.GetString(root, "message", "msg");
        throw new NetEaseApiException(NetEaseApiErrors.BuildMessage(what, code, null, serverMessage), code);
    }

    private static bool IsGenericSuccessMessage(string message) =>
        string.Equals(message, "ok", StringComparison.OrdinalIgnoreCase)
        || string.Equals(message, "success", StringComparison.OrdinalIgnoreCase);

    /// <summary>归一化搜索返回的歌曲：兼容 ar/artists、al/album、dt/duration 两套字段。</summary>
    private static NetEaseTrack? NormalizeTrack(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = NetEaseJson.GetLong(item, "id", "songId");
        if (id <= 0) return null;

        var artists = new List<string>();
        var artistArray = NetEaseJson.GetArray(item, "ar", "artists");
        if (artistArray is { } array)
        {
            foreach (var artist in array.EnumerateArray())
            {
                var name = artist.ValueKind switch
                {
                    JsonValueKind.Object => NetEaseJson.GetString(artist, "name"),
                    JsonValueKind.String => artist.GetString(),
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(name)) artists.Add(name.Trim());
            }
        }
        if (artists.Count == 0)
        {
            var fallback = NetEaseJson.GetString(item, "artistName");
            artists.Add(string.IsNullOrWhiteSpace(fallback) ? "未知歌手" : fallback.Trim());
        }

        var albumName = "";
        var coverUrl = "";
        var album = NetEaseJson.GetObject(item, "al", "album");
        if (album is { } al)
        {
            albumName = NetEaseJson.GetString(al, "name") ?? "";
            coverUrl = NetEaseJson.GetString(al, "picUrl", "blurPicUrl") ?? "";
        }
        if (albumName.Length == 0) albumName = NetEaseJson.GetString(item, "albumName", "album") ?? "";
        if (coverUrl.Length == 0) coverUrl = NetEaseJson.GetString(item, "picUrl", "albumPic") ?? "";

        return new NetEaseTrack
        {
            Id = id,
            Name = NetEaseJson.GetString(item, "name", "songName") ?? "未知歌曲",
            Artists = string.Join(" / ", artists),
            Album = albumName,
            CoverUrl = NetEaseJson.NormalizeHttpsUrl(coverUrl),
            DurationMs = NetEaseJson.GetLong(item, "dt", "duration", "songDuration"),
        };
    }
}
