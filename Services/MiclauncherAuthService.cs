using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>
/// MicLauncher 账号（auth.miclauncher.cn）登录。
/// 启动器直接与账号站通信（HTTPS JSON API），全程不打开浏览器：
///   POST /api/login.php   {email,password} → {ok,user} + Set-Cookie: ml_sess=…（.miclauncher.cn 共享会话）
///   GET  /api/me.php      Cookie: ml_sess=… → {ok,user}
///   POST /api/logout.php  Cookie: ml_sess=… → {ok}
/// 会话 cookie 经 Windows DPAPI 加密后保存在本机 config.json（不落明文）。
/// </summary>
public sealed class MiclauncherAuthService
{
    public const string AuthBaseUrl = "https://auth.miclauncher.cn";
    private const string CookieName = "ml_sess";

    private readonly AppState _state;

    public MiclauncherAuthService(AppState state)
    {
        _state = state;
    }

    /// <summary>已登录的邮箱（本地保存）。</summary>
    public string Email => _state.Settings.MiclauncherEmail;

    public bool HasSession => !string.IsNullOrEmpty(_state.Settings.MiclauncherSession);

    public bool IsSignedIn => HasSession && !string.IsNullOrEmpty(Email);

    public sealed record LoginResult(bool Ok, string Email, string? Error);

    /// <summary>邮箱 + 密码登录。成功后把会话 cookie 加密存本地。</summary>
    public async Task<LoginResult> LoginAsync(string email, string password, CancellationToken ct = default)
    {
        var normalized = (email ?? "").Trim().ToLowerInvariant();
        var payload = JsonSerializer.Serialize(new { email = normalized, password = password ?? "" });
        using var request = new HttpRequestMessage(HttpMethod.Post, AuthBaseUrl + "/api/login.php")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        var ok = false;
        var userEmail = "";
        string? error = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True) ok = true;
            if (root.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object &&
                u.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String)
                userEmail = em.GetString() ?? "";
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
        _state.Settings.MiclauncherSession = SecretProtector.Protect(cookie);
        _state.Config.Save();
        Log.Info($"MicLauncher 账号登录成功：{userEmail}");
        return new LoginResult(true, userEmail, null);
    }

    /// <summary>用本地保存的会话 cookie 调 /api/me.php 校验是否仍有效；401 会清本地会话。</summary>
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
            request.Headers.TryAddWithoutValidation("Cookie", CookieName + "=" + cookie);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                    {
                        var em = _state.Settings.MiclauncherEmail;
                        if (root.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object &&
                            u.TryGetProperty("email", out var emEl) && emEl.ValueKind == JsonValueKind.String)
                            em = emEl.GetString() ?? em;
                        if (!string.Equals(em, _state.Settings.MiclauncherEmail, StringComparison.Ordinal))
                        {
                            _state.Settings.MiclauncherEmail = em;
                            _state.Config.Save();
                        }
                        return (true, em);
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

    /// <summary>退出登录：通知 auth 站注销会话，再清本机保存的 cookie。</summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        var cookie = SecretProtector.Unprotect(_state.Settings.MiclauncherSession);
        if (!string.IsNullOrEmpty(cookie))
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, AuthBaseUrl + "/api/logout.php");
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

    public void ClearLocal()
    {
        _state.Settings.MiclauncherEmail = "";
        _state.Settings.MiclauncherSession = "";
        _state.Config.Save();
    }

    /// <summary>从 login 响应的 Set-Cookie 里取 ml_sess 值（session_start + regenerate 可能有多条，取最后一条）。</summary>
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
