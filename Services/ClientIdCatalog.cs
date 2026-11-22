using System.Text.Json;
using System.Text.Json.Serialization;

namespace MicLauncher.Services;

public sealed class ClientIdProfile
{
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("clientId")] public string ClientId { get; set; } = "";
    [JsonPropertyName("thirdParty")] public bool ThirdParty { get; set; }
    [JsonPropertyName("requiresInput")] public bool RequiresInput { get; set; }
}

/// <summary>
/// External client ID catalog. The executable never embeds third-party IDs;
/// clientids.json can be edited next to the app or in the user data directory.
/// </summary>
public static class ClientIdCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static IReadOnlyList<ClientIdProfile> Profiles { get; private set; } = Array.Empty<ClientIdProfile>();
    public static string SourcePath { get; private set; } = "";

    public static string DefaultClientId =>
        Profiles.FirstOrDefault(x => !x.ThirdParty && !x.RequiresInput && Guid.TryParse(x.ClientId, out _))?.ClientId
        ?? Profiles.FirstOrDefault(x => !x.RequiresInput && Guid.TryParse(x.ClientId, out _))?.ClientId
        ?? "";

    public static ClientIdProfile? FindByKey(string key)
        => Profiles.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    public static ClientIdProfile? FindByClientId(string clientId)
        => Profiles.FirstOrDefault(x => x.ClientId.Equals(clientId, StringComparison.OrdinalIgnoreCase));

    public static void Load()
    {
        var candidates = new[]
        {
            Path.Combine(ConfigService.RootDirectory, "clientids.json"),
            Path.Combine(AppContext.BaseDirectory, "clientids.json")
        };

        foreach (var path in candidates)
        {
            try
            {
                if (!File.Exists(path)) continue;
                var json = File.ReadAllText(path);
                var document = JsonSerializer.Deserialize<CatalogDocument>(json, JsonOptions);
                if (document?.Profiles is null || document.Profiles.Count == 0) continue;
                Profiles = document.Profiles
                    .Where(x => !string.IsNullOrWhiteSpace(x.Key) && !string.IsNullOrWhiteSpace(x.Name))
                    .ToList();
                SourcePath = path;
                Log.Info($"已加载 Client ID 目录：{path}（{Profiles.Count} 个配置）");
                return;
            }
            catch (Exception ex)
            {
                Log.Warn($"读取 Client ID 目录失败：{path}", ex);
            }
        }

        Profiles = Array.Empty<ClientIdProfile>();
        SourcePath = "";
        Log.Warn("未找到可用的 clientids.json，正版登录不可用。");
    }

    private sealed class CatalogDocument
    {
        [JsonPropertyName("profiles")] public List<ClientIdProfile>? Profiles { get; set; }
    }
}
