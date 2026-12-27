using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MicLauncher.Models;

namespace MicLauncher.Services;

public sealed class DeviceCodeInfo
{
    [JsonPropertyName("user_code")] public string UserCode { get; set; } = "";
    [JsonPropertyName("device_code")] public string DeviceCode { get; set; } = "";
    [JsonPropertyName("verification_uri")] public string VerificationUri { get; set; } = "";
    [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    [JsonPropertyName("interval")] public int Interval { get; set; } = 5;
    [JsonPropertyName("message")] public string Message { get; set; } = "";
}

public sealed class MicrosoftAuthResult
{
    public string Name { get; set; } = "";
    public string Uuid { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public long ExpiresAt { get; set; }
    public string SkinUrl { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string Xuid { get; set; } = "";
}

/// <summary>Microsoft 账号身份（来自 Microsoft 账号 OAuth 的 id_token；只用于账号绑定，不是游戏档案）。</summary>
public sealed class MicrosoftAccountIdentity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
}

public sealed class AuthenticationExpiredException : Exception
{
    public AuthenticationExpiredException(string message) : base(message) { }
}

public sealed class MicrosoftAuthService
{
    private const string DeviceCodeUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
    private const string TokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string Scope = "XboxLive.signin offline_access";

    /// <summary>只绑定 Microsoft 账号身份（不涉及 Xbox / Minecraft 游戏档案）时使用的 OIDC scope。</summary>
    private const string AccountScope = "openid profile email";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed class OAuthError
    {
        [JsonPropertyName("error")] public string Error { get; set; } = "";
        [JsonPropertyName("error_description")] public string ErrorDescription { get; set; } = "";
    }

    private sealed class OAuthToken
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
        [JsonPropertyName("token_type")] public string TokenType { get; set; } = "";
        [JsonPropertyName("id_token")] public string IdToken { get; set; } = "";
    }

    private sealed class XblUserToken
    {
        [JsonPropertyName("Token")] public string Token { get; set; } = "";
        [JsonPropertyName("DisplayClaims")] public XblClaims? DisplayClaims { get; set; }
    }

    private sealed class XblClaims
    {
        [JsonPropertyName("xui")] public List<XblXui> Xui { get; set; } = new();
    }

    private sealed class XblXui
    {
        [JsonPropertyName("uhs")] public string Uhs { get; set; } = "";

        /// <summary>Xbox 用户 ID。游戏启动参数里的 <c>--xuid</c> 就取这个值。</summary>
        [JsonPropertyName("xid")] public string Xid { get; set; } = "";
    }

    private sealed class MinecraftToken
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    }

