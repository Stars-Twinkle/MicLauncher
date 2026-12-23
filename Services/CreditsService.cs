using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>鸣谢名单条目（GET https://www.miclauncher.cn/api/credits.php）。</summary>
public sealed record CreditItem(string Name, string Kind, string AvatarUrl, string IconUrl = "");

/// <summary>
/// 设置 → 关于 → 鸣谢：公开的鸣谢名单接口。
/// 带 60 秒内存缓存（避免每次进入都请求）；失败点击重试时强制刷新。
/// </summary>
public static class CreditsService
{
    public const string CreditsUrl = "https://www.miclauncher.cn/api/credits.php";

    /// <summary>展示顺序：开发者、服主、赞助者、测试人员、特别鸣谢。</summary>
    public static readonly string[] KindOrder = { "developer", "owner", "sponsor", "tester", "special" };

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);
    private static readonly object Gate = new();
    private static List<CreditItem>? _cache;
    private static DateTime _cacheAtUtc = DateTime.MinValue;

    public static string KindLabel(string? kind) => LicenseService.NormalizeKind(kind) switch
    {
        "developer" => "开发者",
        "owner" => "服主",
        "tester" => "测试人员",
        "sponsor" => "赞助者",
        "special" => "特别鸣谢",
        _ => ""
    };

    /// <summary>纯色钩子素材（Assets/Hooks/hook-{kind}.png）；无效类型返回空串。</summary>
    public static string KindHookUri(string? kind) => LicenseService.KindHookUri(kind);

    /// <summary>缓存未过期时返回副本。</summary>
    public static bool TryGetCached(out List<CreditItem> items)
    {
        lock (Gate)
        {
            if (_cache is not null && DateTime.UtcNow - _cacheAtUtc < CacheTtl)
            {
                items = new List<CreditItem>(_cache);
                return true;
            }
        }
        items = new List<CreditItem>();
        return false;
    }

    public static void ClearCache()
    {
        lock (Gate)
        {
            _cache = null;
            _cacheAtUtc = DateTime.MinValue;
        }
    }

    /// <summary>获取鸣谢名单；force=true 跳过缓存（失败重试）。网络/解析失败返回 Ok=false，由界面展示重试。</summary>
    public static async Task<(bool Ok, List<CreditItem> Items, string Error)> GetCreditsAsync(bool force = false, CancellationToken ct = default)
    {
        if (!force && TryGetCached(out var cached)) return (true, cached, "");
        try
        {
            var json = await HttpService.GetRawAsync(CreditsUrl, null, ct).ConfigureAwait(false);
            var (ok, items, error) = ParseCredits(json);
            if (ok)
            {
                lock (Gate)
                {
                    _cache = new List<CreditItem>(items);
                    _cacheAtUtc = DateTime.UtcNow;
                }
            }
            return (ok, items, error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("获取鸣谢名单失败", ex);
            return (false, new List<CreditItem>(), ex.Message);
        }
    }

    /// <summary>解析 { ok, count, items:[{name,kind,avatar_url}] }；未知类型/空名字的条目忽略。</summary>
    public static (bool Ok, List<CreditItem> Items, string Error) ParseCredits(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (false, new List<CreditItem>(), "响应格式异常");
            if (!root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.True)
                return (false, new List<CreditItem>(), "服务端返回失败");

            var items = new List<CreditItem>();
            if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var name = el.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                        ? (nEl.GetString() ?? "").Trim() : "";
                    var kind = LicenseService.NormalizeKind(
                        el.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() : "");
                    var avatar = el.TryGetProperty("avatar_url", out var aEl) && aEl.ValueKind == JsonValueKind.String
                        ? (aEl.GetString() ?? "").Trim() : "";
                    var icon = el.TryGetProperty("icon_url", out var iEl) && iEl.ValueKind == JsonValueKind.String
                        ? (iEl.GetString() ?? "").Trim() : "";
                    if (name.Length == 0 || kind.Length == 0) continue;
                    items.Add(new CreditItem(name, kind, avatar, icon));
                }
            }
            return (true, items, "");
        }
        catch (JsonException)
        {
            return (false, new List<CreditItem>(), "响应不是有效的 JSON");
        }
    }
}
