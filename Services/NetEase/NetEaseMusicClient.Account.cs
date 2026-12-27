using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>会员信息（VIP 权益包）解析与账号登录（手机号密码 / 手机验证码 / 邮箱）。</summary>
public sealed partial class NetEaseMusicClient
{
    private readonly record struct VipInfo(NetEaseVipTier Tier, int Level, long ExpireAt);

    /* ------------------------------------------------------------ 会员信息 */

    /// <summary>
    /// 获取会员权益包（/api/music-vip-membership/front/vip/info）。接口异常或返回缺少 data 时抛可读异常，
    /// 由 <see cref="GetAccountAsync"/> 捕获后退回 profile.vipType 粗略判断。
    /// </summary>
    private async Task<VipInfo> FetchVipInfoAsync(CancellationToken ct)
    {
        var body = new Dictionary<string, object?>();
        var root = await _transport.PostAsync("/api/music-vip-membership/front/vip/info", body, ct).ConfigureAwait(false);
        var code = NetEaseJson.GetInt(root, "code");
        var payload = NetEaseJson.GetObject(root, "data");
        if (code != 200 || payload is not { } data)
        {
            var serverMessage = NetEaseJson.GetString(root, "message", "msg");
            throw new NetEaseApiException(NetEaseApiErrors.BuildMessage("获取会员信息", code, null, serverMessage), code);
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (tier, level, expireAt) = ParseVipInfo(data, now);
        return new VipInfo(tier, level, expireAt);
    }

    /// <summary>
    /// 按插件 vipInfo 的规则解析会员 data：active(entry) = expireTime &gt; now ? expireTime : 0；
    /// redplus 生效 = SVIP，associator / familyVip 生效 = VIP，musicPackage 生效 = 音乐包（等级为 0）；
    /// 等级取 associator.vipLevel ?? redVipLevel；全部过期或缺失 = None。nowMs 为 Unix 毫秒时间戳。
    /// </summary>
    internal static (NetEaseVipTier Tier, int Level, long ExpireAt) ParseVipInfo(JsonElement payload, long nowMs)
    {
        if (payload.ValueKind != JsonValueKind.Object) return (NetEaseVipTier.None, 0, 0);

        var associator = NetEaseJson.GetObject(payload, "associator");
        var level = (associator is { } assoc ? NetEaseJson.GetInt(assoc, "vipLevel") : null)
            ?? NetEaseJson.GetInt(payload, "redVipLevel")
            ?? 0;

        var plus = ActiveUntil(NetEaseJson.GetObject(payload, "redplus"), nowMs);
        if (plus > 0) return (NetEaseVipTier.Svip, level, plus);

        var red = ActiveUntil(associator, nowMs);
        if (red == 0) red = ActiveUntil(NetEaseJson.GetObject(payload, "familyVip"), nowMs);
        if (red > 0) return (NetEaseVipTier.Vip, level, red);

        var music = ActiveUntil(NetEaseJson.GetObject(payload, "musicPackage"), nowMs);
        if (music > 0) return (NetEaseVipTier.Music, 0, music);
        return (NetEaseVipTier.None, 0, 0);
    }

    private static long ActiveUntil(JsonElement? package, long nowMs)
    {
        if (package is not { } entry) return 0;
        var expireTime = NetEaseJson.GetLong(entry, "expireTime");
        return expireTime > nowMs ? expireTime : 0;
    }

    /// <summary>
    /// 从 account/profile 读取基础账号信息（login 响应与 account 接口通用）。
    /// hasProfile 表示响应带 profile（决定是否继续请求会员接口）；vipType 用于会员接口失败或登录响应中的粗略等级。
    /// </summary>
    private static NetEaseAccount? ReadAccountBasics(JsonElement root, out bool hasProfile, out int vipType)
    {
        hasProfile = false;
        vipType = 0;
        var account = NetEaseJson.GetObject(root, "account");
        var profile = NetEaseJson.GetObject(root, "profile");
        if (account is null && profile is null) return null;

        var userId = 0L;
        if (profile is { } p) userId = NetEaseJson.GetLong(p, "userId");
        if (userId <= 0 && account is { } a) userId = NetEaseJson.GetLong(a, "id", "userId");
        if (userId <= 0) return null;
        hasProfile = profile is not null;

        var nickname = (profile is { } p2 ? NetEaseJson.GetString(p2, "nickname") : null)
            ?? (account is { } a2 ? NetEaseJson.GetString(a2, "nickname") : null)
            ?? $"用户 {userId}";
        var avatar = (profile is { } p3 ? NetEaseJson.GetString(p3, "avatarUrl") : null)
            ?? (account is { } a3 ? NetEaseJson.GetString(a3, "avatarUrl") : null)
            ?? "";
        vipType = (profile is { } p4 ? NetEaseJson.GetInt(p4, "vipType") : null)
            ?? (account is { } a4 ? NetEaseJson.GetInt(a4, "vipType") : null)
            ?? 0;

        return new NetEaseAccount
        {
            UserId = userId,
            Nickname = nickname,
            AvatarUrl = NetEaseJson.NormalizeHttpsUrl(avatar),
            VipTier = NetEaseVipTier.None,
            VipLevel = 0,
            VipExpireAt = 0,
        };
    }

    private static NetEaseAccount WithVip(NetEaseAccount account, NetEaseVipTier tier, int level, long expireAt) => new()
    {
        UserId = account.UserId,
        Nickname = account.Nickname,
        AvatarUrl = account.AvatarUrl,
        VipTier = tier,
        VipLevel = level,
        VipExpireAt = expireAt,
    };

    /* ------------------------------------------------------------ 登录方式 */

    /// <summary>
    /// 手机号 + 密码登录（/api/w/login/cellphone）。body：type="1"、https="true"、phone、countrycode="86"、
    /// remember="true"、password=md5(密码 的 UTF-8 小写十六进制)。成功后服务端 Set-Cookie 已被吸收到 <see cref="Cookies"/>。
    /// 返回登录响应里的基础账号信息（VipTier 仅按 vipType&gt;0 粗略给出 VIP，完整会员等级请随后调用 GetAccountAsync）。
    /// 参数不合法抛 ArgumentException；登录失败抛带中文原因（账号不存在 / 密码错误 / 验证码错误等）的 NetEaseApiException。
    /// </summary>
    public async Task<NetEaseAccount> LoginByPhonePasswordAsync(
        string phone,
        string password,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var normalizedPhone = ValidatePhone(phone);
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("密码不能为空。", nameof(password));

        var body = new Dictionary<string, object?>
        {
            ["type"] = "1",
            ["https"] = "true",
            ["phone"] = normalizedPhone,
            ["countrycode"] = "86",
            ["remember"] = "true",
            ["password"] = NetEaseEapiCrypto.Md5HexLower(password),
        };
        return await CompletePhoneLoginAsync(body, "手机号密码登录", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 手机号 + 短信验证码登录（/api/w/login/cellphone，captcha 代替 password，其余参数同密码登录）。
    /// 成功后 Set-Cookie 被吸收；验证码错误（如 code=8821）等失败转为可读的 NetEaseApiException。
    /// </summary>
    public async Task<NetEaseAccount> LoginByPhoneCaptchaAsync(
        string phone,
        string captcha,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var normalizedPhone = ValidatePhone(phone);
        if (string.IsNullOrWhiteSpace(captcha)) throw new ArgumentException("验证码不能为空。", nameof(captcha));

        var body = new Dictionary<string, object?>
        {
            ["type"] = "1",
            ["https"] = "true",
            ["phone"] = normalizedPhone,
            ["countrycode"] = "86",
            ["remember"] = "true",
            ["captcha"] = captcha.Trim(),
        };
        return await CompletePhoneLoginAsync(body, "手机号验证码登录", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 发送登录短信验证码（/api/sms/captcha/sent，ctcode="86"、secrete="music_middleuser_pclogin"、cellphone=phone）。
    /// 手机号需为 6–15 位数字，否则在发请求前抛 ArgumentException；接口错误抛 NetEaseApiException。
    /// </summary>
    public async Task SendSmsCaptchaAsync(string phone, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var normalizedPhone = ValidatePhone(phone);
        var body = new Dictionary<string, object?>
        {
            ["ctcode"] = "86",
            ["secrete"] = "music_middleuser_pclogin",
            ["cellphone"] = normalizedPhone,
        };
        var root = await _transport.PostAsync("/api/sms/captcha/sent", body, ct).ConfigureAwait(false);
        EnsureSuccess(root, "发送短信验证码");
    }

    /// <summary>
    /// 邮箱 + 密码登录（/api/w/login）。body：type="0"、https="true"、username、password=md5(密码)、rememberLogin="true"。
    /// 成功后 Set-Cookie 被吸收；EAPI 接口不含 countrycode（邮箱登录固定走该接口）。
    /// 邮箱格式明显错误（缺少 @ 或以 @ 结尾）在发请求前抛 ArgumentException；登录失败抛中文 NetEaseApiException。
    /// </summary>
    public async Task<NetEaseAccount> LoginByEmailAsync(string email, string password, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(email)) throw new ArgumentException("邮箱不能为空。", nameof(email));
        var normalizedEmail = email.Trim();
        var at = normalizedEmail.IndexOf('@');
        if (at <= 0 || at == normalizedEmail.Length - 1 || normalizedEmail.IndexOf('@', at + 1) >= 0)
            throw new ArgumentException("邮箱格式不正确。", nameof(email));
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("密码不能为空。", nameof(password));

        var body = new Dictionary<string, object?>
        {
            ["type"] = "0",
            ["https"] = "true",
            ["username"] = normalizedEmail,
            ["password"] = NetEaseEapiCrypto.Md5HexLower(password),
            ["rememberLogin"] = "true",
        };
        var root = await _transport.PostAsync("/api/w/login", body, ct).ConfigureAwait(false);
        EnsureLoginSuccess(root, "邮箱登录");
        var account = ReadAccountBasics(root, out _, out var vipType);
        if (account is null) throw new NetEaseApiException("邮箱登录失败：登录响应中缺少账号信息。");
        return vipType > 0 ? WithVip(account, NetEaseVipTier.Vip, 0, 0) : account;
    }

    private async Task<NetEaseAccount> CompletePhoneLoginAsync(
        Dictionary<string, object?> body,
        string what,
        CancellationToken ct)
    {
        var root = await _transport.PostAsync("/api/w/login/cellphone", body, ct).ConfigureAwait(false);
        EnsureLoginSuccess(root, what);
        var account = ReadAccountBasics(root, out _, out var vipType);
        if (account is null) throw new NetEaseApiException($"{what}失败：登录响应中缺少账号信息。");
        return vipType > 0 ? WithVip(account, NetEaseVipTier.Vip, 0, 0) : account;
    }

    private static string ValidatePhone(string phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) throw new ArgumentException("手机号不能为空。", nameof(phone));
        var normalized = phone.Trim();
        if (normalized.Length is < 6 or > 15 || !normalized.All(char.IsAsciiDigit))
            throw new ArgumentException("手机号格式不正确，应为 6–15 位数字。", nameof(phone));
        return normalized;
    }

    /// <summary>
    /// 登录接口的错误码与参考插件 translateLoginError 一致：400 参数/手机号/邮箱格式、501 账号不存在、502 密码错误、
    /// 503 登录过于频繁、509 操作过于频繁、8821 验证码错误或已过期；其他错误回退通用中文描述。
    /// </summary>
    private static void EnsureLoginSuccess(JsonElement root, string what)
    {
        var code = NetEaseJson.GetInt(root, "code");
        if (code == 200) return;
        var serverMessage = NetEaseApiErrors.CleanServerMessage(NetEaseJson.GetString(root, "message", "msg"));

        var hint = code switch
        {
            400 => "请求参数有误，请检查手机号 / 邮箱格式",
            501 => "账号不存在",
            502 => "密码错误",
            503 => "该账号登录过于频繁，请稍后再试",
            509 => "操作过于频繁，请 15 分钟后再试",
            8821 => "验证码错误或已过期",
            _ => null,
        };
        if (hint is not null)
        {
            var suffix = serverMessage is null || hint.Contains(serverMessage, StringComparison.Ordinal)
                ? ""
                : $"（{serverMessage}）";
            throw new NetEaseApiException($"{what}失败（code={code}）：{hint}{suffix}", code);
        }
        throw new NetEaseApiException(NetEaseApiErrors.BuildMessage(what, code, null, serverMessage), code);
    }
}