    private sealed class MinecraftProfile
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("skins")] public List<MinecraftSkin> Skins { get; set; } = new();
    }

    private sealed class MinecraftSkin
    {
        [JsonPropertyName("url")] public string Url { get; set; } = "";
        [JsonPropertyName("state")] public string State { get; set; } = "";
    }

    public string ResolveClientId(string configured)
    {
        var id = string.IsNullOrWhiteSpace(configured) ? ClientIdCatalog.DefaultClientId : configured.Trim();
        if (!Guid.TryParse(id, out _))
            throw new InvalidOperationException(
                "没有可用的 Microsoft Client ID。请检查程序目录下的 clientids.json，或到“设置 → Microsoft 登录”选择一个配置。");
        return id;
    }

    public async Task<DeviceCodeInfo> StartDeviceCodeAsync(string clientId, CancellationToken ct = default)
    {
        clientId = ResolveClientId(clientId);
        Log.Info($"Microsoft 设备码登录开始，ClientId={clientId}");
        try
        {
            var result = await HttpService.PostFormAsync<DeviceCodeInfo>(DeviceCodeUrl, new[]
            {
                new KeyValuePair<string, string>("client_id", clientId),
                new KeyValuePair<string, string>("tenant", "consumers"),
                new KeyValuePair<string, string>("scope", Scope)
            }, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(result.DeviceCode))
                throw new InvalidOperationException("Microsoft 未返回设备码，请检查客户端 ID 是否已启用公共客户端流。");
            return result;
        }
        catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            if (ex.Body.Contains("marked as 'mobile'", StringComparison.OrdinalIgnoreCase) ||
                ex.Body.Contains("70002", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "这个 Azure 应用还没有启用设备代码登录。\r\n\r\n" +
                    "请打开 Azure 门户 → 应用注册 → 你的应用 → 身份验证 → “允许公共客户端流”选择“是”，保存后再登录。" +
                    "\r\n\r\nAADSTS70002: client application must be marked as 'mobile'.");
            var explanation = ParseOAuthError(ex.Body);
            throw new InvalidOperationException(
                $"无法创建 Microsoft 登录请求：{explanation}\r\n请检查 Azure 应用的客户端 ID 与身份验证配置。");
        }
    }

    public async Task<MicrosoftAuthResult> WaitForLoginAsync(DeviceCodeInfo deviceCode, string clientId,
        IProgress<string>? status = null, CancellationToken ct = default)
    {
        clientId = ResolveClientId(clientId);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(deviceCode.ExpiresIn);
        var interval = Math.Max(3, deviceCode.Interval);
        OAuthToken? token = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(false);
            status?.Report("正在等待浏览器中的授权…");
            try
            {
                token = await HttpService.PostFormAsync<OAuthToken>(TokenUrl, new[]
                {
                    new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
                    new KeyValuePair<string, string>("client_id", clientId),
                    new KeyValuePair<string, string>("device_code", deviceCode.DeviceCode)
                }, ct).ConfigureAwait(false);
                break;
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                using var doc = JsonDocument.Parse(ex.Body);
                var error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
                switch (error)
                {
                    case "authorization_pending":
                        continue;
                    case "slow_down":
                        interval += 5;
                        continue;
                    case "expired_token":
                        throw new InvalidOperationException("登录代码已过期，请重新发起正版登录。");
                    case "authorization_declined":
                        throw new OperationCanceledException("你已在浏览器中取消登录。");
                    case "bad_verification_code":
                        throw new InvalidOperationException("登录代码无效，请重新发起正版登录。");
                    default:
                        throw new InvalidOperationException(
                            $"Microsoft 登录失败：{ParseOAuthError(ex.Body)}");
                }
            }
        }

        if (token is null || string.IsNullOrWhiteSpace(token.AccessToken))
            throw new InvalidOperationException("登录等待超时，请重新发起正版登录。");
        if (string.IsNullOrWhiteSpace(token.RefreshToken))
            throw new InvalidOperationException("Microsoft 未返回 refresh_token，请确认 scope 包含 offline_access。");

        status?.Report("正在验证 Xbox 账户…");
        return await ExchangeWithRetryAsync(token, clientId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 发起「Microsoft 账号」设备码授权（只为绑定 Microsoft 账号身份；scope = openid profile email，不涉及游戏）。
    /// </summary>
    public async Task<DeviceCodeInfo> StartAccountDeviceCodeAsync(string clientId, CancellationToken ct = default)
    {
        clientId = ResolveClientId(clientId);
        Log.Info($"Microsoft 账号绑定授权开始，ClientId={clientId}");
        try
        {
            var result = await HttpService.PostFormAsync<DeviceCodeInfo>(DeviceCodeUrl, new[]
            {
                new KeyValuePair<string, string>("client_id", clientId),
                new KeyValuePair<string, string>("tenant", "consumers"),
                new KeyValuePair<string, string>("scope", AccountScope)
            }, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(result.DeviceCode))
                throw new InvalidOperationException("Microsoft 未返回设备码，请检查客户端 ID 是否已启用公共客户端流。");
            return result;
        }
        catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            var explanation = ParseOAuthError(ex.Body);
            throw new InvalidOperationException($"无法创建 Microsoft 账号绑定请求：{explanation}");
        }
    }

    /// <summary>
    /// 等待 Microsoft 账号设备码授权完成，返回 Microsoft 账号身份（id_token 的 oid/sub、name、preferred_username/email）。
    /// 只读取账号身份，不换取 Xbox / Minecraft 令牌（不关联游戏）。
    /// </summary>
    public async Task<MicrosoftAccountIdentity> WaitForAccountLoginAsync(DeviceCodeInfo deviceCode, string clientId,
        IProgress<string>? status = null, CancellationToken ct = default)
    {
        clientId = ResolveClientId(clientId);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(deviceCode.ExpiresIn);
        var interval = Math.Max(3, deviceCode.Interval);
        OAuthToken? token = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(false);
            status?.Report("正在等待浏览器中的 Microsoft 账号授权…");
            try
            {
                token = await HttpService.PostFormAsync<OAuthToken>(TokenUrl, new[]
                {
                    new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
                    new KeyValuePair<string, string>("client_id", clientId),
                    new KeyValuePair<string, string>("device_code", deviceCode.DeviceCode)
                }, ct).ConfigureAwait(false);
                break;
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                using var doc = JsonDocument.Parse(ex.Body);
                var error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
                switch (error)
                {
                    case "authorization_pending":
                        continue;
                    case "slow_down":
                        interval += 5;
                        continue;
                    case "expired_token":
                        throw new InvalidOperationException("绑定代码已过期，请重新点「绑定 Microsoft 账号」。");
                    case "authorization_declined":
                        throw new OperationCanceledException("你已在浏览器中取消授权。");
                    case "bad_verification_code":
                        throw new InvalidOperationException("绑定代码无效，请重新点「绑定 Microsoft 账号」。");
                    default:
                        throw new InvalidOperationException($"Microsoft 账号授权失败：{ParseOAuthError(ex.Body)}");
                }
            }
        }

        if (token is null || string.IsNullOrWhiteSpace(token.IdToken))
            throw new InvalidOperationException("没有拿到 Microsoft 账号信息（id_token 为空），请重试。");
        return ParseAccountIdentity(token.IdToken);
    }

    /// <summary>解析 id_token（JWT 的 payload 段）里的 Microsoft 账号身份：oid/sub、name、preferred_username/email。</summary>
    private static MicrosoftAccountIdentity ParseAccountIdentity(string idToken)
    {
        var parts = idToken.Split('.');
        if (parts.Length < 2) throw new InvalidOperationException("Microsoft 返回的账号信息无效。");
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string Get(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var id = Get("oid");
        if (id.Length == 0) id = Get("sub");
        var email = Get("preferred_username");
        if (email.Length == 0) email = Get("email");
        var name = Get("name");
        if (name.Length == 0) name = email;
        if (id.Length == 0) throw new InvalidOperationException("Microsoft 返回的账号信息缺少唯一标识。");
        return new MicrosoftAccountIdentity { Id = id, Name = name, Email = email };
    }
    public async Task<MicrosoftAuthResult> RefreshAsync(string refreshToken, string clientId,
        CancellationToken ct = default, Action<string>? onRefreshTokenRotated = null)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            throw new AuthenticationExpiredException("登录凭据已失效，请重新登录 Microsoft 账户。");
        clientId = ResolveClientId(clientId);
        OAuthToken token;
        try
        {
            token = await HttpService.PostFormAsync<OAuthToken>(TokenUrl, new[]
            {
                new KeyValuePair<string, string>("grant_type", "refresh_token"),
                new KeyValuePair<string, string>("client_id", clientId),
                new KeyValuePair<string, string>("refresh_token", refreshToken),
                new KeyValuePair<string, string>("scope", Scope)
            }, ct).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            Log.Warn("刷新 Microsoft 令牌失败", ex);
            throw new AuthenticationExpiredException("Microsoft 登录已过期，请重新登录。");
        }

        if (string.IsNullOrWhiteSpace(token.AccessToken))
            throw new AuthenticationExpiredException("Microsoft 登录已过期，请重新登录。");
        if (string.IsNullOrWhiteSpace(token.RefreshToken))
            token.RefreshToken = refreshToken;
        // OAuth 成功后立即把可能已轮换的新 refresh token 交给持久化回调：即使后面的 Xbox/XSTS 步骤失败，
        // 新 refresh token 也不会丢，下次重试仍可用。
        try { onRefreshTokenRotated?.Invoke(token.RefreshToken); }
        catch (Exception ex) { Log.Warn("持久化新 refresh token 失败", ex); }
        return await ExchangeWithRetryAsync(token, clientId, ct).ConfigureAwait(false);
    }

    /// <summary>Xbox Live → XSTS → Minecraft 登录是易受网络抖动/限流影响的阶段：失败自动重试 2 次（共 3 次）。</summary>
    private async Task<MicrosoftAuthResult> ExchangeWithRetryAsync(OAuthToken oauth, string clientId, CancellationToken ct)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                return await ExchangeAsync(oauth, clientId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < 3 && ShouldRetryExchange(ex))
            {
                last = ex;
                Log.Warn($"Microsoft→Xbox 凭据交换失败（第 {attempt} 次），即将自动重试", ex);
                await Task.Delay(TimeSpan.FromMilliseconds(1200 * attempt), ct).ConfigureAwait(false);
            }
        }
        throw last ?? new InvalidOperationException("Xbox 凭据交换失败。");
    }

    private static bool ShouldRetryExchange(Exception ex)
    {
        if (ex is AuthenticationExpiredException) return false;
        if (ex is InvalidOperationException)
        {
            var m = ex.Message;
            // 明确的账户状态问题，重试无意义。
            if (m.Contains("尚未拥有 Minecraft", StringComparison.Ordinal) ||
                m.Contains("还没有 Minecraft 玩家档案", StringComparison.Ordinal) ||
                m.Contains("登录尝试过于频繁", StringComparison.Ordinal) ||
                m.Contains("当前网络的登录请求被拒绝", StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private async Task<MicrosoftAuthResult> ExchangeAsync(OAuthToken oauth, string clientId, CancellationToken ct)
    {
        var xblJson = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = "d=" + oauth.AccessToken
            },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT"
        });
        var xbl = JsonSerializer.Deserialize<XblUserToken>(
            await HttpService.PostJsonRawAsync("https://user.auth.xboxlive.com/user/authenticate", xblJson, ct)
                .ConfigureAwait(false), JsonOptions);
        if (xbl is null || string.IsNullOrWhiteSpace(xbl.Token))
            throw new InvalidOperationException("Xbox Live 用户认证失败。");

        var xstsJson = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { xbl.Token }
            },
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT"
        });

        string xstsBody;
        try
        {
            xstsBody = await HttpService.PostJsonRawAsync("https://xsts.auth.xboxlive.com/xsts/authorize", xstsJson, ct)
                .ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException(TranslateXstsError(ex.Body));
        }

        var xsts = JsonSerializer.Deserialize<XblUserToken>(xstsBody, JsonOptions);
        var xstsClaim = xsts?.DisplayClaims?.Xui.FirstOrDefault();
        var uhs = xstsClaim?.Uhs;
        if (xsts is null || string.IsNullOrWhiteSpace(xsts.Token) || string.IsNullOrWhiteSpace(uhs))
            throw new InvalidOperationException("Xbox 安全令牌验证失败。");

        // XUID（xid）**不会**出现在上面这个 RelyingParty 的响应里：
        //   - rp://api.minecraftservices.com/  → DisplayClaims 只有 uhs，Token 还是 5 段 JWE
        //   - 必须用 http://xboxlive.com（结尾**不能**带斜杠）单独请求一次，
        //     它的 DisplayClaims.xui[0] 才带 xid（实测：xid=2535471181275239）。
        var xuid = xstsClaim?.Xid ?? "";
        if (string.IsNullOrWhiteSpace(xuid))
            xuid = await FetchXuidAsync(xbl.Token, ct).ConfigureAwait(false);

        var loginJson = JsonSerializer.Serialize(new
        {
            identityToken = $"XBL3.0 x={uhs};{xsts.Token}"
        });
        MinecraftToken mcToken;
        try
        {
            mcToken = JsonSerializer.Deserialize<MinecraftToken>(
                await HttpService.PostJsonRawAsync("https://api.minecraftservices.com/authentication/login_with_xbox",
                    loginJson, ct).ConfigureAwait(false), JsonOptions) ?? new MinecraftToken();
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException("登录尝试过于频繁，请等待几分钟后重试。");
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException("当前网络的登录请求被拒绝。若正在使用 VPN 或加速器，请更换节点后重试。");
        }

        if (string.IsNullOrWhiteSpace(mcToken.AccessToken))
            throw new InvalidOperationException("Minecraft 服务未返回访问令牌。");

        // The Entitlements endpoint is the authoritative ownership check.
        try
        {
            var entitlements = await HttpService.GetRawAsync("https://api.minecraftservices.com/entitlements/mcstore",
                mcToken.AccessToken, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(entitlements);
            var count = doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                ? items.GetArrayLength()
                : 0;
            if (count == 0)
                throw new InvalidOperationException(
                    "该 Microsoft 账户尚未拥有 Minecraft Java Edition。\r\n请先在 Microsoft Store / Xbox 应用中购买或领取游戏。");
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException("Minecraft 登录凭据被拒绝，请重新登录。");
        }

        MinecraftProfile profile;
        try
        {
            var profileBody = await HttpService.GetRawAsync("https://api.minecraftservices.com/minecraft/profile",
                mcToken.AccessToken, ct).ConfigureAwait(false);
            profile = JsonSerializer.Deserialize<MinecraftProfile>(profileBody, JsonOptions)
                      ?? throw new InvalidOperationException();
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                "该账户还没有 Minecraft 玩家档案。请先创建 Java Edition 用户名后再登录。");
        }

        return new MicrosoftAuthResult
        {
            Name = profile.Name,
            Uuid = profile.Id,
            AccessToken = mcToken.AccessToken,
            RefreshToken = oauth.RefreshToken,
            ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + mcToken.ExpiresIn - 900,
            SkinUrl = profile.Skins.FirstOrDefault(x => x.State.Equals("ACTIVE", StringComparison.OrdinalIgnoreCase))?.Url
                      ?? profile.Skins.FirstOrDefault()?.Url ?? "",
            ClientId = clientId,
            Xuid = xuid
        };
    }

    public async Task<Account> EnsureFreshAsync(Account account, CancellationToken ct = default,
        Action? onRefreshTokenRotated = null)
    {
        if (!account.IsMicrosoft) return account;
        if (string.IsNullOrWhiteSpace(account.ClientId))
            throw new AuthenticationExpiredException(
                "此账户缺少 Client ID 记录，请在设置中选择登录配置后重新登录 Microsoft 账户。");

        // 不能只看 ProtectedAccessToken 字符串非空：换机器/换 Windows 用户后 DPAPI 解不开，
        // 它是空串，游戏会拿到空的 --accessToken（被成对丢弃）当未登录处理。
        var accessToken = SecretProtector.Unprotect(account.ProtectedAccessToken);
        var expired = account.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300
                      || string.IsNullOrWhiteSpace(accessToken);
        // 1.20.5+ 的 --xuid 依赖它。老账户升级后是空的，这里静默补一次，
        // 省得用户为了拿 XUID 去重新登录（还会撞上微软的登录限流）。
        var needsXuid = string.IsNullOrWhiteSpace(account.Xuid);

        if (!expired && !needsXuid) return account;

        var refresh = SecretProtector.Unprotect(account.ProtectedRefreshToken);
        if (string.IsNullOrWhiteSpace(refresh))
        {
            if (expired) throw new AuthenticationExpiredException("Microsoft 登录凭据缺失，请重新登录。");
            return account;
        }

        MicrosoftAuthResult result;
        try
        {
            // 只为补 XUID 的刷新给个短超时，别让一次网络抖动把启动卡住几分钟。
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (!expired) timeout.CancelAfter(TimeSpan.FromSeconds(20));
            result = await RefreshAsync(refresh, account.ClientId, timeout.Token,
                rotated => PersistRotatedRefreshToken(account, refresh, rotated, onRefreshTokenRotated)).ConfigureAwait(false);
        }
        catch (Exception ex) when (!expired && !ct.IsCancellationRequested)
        {
            // 令牌还没过期，只是补 XUID 失败（超时 / 微软侧限流）：不要阻断启动。
            // 注意必须用 ct.IsCancellationRequested 判断，HttpClient 超时也会抛 OCE。
            Log.Warn("补全 XUID 失败，沿用现有登录令牌", ex);
            return account;
        }

        ApplyMicrosoftAuthResult(account, result);
        return account;
    }

    /// <summary>
    /// 强制用「该账户当时登录的应用 ID + 已保存的 refresh token」更新凭据，不重新弹 Microsoft 登录。
    /// 登录失效弹窗的「更新凭据」走这里；失败（如 refresh token 已被撤销）再让用户重新登录。
    /// </summary>
    public async Task<Account> ForceRefreshAsync(Account account, CancellationToken ct = default,
        Action? onRefreshTokenRotated = null)
    {
        if (!account.IsMicrosoft) return account;
        if (string.IsNullOrWhiteSpace(account.ClientId))
            throw new AuthenticationExpiredException("此账户缺少 ClientId 记录，无法用原应用 ID 更新凭据，请重新登录 Microsoft 账户。");
        var refresh = SecretProtector.Unprotect(account.ProtectedRefreshToken);
        if (string.IsNullOrWhiteSpace(refresh))
            throw new AuthenticationExpiredException("Microsoft 登录凭据缺失，请重新登录。");

        var result = await RefreshAsync(refresh, account.ClientId, ct,
            rotated => PersistRotatedRefreshToken(account, refresh, rotated, onRefreshTokenRotated)).ConfigureAwait(false);
        ApplyMicrosoftAuthResult(account, result);
        return account;
    }

    /// <summary>OAuth 刷新成功后立即保存可能已轮换的新 refresh token（即使后续 Xbox 步骤失败也保留）。</summary>
    private static void PersistRotatedRefreshToken(Account account, string originalRefresh, string rotated,
        Action? onRefreshTokenRotated)
    {
        if (string.IsNullOrWhiteSpace(rotated) || string.Equals(rotated, originalRefresh, StringComparison.Ordinal)) return;
        account.ProtectedRefreshToken = SecretProtector.Protect(rotated);
        try { onRefreshTokenRotated?.Invoke(); }
        catch (Exception ex) { Log.Warn("持久化新 refresh token 回调失败", ex); }
    }

    private static void ApplyMicrosoftAuthResult(Account account, MicrosoftAuthResult result)
    {
        account.Name = result.Name;
        account.Uuid = result.Uuid;
        account.SkinUrl = result.SkinUrl;
        account.ExpiresAt = result.ExpiresAt;
        account.ProtectedAccessToken = SecretProtector.Protect(result.AccessToken);
        account.ProtectedRefreshToken = SecretProtector.Protect(result.RefreshToken);
        account.ClientId = result.ClientId;
        if (!string.IsNullOrWhiteSpace(result.Xuid)) account.Xuid = result.Xuid;
        account.LastError = null;
    }

    /// <summary>
    /// 用 Xbox 的 RelyingParty 单独取 XUID（游戏启动参数 <c>--xuid</c> 需要它）。
    ///
    /// 实测要点：
    /// <list type="bullet">
    /// <item><c>rp://api.minecraftservices.com/</c> 的响应里 DisplayClaims 只有 <c>uhs</c>，
    /// 且 Token 是 5 段加密 JWE，解不出 claims。</item>
    /// <item>换成 <c>http://xboxlive.com</c>（末尾**不能**带斜杠）后，
    /// DisplayClaims.xui[0] 会带 <c>xid</c>。</item>
    /// </list>
    /// </summary>
    private async Task<string> FetchXuidAsync(string xblToken, CancellationToken ct)
    {
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                Properties = new
                {
                    SandboxId = "RETAIL",
                    UserTokens = new[] { xblToken }
                },
                RelyingParty = "http://xboxlive.com",
                TokenType = "JWT"
            });

            var body = await HttpService
                .PostJsonRawAsync("https://xsts.auth.xboxlive.com/xsts/authorize", json, ct)
                .ConfigureAwait(false);
            var response = JsonSerializer.Deserialize<XblUserToken>(body, JsonOptions);
            return response?.DisplayClaims?.Xui.FirstOrDefault()?.Xid ?? "";
        }
        catch (Exception ex)
        {
            Log.Warn("获取 XUID 失败", ex);
            return "";
        }
    }

    private static string ParseOAuthError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var code = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
            var desc = doc.RootElement.TryGetProperty("error_description", out var d) ? d.GetString() : null;
            if (!string.IsNullOrWhiteSpace(desc)) return $"{code}: {desc}";
            return code ?? body;
        }
        catch
        {
            return body;
        }
    }

    private static string TranslateXstsError(string body)
    {
        if (body.Contains("2148916233"))
            return "该 Microsoft 账户尚未创建 Xbox 档案。请先登录 xbox.com 完成注册，再回来重试。";
        if (body.Contains("2148916235"))
            return "当前网络所在的国家或地区不支持 Xbox Live 登录。请更换网络后重试。";
        if (body.Contains("2148916238"))
            return "该账户的年龄信息不满足 Xbox Live 要求。请由成年家庭成员完成授权后再登录。";
        if (body.Contains("2148916227"))
            return "该 Microsoft 账户已被 Xbox Live 封禁，无法登录。";
        return "Xbox Live 身份验证失败，请稍后重试。";
    }
}
