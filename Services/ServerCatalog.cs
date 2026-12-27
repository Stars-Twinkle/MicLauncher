using System.Net.Http;
using System.Text;
using System.Text.Json;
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
    public const string OwnerServerApiUrl = "https://www.miclauncher.cn/api/owner-server.php";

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
            // force 重拉时加时间戳，绕过 /api/servers.php 的短缓存，保证服主保存后立刻看到新内容。
            var url = force
                ? RecommendedListUrl + "?t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                : RecommendedListUrl;
            var resp = await HttpService.GetJsonAsync<ServerListResponse>(url, ct);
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
                        IconUrl = (s.Icon ?? "").Trim(),
                        OwnerMicid = (s.Owner?.Micid ?? "").Trim(),
                        OwnerName = (s.Owner?.Name ?? "").Trim(),
                        OwnerAvatarUrl = (s.Owner?.AvatarUrl ?? "").Trim(),
                        OwnerIconUrl = string.IsNullOrWhiteSpace(s.Owner?.IconUrl) ? (s.Icon ?? "").Trim() : s.Owner!.IconUrl!.Trim(),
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

    /// <summary>当前 MicLauncher 登录账号（服务端 credits 校验）可编辑的推荐服务器；不是服主返回空。</summary>
    public static async Task<OwnedServerInfo?> FetchOwnedServerAsync(string micookie, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(micookie)) return null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, OwnerServerApiUrl);
            req.Headers.TryAddWithoutValidation("X-ML-Key", MiclauncherAuthService.ApiKey);
            req.Headers.TryAddWithoutValidation("Cookie", "MICCOOKIE=" + micookie);
            using var resp = await HttpService.Client.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn($"查询可编辑推荐服务器失败：HTTP {(int)resp.StatusCode}");
                return null;
            }
            return ParseOwnedServer(body);
        }
        catch (Exception ex)
        {
            Log.Warn("查询可编辑推荐服务器失败", ex);
            return null;
        }
    }

    /// <summary>保存当前服主的推荐服务器名称 / 备注 / 通道（官网与启动器共用数据）。</summary>
    public static async Task<(bool Ok, string Error)> SaveOwnedServerAsync(string micookie, string serverId,
        string name, string note, IReadOnlyList<ServerAddress> addresses, CancellationToken ct = default)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                server_id = serverId,
                name,
                note,
                addresses = addresses.Select(a => new { label = a.Label, host = a.Host, port = a.Port }).ToArray()
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, OwnerServerApiUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("X-ML-Key", MiclauncherAuthService.ApiKey);
            req.Headers.TryAddWithoutValidation("Cookie", "MICCOOKIE=" + micookie);
            using var resp = await HttpService.Client.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            try
            {
                var result = ParseOwnedSave(body);
                if (result.Ok) return (true, "");
                if (!string.IsNullOrWhiteSpace(result.Message)) return (false, result.Message!);
            }
            catch (JsonException) { }
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                return (false, "MicLauncher 账号登录已失效，请重新登录。");
            return (false, $"保存失败（HTTP {(int)resp.StatusCode}）。");
        }
        catch (Exception ex)
        {
            Log.Warn("保存推荐服务器信息失败", ex);
            return (false, "网络连接失败，请稍后重试：" + ex.Message);
        }
    }

    private static OwnedServerInfo? ParseOwnedServer(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
        if (!root.TryGetProperty("owner", out var owner) || owner.ValueKind != JsonValueKind.True) return null;
        if (!root.TryGetProperty("server", out var s) || s.ValueKind != JsonValueKind.Object) return null;
        return new OwnedServerInfo
        {
            Id = s.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() ?? "" : "",
            Name = s.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? "" : "",
            Note = s.TryGetProperty("note", out var note) && note.ValueKind == JsonValueKind.String ? note.GetString() ?? "" : "",
            Addresses = ParseAddresses(s)
        };
    }

    private static List<ServerAddress> ParseAddresses(JsonElement s)
    {
        var list = new List<ServerAddress>();
        if (!s.TryGetProperty("addresses", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var a in arr.EnumerateArray())
        {
            if (a.ValueKind != JsonValueKind.Object) continue;
            var host = a.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(host)) continue;
            var port = a.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv) ? pv : 25565;
            if (port < 1 || port > 65535) port = 25565;
            list.Add(new ServerAddress
            {
                Host = host,
                Port = port,
                ExplicitPort = port != 25565,
                Label = a.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : ""
            });
        }
        return list;
    }

    private static (bool Ok, string? Message) ParseOwnedSave(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
        var msg = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        return (ok, msg);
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
        [JsonPropertyName("icon")] public string? Icon { get; set; }
        [JsonPropertyName("owner")] public ServerOwnerDto? Owner { get; set; }
        [JsonPropertyName("addresses")] public List<ServerAddressDto>? Addresses { get; set; }
    }

    private sealed class ServerOwnerDto
    {
        [JsonPropertyName("micid")] public string? Micid { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("avatar_url")] public string? AvatarUrl { get; set; }
        [JsonPropertyName("hook")] public string? Hook { get; set; }
        [JsonPropertyName("icon_url")] public string? IconUrl { get; set; }
    }

    private sealed class ServerAddressDto
    {
        [JsonPropertyName("label")] public string? Label { get; set; }
        [JsonPropertyName("host")] public string Host { get; set; } = "";
        [JsonPropertyName("port")] public int Port { get; set; }
    }

    /// <summary>当前账号可编辑的推荐服务器信息（owner-server.php GET 返回）。</summary>
    public sealed class OwnedServerInfo
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Note { get; set; } = "";
        public List<ServerAddress> Addresses { get; set; } = new();
    }
}
