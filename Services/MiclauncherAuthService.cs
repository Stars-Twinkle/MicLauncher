using System.Net.Http;
using System.Text;
using MicLauncher.Models;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>
/// MicLauncher 账号（auth.miclauncher.cn）登录与账号资料。
/// 启动器直接与账号站通信（HTTPS JSON API），全程不打开浏览器：
///   POST /api/login.php    {email,password} → {ok,user} + Set-Cookie: MICCOOKIE=…（账号级长期凭据）
///   GET  /api/me.php       Cookie: MICCOOKIE=… → {ok,user}
///   POST /api/profile.php  Cookie: MICCOOKIE=… {display_name, avatar_base64} → 改昵称 / 换头像
///   POST /api/logout.php   Cookie: MICCOOKIE=… → {ok}（服务端轮换 miccookie，所有端失效）
/// MICCOOKIE 值（users.miccookie）经 Windows DPAPI 加密后保存在本机 config.json（不落明文）。
/// </summary>
public sealed class MiclauncherAuthService
{
    public const string AuthBaseUrl = "https://auth.miclauncher.cn";
    private const string CookieName = "MICCOOKIE";

    /// <summary>auth API 访问密钥（X-ML-Key）：只有 MicLauncher 启动器与 www 后端持有；Base64 存放避免明文散落。</summary>
    internal static readonly string ApiKey = Encoding.UTF8.GetString(Convert.FromBase64String("YmYzZGQ3NzdkMDI4MTJiZmIzZDJjMWYxYmUwZDhhNWIwYzgzMWZkMDM5ZTIzZDBlZmZmNDllM2UyM2Y4Zjc4ZQ=="));

    private readonly AppState _state;

    public MiclauncherAuthService(AppState state)
    {
        _state = state;
    }

    /// <summary>已登录的邮箱（本地保存）。</summary>
    public string Email => _state.Settings.MiclauncherEmail;

    /// <summary>账号昵称（缓存自 API；可能为空 = 未设置）。</summary>
    public string DisplayName => _state.Settings.MiclauncherDisplayName;

    /// <summary>头像地址（https://auth.miclauncher.cn/uploads/avatars/…，缓存自 API；可能为空）。</summary>
    public string AvatarUrl => _state.Settings.MiclauncherAvatarUrl;

    /// <summary>已绑定的 Microsoft 账号：唯一 ID（oid）、显示名、邮箱（缓存自 auth API；未绑定为空）。</summary>
    public string MsOid => _state.Settings.MiclauncherMsOid;
    public string MsName => _state.Settings.MiclauncherMsName;
    public string MsEmail => _state.Settings.MiclauncherMsEmail;
    public bool IsMsBound => !string.IsNullOrEmpty(MsOid);

    public bool HasSession => !string.IsNullOrEmpty(_state.Settings.MiclauncherSession);

    public bool IsSignedIn => HasSession && !string.IsNullOrEmpty(Email);

    /// <summary>当前登录账号的 MICCOOKIE 明文值（仅内存中用于服主激活码绑定 / 请求头；绝不写入日志）。</summary>
    public string ActiveMicookie => HasSession ? SecretProtector.Unprotect(_state.Settings.MiclauncherSession) : "";

    public sealed record LoginResult(bool Ok, string Email, string? Error);

