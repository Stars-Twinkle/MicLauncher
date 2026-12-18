using System.Text.Json.Serialization;
using MicLauncher.Models;

namespace MicLauncher.Services;

/// <summary>
/// 推荐服务器目录：从官网 https://www.miclauncher.cn/api/servers.php 在线拉取（不在客户端写死）。
/// 拉取失败时保留上一次成功的结果；LastError 供页面提示。
/// </summary>
public static class ServerCatalog
{
    public const string RecommendedListUrl = "https://www.miclauncher.cn/api/servers.php";

    private static readonly List<GameServer> _recommended = new();
    private static bool _loading;
    private static DateTime _lastAttempt = DateTime.MinValue;

    /// <summary>最近一次成功拉取的推荐服务器列表（只在 UI 线程读写）。</summary>
    public static IReadOnlyList<GameServer> Recommended => _recommended;
    public static string LastError { get; private set; } = "";
    public static bool HasLoaded { get; private set; }

    /// <summary>拉取推荐服务器列表。5 分钟内不重复拉（force:true 强制）。</summary>
    public static async Task<bool> RefreshAsync(bool force = false, CancellationToken ct = default)
    {
        if (_loading) return false;
        if (!force && HasLoaded && DateTime.UtcNow - _lastAttempt < TimeSpan.FromMinutes(5)) return true;
        _loading = true;
        _lastAttempt = DateTime.UtcNow;
        try
        {
            var resp = await HttpService.GetJsonAsync<ServerListResponse>(RecommendedListUrl, ct);
            var list = new List<GameServer>();
            if (resp.Servers is not null)
            {
                foreach (var s in resp.Servers)
                {
                    if (s is null || string.IsNullOrWhiteSpace(s.Name) || s.Addresses is null) continue;
                    var gs = new GameServer
                    {
                        Id = string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString("N") : s.Id.Trim(),
                        Name = s.Name.Trim(),
                        Note = (s.Note ?? "").Trim(),
                        IsRecommended = true,
                        Addresses = new List<ServerAddress>()
                    };
                    foreach (var a in s.Addresses)
                    {
                        if (a is null || string.IsNullOrWhiteSpace(a.Host)) continue;
                        var port = a.Port > 0 ? a.Port : 25565;
                        gs.Addresses.Add(new ServerAddress
                        {
                            Label = (a.Label ?? "").Trim(),
                            Host = a.Host.Trim(),
                            Port = port,
                            ExplicitPort = port != 25565
                        });
                    }
                    if (gs.Addresses.Count > 0) list.Add(gs);
                }
            }
            if (list.Count == 0) throw new InvalidOperationException("推荐服务器列表为空。");
            _recommended.Clear();
            _recommended.AddRange(list);
            HasLoaded = true;
            LastError = "";
            Log.Info($"推荐服务器列表已更新：{_recommended.Count} 个服务器 / {_recommended.Sum(s => s.Addresses.Count)} 条线路");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Warn("拉取推荐服务器列表失败", ex);
            return false;
        }
        finally
        {
            _loading = false;
        }
    }

    private sealed class ServerListResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("servers")] public List<ServerEntryDto>? Servers { get; set; }
    }

    private sealed class ServerEntryDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("note")] public string? Note { get; set; }
        [JsonPropertyName("addresses")] public List<ServerAddressDto>? Addresses { get; set; }
    }

    private sealed class ServerAddressDto
    {
        [JsonPropertyName("label")] public string? Label { get; set; }
        [JsonPropertyName("host")] public string Host { get; set; } = "";
        [JsonPropertyName("port")] public int Port { get; set; }
    }
}