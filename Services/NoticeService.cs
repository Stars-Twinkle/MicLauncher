using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>一条服务器公告；Type=agreement 时必须同意协议，Refuse 会退出账户。</summary>
public sealed record AppNotice(string Key, string Type, string Title, string Body, string TermsVersion, string PrivacyVersion);

/// <summary>启动器公告与协议同意通道（auth.miclauncher.cn/api/notices.php，需已登录，MICCOOKIE 经 DPAPI 解密后仅放请求头）。</summary>
public sealed class NoticeService
{
    private readonly AppState _state;

    public NoticeService(AppState state) => _state = state;

    public async Task<IReadOnlyList<AppNotice>> GetPendingAsync(CancellationToken ct = default)
    {
        if (!_state.MlAuth.IsSignedIn) return Array.Empty<AppNotice>();
        var cookie = _state.MlAuth.ActiveMicookie;
        if (string.IsNullOrEmpty(cookie)) return Array.Empty<AppNotice>();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, MiclauncherAuthService.AuthBaseUrl + "/api/notices.php");
            request.Headers.TryAddWithoutValidation("X-ML-Key", MiclauncherAuthService.ApiKey);
            request.Headers.TryAddWithoutValidation("Cookie", "MICCOOKIE=" + cookie);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return Array.Empty<AppNotice>();
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("notices", out var list) || list.ValueKind != JsonValueKind.Array)
                return Array.Empty<AppNotice>();
            var notices = new List<AppNotice>();
            foreach (var item in list.EnumerateArray())
            {
                var key = Str(item, "key");
                var type = Str(item, "type");
                if (key.Length == 0 || type is not ("announcement" or "agreement")) continue;
                notices.Add(new AppNotice(key, type, Str(item, "title"), Str(item, "body"),
                    Str(item, "terms_version"), Str(item, "privacy_version")));
            }
            return notices;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("获取服务器公告失败", ex);
            return Array.Empty<AppNotice>();
        }
    }

    public Task<bool> AcknowledgeAsync(string noticeKey, CancellationToken ct = default)
        => SendActionAsync("ack", noticeKey, ct);

    public Task<bool> AgreeAsync(string noticeKey, CancellationToken ct = default)
        => SendActionAsync("agree", noticeKey, ct);

    public async Task RejectAsync(string noticeKey, CancellationToken ct = default)
    {
        // 记录拒绝（不保存协议同意）；即使记录失败也由调用方继续退出本地/服务端登录。
        await SendActionAsync("reject", noticeKey, ct).ConfigureAwait(false);
    }

    private async Task<bool> SendActionAsync(string action, string noticeKey, CancellationToken ct = default)
    {
        if (!_state.MlAuth.IsSignedIn || string.IsNullOrWhiteSpace(noticeKey)) return false;
        var cookie = _state.MlAuth.ActiveMicookie;
        if (string.IsNullOrEmpty(cookie)) return false;
        try
        {
            var payload = JsonSerializer.Serialize(new { action, notice_key = noticeKey });
            using var request = new HttpRequestMessage(HttpMethod.Post, MiclauncherAuthService.AuthBaseUrl + "/api/notices.php")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("X-ML-Key", MiclauncherAuthService.ApiKey);
            request.Headers.TryAddWithoutValidation("Cookie", "MICCOOKIE=" + cookie);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"提交公告操作失败（{action}）", ex);
            return false;
        }
    }

    private static string Str(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