    /// <summary>邮箱 + 密码登录。成功后把会话 cookie 加密存本地，并缓存昵称/头像。</summary>
    public async Task<LoginResult> LoginAsync(string email, string password, CancellationToken ct = default)
    {
        var normalized = (email ?? "").Trim().ToLowerInvariant();
        var payload = JsonSerializer.Serialize(new { email = normalized, password = password ?? "" });
        using var request = new HttpRequestMessage(HttpMethod.Post, AuthBaseUrl + "/api/login.php")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-ML-Key", ApiKey);
        using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        var ok = false;
        var userEmail = "";
        var displayName = "";
        var avatarUrl = "";
        var msOid = "";
        var msName = "";
        var msEmail = "";
        string? error = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True) ok = true;
            if (root.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                if (u.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String) userEmail = em.GetString() ?? "";
                if (u.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String) displayName = dn.GetString() ?? "";
                if (u.TryGetProperty("avatar_url", out var av) && av.ValueKind == JsonValueKind.String) avatarUrl = av.GetString() ?? "";
                if (u.TryGetProperty("ms_oid", out var mo) && mo.ValueKind == JsonValueKind.String) msOid = mo.GetString() ?? "";
                if (u.TryGetProperty("ms_name", out var mn) && mn.ValueKind == JsonValueKind.String) msName = mn.GetString() ?? "";
                if (u.TryGetProperty("ms_email", out var me) && me.ValueKind == JsonValueKind.String) msEmail = me.GetString() ?? "";
            }
            if (root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String)
                error = eEl.GetString();
        }
        catch (JsonException)
        {
            // 非 JSON 响应（代理 / 网关错误页）
        }

        if (!ok)
        {
            if (string.IsNullOrWhiteSpace(error))
                error = $"登录失败（HTTP {(int)response.StatusCode}）。";
            Log.Warn($"MicLauncher 账号登录失败：{normalized} → {error}");
            return new LoginResult(false, "", error);
        }

        var cookie = ExtractSessionCookie(response);
        if (string.IsNullOrEmpty(cookie))
            return new LoginResult(false, "", "服务器没有返回登录会话，请稍后再试。");

        if (userEmail.Length == 0) userEmail = normalized;
        _state.Settings.MiclauncherEmail = userEmail;
        _state.Settings.MiclauncherDisplayName = displayName;
        _state.Settings.MiclauncherAvatarUrl = avatarUrl;
        _state.Settings.MiclauncherMsOid = msOid;
        _state.Settings.MiclauncherMsName = msName;
        _state.Settings.MiclauncherMsEmail = msEmail;
        _state.Settings.MiclauncherSession = SecretProtector.Protect(cookie);
        _state.Config.Save();
        Log.Info($"MicLauncher 账号登录成功：{userEmail}");
        _state.NotifyMiclauncherAuthChanged();
        return new LoginResult(true, userEmail, null);
    }

    /// <summary>用本地保存的会话 cookie 调 /api/me.php 校验是否仍有效，并刷新昵称/头像；401 会清本地会话。</summary>
    public async Task<(bool Ok, string Email)> ValidateAsync(CancellationToken ct = default)
    {
        if (!HasSession) return (false, "");
        var cookie = SecretProtector.Unprotect(_state.Settings.MiclauncherSession);
        if (string.IsNullOrEmpty(cookie))
        {
            ClearLocal();
            return (false, "");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, AuthBaseUrl + "/api/me.php");
            request.Headers.TryAddWithoutValidation("X-ML-Key", ApiKey);
            request.Headers.TryAddWithoutValidation("Cookie", CookieName + "=" + cookie);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True &&
                        root.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object)
                    {
                        var before = (_state.Settings.MiclauncherEmail, _state.Settings.MiclauncherDisplayName, _state.Settings.MiclauncherAvatarUrl, _state.Settings.MiclauncherMsOid, _state.Settings.MiclauncherMsName, _state.Settings.MiclauncherMsEmail);
                        if (u.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String)
                            _state.Settings.MiclauncherEmail = em.GetString() ?? _state.Settings.MiclauncherEmail;
                        if (u.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String)
                            _state.Settings.MiclauncherDisplayName = dn.GetString() ?? "";
                        if (u.TryGetProperty("avatar_url", out var av) && av.ValueKind == JsonValueKind.String)
                            _state.Settings.MiclauncherAvatarUrl = av.GetString() ?? "";
                        ApplyMsFields(u);
                        if (before != (_state.Settings.MiclauncherEmail, _state.Settings.MiclauncherDisplayName, _state.Settings.MiclauncherAvatarUrl, _state.Settings.MiclauncherMsOid, _state.Settings.MiclauncherMsName, _state.Settings.MiclauncherMsEmail))
                            _state.Config.Save();
                        _state.NotifyMiclauncherAuthChanged();
                        return (true, _state.Settings.MiclauncherEmail);
                    }
                }
                catch (JsonException)
                {
                }
            }

            // 401（会话过期/已注销）→ 清本地
            ClearLocal();
            return (false, "");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("MicLauncher 账号会话校验失败（网络）", ex);
            return (false, "");
        }
    }

    /// <summary>
    /// 修改账号资料：昵称和/或头像（POST /api/profile.php，需已登录）。
    /// avatarBytes 为图片原始字节（PNG/JPG/WebP，≤2MB），会转成 data URL 上传，服务端裁成 256×256。
    /// </summary>
    public async Task<LoginResult> UpdateProfileAsync(string? displayName = null, byte[]? avatarBytes = null, CancellationToken ct = default)
    {
        if (!HasSession) return new LoginResult(false, "", "尚未登录 MicLauncher 账号。");
        var cookie = SecretProtector.Unprotect(_state.Settings.MiclauncherSession);
        if (string.IsNullOrEmpty(cookie))
        {
            ClearLocal();
            return new LoginResult(false, "", "登录已过期，请重新登录。");
        }

        var payload = new Dictionary<string, object>();
        if (displayName != null) payload["display_name"] = displayName.Trim();
        if (avatarBytes is { Length: > 0 })
        {
            var mime = "image/png";
            if (avatarBytes.Length > 4 && avatarBytes[0] == 0xFF && avatarBytes[1] == 0xD8) mime = "image/jpeg";
            else if (avatarBytes.Length > 12 && avatarBytes[0] == (byte)'R' && avatarBytes[1] == (byte)'I' && avatarBytes[2] == (byte)'F' && avatarBytes[3] == (byte)'F') mime = "image/webp";
            payload["avatar_base64"] = "data:" + mime + ";base64," + Convert.ToBase64String(avatarBytes);
        }
        if (payload.Count == 0) return new LoginResult(true, Email, null);

        var json = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, AuthBaseUrl + "/api/profile.php")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-ML-Key", ApiKey);
        request.Headers.TryAddWithoutValidation("Cookie", CookieName + "=" + cookie);
        using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        string? error = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                if (u.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String)
                    _state.Settings.MiclauncherEmail = em.GetString() ?? _state.Settings.MiclauncherEmail;
                if (u.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String)
                    _state.Settings.MiclauncherDisplayName = dn.GetString() ?? "";
                if (u.TryGetProperty("avatar_url", out var av) && av.ValueKind == JsonValueKind.String)
                    _state.Settings.MiclauncherAvatarUrl = av.GetString() ?? "";
                ApplyMsFields(u);
                _state.Config.Save();
                _state.NotifyMiclauncherAuthChanged();
                return new LoginResult(true, Email, null);
            }
            if (root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String)
                error = eEl.GetString();
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                ClearLocal();
                error ??= "登录已过期，请重新登录。";
            }
        }
        catch (JsonException)
        {
        }

        return new LoginResult(false, "", string.IsNullOrWhiteSpace(error) ? $"修改失败（HTTP {(int)response.StatusCode}）。" : error);
    }

    /// <summary>退出登录：通知 auth 站注销会话，再清本机保存的 cookie 与缓存的资料。</summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        var cookie = SecretProtector.Unprotect(_state.Settings.MiclauncherSession);
        if (!string.IsNullOrEmpty(cookie))
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, AuthBaseUrl + "/api/logout.php");
                request.Headers.TryAddWithoutValidation("X-ML-Key", ApiKey);
                request.Headers.TryAddWithoutValidation("Cookie", CookieName + "=" + cookie);
                using var _ = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn("通知 auth 站退出登录失败", ex);
            }
        }
        ClearLocal();
    }

    /// <summary>把 API 返回的 user 对象里的 Microsoft 账号绑定信息写入本地缓存。</summary>
    private void ApplyMsFields(JsonElement u)
    {
        if (u.TryGetProperty("ms_oid", out var mo) && mo.ValueKind == JsonValueKind.String)
            _state.Settings.MiclauncherMsOid = mo.GetString() ?? "";
        if (u.TryGetProperty("ms_name", out var mn) && mn.ValueKind == JsonValueKind.String)
            _state.Settings.MiclauncherMsName = mn.GetString() ?? "";
        if (u.TryGetProperty("ms_email", out var me) && me.ValueKind == JsonValueKind.String)
            _state.Settings.MiclauncherMsEmail = me.GetString() ?? "";
    }

    /// <summary>
    /// 绑定 Microsoft 账号（POST /api/bind-microsoft.php）：oid/name/email 来自 Microsoft 账号 OAuth 的 id_token。
    /// 只保存 Microsoft 账号身份，不涉及 Minecraft / Xbox 游戏档案。
    /// </summary>
    public async Task<LoginResult> BindMicrosoftAccountAsync(string oid, string name, string email, CancellationToken ct = default)
    {
        return await PostMicrosoftBindingAsync(JsonSerializer.Serialize(new { oid, name, email }), ct).ConfigureAwait(false);
    }

    /// <summary>解除 Microsoft 账号绑定。</summary>
    public async Task<LoginResult> UnbindMicrosoftAccountAsync(CancellationToken ct = default)
    {
        return await PostMicrosoftBindingAsync("{\"unbind\":true}", ct).ConfigureAwait(false);
    }

    private async Task<LoginResult> PostMicrosoftBindingAsync(string payload, CancellationToken ct)
    {
        if (!HasSession) return new LoginResult(false, "", "尚未登录 MicLauncher 账号。");
        var cookie = SecretProtector.Unprotect(_state.Settings.MiclauncherSession);
        if (string.IsNullOrEmpty(cookie))
        {
            ClearLocal();
            return new LoginResult(false, "", "登录已过期，请重新登录。");
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, AuthBaseUrl + "/api/bind-microsoft.php")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-ML-Key", ApiKey);
        request.Headers.TryAddWithoutValidation("Cookie", CookieName + "=" + cookie);
        using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        string? error = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                ApplyMsFields(u);
                _state.Config.Save();
                return new LoginResult(true, Email, null);
            }
            if (root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String)
                error = eEl.GetString();
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                ClearLocal();
                error ??= "登录已过期，请重新登录。";
            }
        }
        catch (JsonException)
        {
        }

        return new LoginResult(false, "", string.IsNullOrWhiteSpace(error) ? $"Microsoft 账号绑定失败（HTTP {(int)response.StatusCode}）。" : error);
    }
    // ------------------------------------------------------------------ 服务器云同步（账号）
    /// <summary>获取当前账号的云端服务器列表（GET /api/servers.php，需已登录）。</summary>
    public async Task<ServerSyncService.CloudListResult> GetCloudServersAsync(CancellationToken ct = default)
    {
        if (!HasSession) return new ServerSyncService.CloudListResult(false, new List<GameServer>(), "请先登录 MicLauncher 账号。");
        var cookie = SecretProtector.Unprotect(_state.Settings.MiclauncherSession);
        if (string.IsNullOrEmpty(cookie))
        {
            ClearLocal();
            return new ServerSyncService.CloudListResult(false, new List<GameServer>(), "账号登录已失效，请重新登录。");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, AuthBaseUrl + "/api/servers.php");
            request.Headers.TryAddWithoutValidation("X-ML-Key", ApiKey);
            request.Headers.TryAddWithoutValidation("Cookie", CookieName + "=" + cookie);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parse = ServerSyncService.ParseList(body);
            if (response.IsSuccessStatusCode && parse.Ok)
                return parse;
            if ((int)response.StatusCode == 401)
            {
                ClearLocal();
                return new ServerSyncService.CloudListResult(false, new List<GameServer>(), "账号登录已失效，请重新登录。");
            }
            return new ServerSyncService.CloudListResult(false, new List<GameServer>(), parse.Error ?? $"获取云端服务器失败（HTTP {(int)response.StatusCode}）。");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("获取云端服务器失败（网络）", ex);
            return new ServerSyncService.CloudListResult(false, new List<GameServer>(), "网络连接失败，请稍后再试。");
        }
    }

    /// <summary>用传入列表整体覆盖云端服务器（POST /api/servers.php，需已登录）。</summary>
    public async Task<(bool Ok, string Error)> SaveCloudServersAsync(IReadOnlyList<GameServer> servers, CancellationToken ct = default)
    {
        if (!HasSession) return (false, "请先登录 MicLauncher 账号。");
        var cookie = SecretProtector.Unprotect(_state.Settings.MiclauncherSession);
        if (string.IsNullOrEmpty(cookie))
        {
            ClearLocal();
            return (false, "账号登录已失效，请重新登录。");
        }

        try
        {
            var json = ServerSyncService.BuildSaveJson(servers);
            using var request = new HttpRequestMessage(HttpMethod.Post, AuthBaseUrl + "/api/servers.php")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("X-ML-Key", ApiKey);
            request.Headers.TryAddWithoutValidation("Cookie", CookieName + "=" + cookie);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var ok = false;
            string? error = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True) ok = true;
                if (root.TryGetProperty("error", out var e1) && e1.ValueKind == JsonValueKind.String) error = e1.GetString();
                if (root.TryGetProperty("message", out var e2) && e2.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(error)) error = e2.GetString();
            }
            catch (JsonException)
            {
            }

            if (ok) return (true, "");
            if ((int)response.StatusCode == 401)
            {
                ClearLocal();
                error ??= "账号登录已失效，请重新登录。";
            }
            return (false, string.IsNullOrWhiteSpace(error) ? $"保存云端服务器失败（HTTP {(int)response.StatusCode}）。" : error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("保存云端服务器失败（网络）", ex);
            return (false, "网络连接失败，请稍后再试。");
        }
    }
    // ------------------------------------------------------------------ 数字许可证（关联账户）
    public sealed record LicenseInfoResult(bool Ok, string LicenseHash, string BoundAt, string? Error);
    public sealed record AttachLicenseResult(bool Ok, string LicenseHash, string BoundAt, string? Error);

    /// <summary>读取当前登录账户关联的许可证哈希（GET /api/license/info.php，需已登录）。</summary>
    public async Task<LicenseInfoResult> GetLicenseInfoAsync(CancellationToken ct = default)
    {
        if (!IsSignedIn) return new LicenseInfoResult(false, "", "", "请先登录 MicLauncher 账号。");
        var cookie = SecretProtector.Unprotect(_state.Settings.MiclauncherSession);
        if (string.IsNullOrEmpty(cookie))
        {
            ClearLocal();
            return new LicenseInfoResult(false, "", "", "账号登录已失效，请重新登录。");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, AuthBaseUrl + "/api/license/info.php");
            request.Headers.TryAddWithoutValidation("X-ML-Key", ApiKey);
            request.Headers.TryAddWithoutValidation("Cookie", CookieName + "=" + cookie);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var ok = false;
            var hash = "";
            var boundAt = "";
            string? errorCode = null;
            string? message = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True) ok = true;
                if (root.TryGetProperty("license_hash", out var hEl) && hEl.ValueKind == JsonValueKind.String) hash = hEl.GetString() ?? "";
                if (root.TryGetProperty("license_bound_at", out var bEl) && bEl.ValueKind == JsonValueKind.String) boundAt = bEl.GetString() ?? "";
                if (root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String) errorCode = eEl.GetString();
                if (root.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String) message = mEl.GetString();
            }
            catch (JsonException)
            {
            }

            if (response.IsSuccessStatusCode && ok)
                return new LicenseInfoResult(true, hash, boundAt, null);
            if ((int)response.StatusCode == 401)
            {
                ClearLocal();
                return new LicenseInfoResult(false, "", "", "账号登录已失效，请重新登录。");
            }
            var err = !string.IsNullOrWhiteSpace(message) ? message
                : errorCode switch
                {
                    "unauthorized" => "账号登录已失效，请重新登录。",
                    "banned" => "该账号已被封禁。",
                    _ => $"获取账户许可证信息失败（HTTP {(int)response.StatusCode}）。"
                };
            return new LicenseInfoResult(false, "", "", err);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("获取账户许可证信息失败（网络）", ex);
            return new LicenseInfoResult(false, "", "", "网络连接失败，请稍后再试。");
        }
    }

    /// <summary>把本机已激活的许可证关联到当前登录账户（POST /api/license/attach.php，需已登录）。</summary>
    public async Task<AttachLicenseResult> AttachLicenseAsync(string licenseHash, CancellationToken ct = default)
    {
        if (!IsSignedIn) return new AttachLicenseResult(false, "", "", "请先登录 MicLauncher 账号。");
        if (string.IsNullOrWhiteSpace(licenseHash)) return new AttachLicenseResult(false, "", "", "缺少许可证信息，无法关联账户。");
        var cookie = SecretProtector.Unprotect(_state.Settings.MiclauncherSession);
        if (string.IsNullOrEmpty(cookie))
        {
            ClearLocal();
            return new AttachLicenseResult(false, "", "", "账号登录已失效，请重新登录。");
        }

        try
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["license_hash"] = licenseHash.Trim()
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, AuthBaseUrl + "/api/license/attach.php")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("X-ML-Key", ApiKey);
            request.Headers.TryAddWithoutValidation("Cookie", CookieName + "=" + cookie);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var ok = false;
            var hash = "";
            var boundAt = "";
            string? errorCode = null;
            string? message = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True) ok = true;
                if (root.TryGetProperty("license_hash", out var hEl) && hEl.ValueKind == JsonValueKind.String) hash = hEl.GetString() ?? "";
                if (root.TryGetProperty("license_bound_at", out var bEl) && bEl.ValueKind == JsonValueKind.String) boundAt = bEl.GetString() ?? "";
                if (root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String) errorCode = eEl.GetString();
                if (root.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String) message = mEl.GetString();
            }
            catch (JsonException)
            {
            }

            if (response.IsSuccessStatusCode && ok)
                return new AttachLicenseResult(true, string.IsNullOrWhiteSpace(hash) ? licenseHash.Trim() : hash, boundAt, null);
            if ((int)response.StatusCode == 401)
            {
                ClearLocal();
                return new AttachLicenseResult(false, "", "", "账号登录已失效，请重新登录。");
            }
            var err = !string.IsNullOrWhiteSpace(message) ? message
                : errorCode switch
                {
                    "bound_other_account" => "该激活码已关联到其他 MicLauncher 账户，无法关联到当前账户。",
                    "invalid_license" => "许可证无效，无法关联账户。",
                    "revoked" => "该许可证已被撤销，无法关联账户。",
                    "replaced" => "该激活码已被使用过，无法关联账户。",
                    "unauthorized" => "账号登录已失效，请重新登录。",
                    "banned" => "该账号已被封禁。",
                    _ => $"关联账户失败（HTTP {(int)response.StatusCode}）。"
                };
            return new AttachLicenseResult(false, "", "", err);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("关联账户失败（网络）", ex);
            return new AttachLicenseResult(false, "", "", "网络连接失败，请稍后再试。");
        }
    }
    public void ClearLocal()
    {
        // 账号绑定的许可证随账号退出 / 会话失效而失效：删除本地 license.json 并锁定自定义外观/主题色。
        // 仅在本机激活、未关联账号（Bound=false）的许可证不受影响，仍可离线使用。
        try
        {
            var local = LicenseService.LoadLocal();
            if (local is not null && local.Bound)
            {
                LicenseService.DeleteLocal();
                ThemeService.Lock();
                Log.Info("已退出 MicLauncher 账号：账号绑定的本地许可证已失效，外观已恢复默认。");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("清理账号绑定的本地许可证失败", ex);
        }
        _state.Settings.MiclauncherEmail = "";
        _state.Settings.MiclauncherDisplayName = "";
        _state.Settings.MiclauncherAvatarUrl = "";
        _state.Settings.MiclauncherMsOid = "";
        _state.Settings.MiclauncherMsName = "";
        _state.Settings.MiclauncherMsEmail = "";
        _state.Settings.MiclauncherSession = "";
        _state.Config.Save();
        _state.NotifyMiclauncherAuthChanged();
    }

    /// <summary>从 login 响应的 Set-Cookie 里取 MICCOOKIE 值。</summary>
    private static string? ExtractSessionCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return null;
        string? found = null;
        foreach (var v in values)
        {
            var first = v.Split(';', 2)[0].Trim();
            if (first.StartsWith(CookieName + "=", StringComparison.OrdinalIgnoreCase))
                found = first[(CookieName.Length + 1)..].Trim();
        }
        return string.IsNullOrEmpty(found) ? null : found;
    }
}
