using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MicLauncher.Models;

namespace MicLauncher.Services;

/// <summary>
/// 服务器列表云同步的纯逻辑：比较本地 / 云端差异、合并、JSON 序列化与解析。
/// 不依赖 UI，便于单元测试与复用。
/// 规则：
///  - 云端有本地没有的服务器 → 需要用户选择「覆盖 / 合并」；
///  - 云端没有本地没有的（本地为超集，或本地有新增/修改）→ 直接上传本地到云端；
///  - 完全一致 → 无需同步。
/// </summary>
public static class ServerSyncService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public sealed class SyncDiff
    {
        /// <summary>本地有、云端没有的服务器。</summary>
        public List<GameServer> LocalOnly { get; } = new();
        /// <summary>云端有、本地没有的服务器。</summary>
        public List<GameServer> OnlineOnly { get; } = new();
        /// <summary>两边都有（按 Id 匹配）的服务器数量。</summary>
        public int SameCount { get; set; }
        /// <summary>两边都有但内容（名称/备注/线路）不同的数量。</summary>
        public int ChangedSameCount { get; set; }

        /// <summary>本地存在新增或修改 → 需要推送到云端。</summary>
        public bool HasLocalChanges => LocalOnly.Count > 0 || ChangedSameCount > 0;
        /// <summary>云端存在本地没有的服务器 → 必须先让用户选择覆盖或合并。</summary>
        public bool HasOnlineOnly => OnlineOnly.Count > 0;
    }

    /// <summary>比较本地与云端列表（按服务器 Id 匹配，忽略大小写）。</summary>
    public static SyncDiff Diff(IReadOnlyList<GameServer> local, IReadOnlyList<GameServer> online)
    {
        var diff = new SyncDiff();
        var onlineById = new Dictionary<string, GameServer>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in online)
        {
            onlineById[NormalizeId(o.Id)] = o;
        }

        var localIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in local)
        {
            var id = NormalizeId(l.Id);
            localIds.Add(id);
            if (onlineById.TryGetValue(id, out var o))
            {
                diff.SameCount++;
                if (Fingerprint(l) != Fingerprint(o))
                {
                    diff.ChangedSameCount++;
                }
            }
            else
            {
                diff.LocalOnly.Add(l);
            }
        }

        foreach (var o in online)
        {
            if (!localIds.Contains(NormalizeId(o.Id)))
            {
                diff.OnlineOnly.Add(o);
            }
        }
        return diff;
    }

    /// <summary>合并：保留本地全部服务器（同名 Id 以本地内容为准），追加云端独有的服务器。</summary>
    public static List<GameServer> Merge(IReadOnlyList<GameServer> local, IReadOnlyList<GameServer> online)
    {
        var result = Clone(local);
        var ids = new HashSet<string>(result.Select(s => NormalizeId(s.Id)), StringComparer.OrdinalIgnoreCase);
        foreach (var o in online)
        {
            if (ids.Add(NormalizeId(o.Id)))
            {
                result.Add(CloneServer(o));
            }
        }
        return result;
    }

    public static List<GameServer> Clone(IEnumerable<GameServer> servers) => servers.Select(CloneServer).ToList();

    public static GameServer CloneServer(GameServer s) => new()
    {
        Id = NormalizeId(s.Id),
        Name = (s.Name ?? "").Trim(),
        Note = (s.Note ?? "").Trim(),
        IsRecommended = false,
        Addresses = (s.Addresses ?? new List<ServerAddress>()).Select(a => new ServerAddress
        {
            Label = (a.Label ?? "").Trim(),
            Host = (a.Host ?? "").Trim(),
            Port = a.Port,
            ExplicitPort = a.ExplicitPort
        }).ToList()
    };

    /// <summary>生成 POST /api/servers.php 的请求体 JSON。</summary>
    public static string BuildSaveJson(IReadOnlyList<GameServer> servers)
    {
        var dto = new CloudSaveDto
        {
            Servers = servers.Select(s => new CloudServerDto
            {
                Id = NormalizeId(s.Id),
                Name = (s.Name ?? "").Trim(),
                Note = (s.Note ?? "").Trim(),
                Addresses = (s.Addresses ?? new List<ServerAddress>()).Select(a => new CloudAddressDto
                {
                    Label = (a.Label ?? "").Trim(),
                    Host = (a.Host ?? "").Trim(),
                    Port = a.Port,
                    ExplicitPort = a.ExplicitPort
                }).ToList()
            }).ToList()
        };
        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    /// <summary>解析 GET /api/servers.php 的响应体；失败时返回 Error。</summary>
    public static CloudListResult ParseList(string json)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<CloudListDto>(json, JsonOptions);
            if (dto is null)
            {
                return new CloudListResult(false, new List<GameServer>(), "服务器返回数据无法解析。");
            }
            if (!dto.Ok)
            {
                return new CloudListResult(false, new List<GameServer>(), FirstNonEmpty(dto.Message, dto.Error) ?? "获取云端服务器失败。");
            }
            var list = new List<GameServer>();
            foreach (var s in dto.Servers ?? new List<CloudServerDto>())
            {
                if (s is null || string.IsNullOrWhiteSpace(s.Name))
                {
                    continue;
                }
                var gs = new GameServer
                {
                    Id = NormalizeId(s.Id),
                    Name = s.Name.Trim(),
                    Note = (s.Note ?? "").Trim(),
                    IsRecommended = false,
                    Addresses = new List<ServerAddress>()
                };
                foreach (var a in s.Addresses ?? new List<CloudAddressDto>())
                {
                    if (a is null || string.IsNullOrWhiteSpace(a.Host))
                    {
                        continue;
                    }
                    var port = a.Port > 0 ? a.Port : 25565;
                    gs.Addresses.Add(new ServerAddress
                    {
                        Label = (a.Label ?? "").Trim(),
                        Host = a.Host.Trim(),
                        Port = port,
                        ExplicitPort = a.ExplicitPort
                    });
                }
                if (gs.Addresses.Count > 0)
                {
                    list.Add(gs);
                }
            }
            return new CloudListResult(true, list, null);
        }
        catch (JsonException)
        {
            return new CloudListResult(false, new List<GameServer>(), "服务器返回数据无法解析。");
        }
    }

    public sealed record CloudListResult(bool Ok, List<GameServer> Servers, string? Error);

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static string NormalizeId(string? id) => string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id.Trim();

    private static string Fingerprint(GameServer s)
    {
        var addrs = (s.Addresses ?? new List<ServerAddress>()).Select(a =>
            (a.Label ?? "").Trim() + "\u001d" + (a.Host ?? "").Trim().ToLowerInvariant() + "\u001d" + a.Port + "\u001d" + (a.ExplicitPort ? "1" : "0"));
        return (s.Name ?? "").Trim() + "\u001f" + (s.Note ?? "").Trim() + "\u001f" + string.Join("\u001e", addrs);
    }

    private sealed class CloudSaveDto
    {
        [JsonPropertyName("servers")] public List<CloudServerDto> Servers { get; set; } = new();
    }

    private sealed class CloudListDto
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("servers")] public List<CloudServerDto>? Servers { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }

    private sealed class CloudServerDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("note")] public string? Note { get; set; }
        [JsonPropertyName("addresses")] public List<CloudAddressDto>? Addresses { get; set; }
    }

    private sealed class CloudAddressDto
    {
        [JsonPropertyName("label")] public string? Label { get; set; }
        [JsonPropertyName("host")] public string? Host { get; set; }
        [JsonPropertyName("port")] public int Port { get; set; }
        [JsonPropertyName("explicitPort")] public bool ExplicitPort { get; set; }
    }
}
