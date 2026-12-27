using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MicLauncher.Services;

/// <summary>
/// 社区搜索的中文→英文在线机器翻译兜底（MyMemory 公共接口，无需 Key）。
/// 只用于翻译内置术语词典未覆盖的中文片段；失败、超时或超额返回 null，由调用方回退到词典结果 / 原文。
/// </summary>
public static class CommunityTranslationService
{
    private const string Endpoint = "https://api.mymemory.translated.net/get";
    private const int MaxSourceChars = 120;
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<string?> TranslateAsync(string text, CancellationToken ct = default)
    {
        var q = (text ?? "").Trim();
        if (q.Length == 0) return null;
        if (q.Length > MaxSourceChars) q = q[..MaxSourceChars];
        if (Cache.TryGetValue(q, out var cached)) return cached;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            // 串行请求并缓存，减少触发公共接口速率限制的概率。
            await Gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (Cache.TryGetValue(q, out cached)) return cached;
                var url = $"{Endpoint}?q={Uri.EscapeDataString(q)}&langpair={Uri.EscapeDataString("zh-CN|en")}";
                using var response = await HttpService.Client.GetAsync(url, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    Log.Warn($"在线机翻失败：HTTP {(int)response.StatusCode}");
                    return null;
                }
                var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("quotaFinished", out var quotaEl) && quotaEl.ValueKind == JsonValueKind.True)
                {
                    Log.Warn("在线机翻今日额度已用完，已回退到内置词典/原文");
                    return null;
                }
                if (root.TryGetProperty("responseStatus", out var statusEl))
                {
                    var okStatus = statusEl.ValueKind == JsonValueKind.Number
                        ? statusEl.GetInt32() == 200
                        : statusEl.ValueKind == JsonValueKind.String && statusEl.GetString() == "200";
                    if (!okStatus)
                    {
                        Log.Warn($"在线机翻失败：responseStatus={statusEl}");
                        return null;
                    }
                }
                if (!root.TryGetProperty("responseData", out var dataEl) ||
                    !dataEl.TryGetProperty("translatedText", out var textEl) ||
                    textEl.ValueKind != JsonValueKind.String) return null;

                var result = WebUtility.HtmlDecode(textEl.GetString() ?? "").Trim();
                result = Regex.Replace(result, @"\s+", " ");
                if (result.Length == 0 || result.Length > 300) return null;
                if (result.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase)) return null;
                if (Regex.IsMatch(result, @"[\u3400-\u4DBF\u4E00-\u9FFF]")) return null; // 仍是中文，视为翻译失败
                if (!Regex.IsMatch(result, "[A-Za-z]")) return null;

                if (Cache.Count > 256) Cache.Clear();
                Cache[q] = result;
                return result;
            }
            finally
            {
                Gate.Release();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log.Warn("在线机翻超时，已回退到内置词典/原文");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("在线机翻失败，已回退到内置词典/原文", ex);
            return null;
        }
    }
}
