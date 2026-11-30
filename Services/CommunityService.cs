using System.Net.Http;
using System.Text.Json;
using MicLauncher.Models;

namespace MicLauncher.Services;

public sealed class CommunityItem
{
    public string Source { get; init; } = "modrinth";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Author { get; init; } = "";
    public long Downloads { get; init; }
    public string IconUrl { get; init; } = "";
    public string Type { get; init; } = "mod";
    public string Meta => (Source == "curseforge" ? "CurseForge" : "Modrinth") + "  ·  " +
                          (Downloads >= 1_000_000 ? $"{Downloads / 1_000_000d:0.0}M" :
                           Downloads >= 1_000 ? $"{Downloads / 1_000d:0.0}K" : Downloads.ToString());
}

public sealed class CommunityFile
{
    public string Url { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Version { get; init; } = "";
    public List<string> GameVersions { get; init; } = new();
    public List<string> Loaders { get; init; } = new();
    public string Label => string.IsNullOrWhiteSpace(Version) ? FileName : $"{Version}  ·  {FileName}";
}

public sealed class CommunityService
{
    private static readonly HttpClient Client = HttpService.Client;

    public async Task<List<CommunityItem>> SearchAsync(string source, string type, string query,
        string? gameVersion, string? loader, CancellationToken ct = default)
        => source == "curseforge"
            ? await SearchCurseForgeAsync(type, query, gameVersion, loader, ct).ConfigureAwait(false)
            : await SearchModrinthAsync(type, query, gameVersion, loader, ct).ConfigureAwait(false);

    private static async Task<List<CommunityItem>> SearchModrinthAsync(string type, string query,
        string? gameVersion, string? loader, CancellationToken ct)
    {
        var facet = new List<List<string>> { new() { "project_type:" + type } };
        if (!string.IsNullOrWhiteSpace(gameVersion)) facet.Add(new() { "versions:" + gameVersion });
        if (!string.IsNullOrWhiteSpace(loader) && type is "mod" or "modpack")
            facet.Add(new() { "categories:" + loader });
        var url = "https://api.modrinth.com/v2/search?limit=20&query=" + Uri.EscapeDataString(query ?? "") +
                  "&facets=" + Uri.EscapeDataString(JsonSerializer.Serialize(facet));
        using var doc = JsonDocument.Parse(await Client.GetStringAsync(url, ct).ConfigureAwait(false));
        var result = new List<CommunityItem>();
        if (!doc.RootElement.TryGetProperty("hits", out var hits)) return result;
        foreach (var hit in hits.EnumerateArray())
        {
            result.Add(new CommunityItem
            {
                Source = "modrinth",
                Id = Get(hit, "project_id"),
                Name = Get(hit, "title"),
                Description = Get(hit, "description"),
                Author = Get(hit, "author"),
                Downloads = hit.TryGetProperty("downloads", out var d) ? d.GetInt64() : 0,
                IconUrl = Get(hit, "icon_url"),
                Type = type
            });
        }
        return result;
    }

    private static async Task<List<CommunityItem>> SearchCurseForgeAsync(string type, string query,
        string? gameVersion, string? loader, CancellationToken ct)
    {
        var apiKey = App.State.Settings.CurseForgeApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("未设置 CurseForge API Key。请先在设置中填写，或改用 Modrinth 源。");
        var classId = type switch
        {
            "modpack" => 4471,
            "resourcepack" => 12,
            "shader" => 6552,
            "datapack" => 6945,
            _ => 6
        };
        var url = $"https://api.curseforge.com/v1/mods/search?gameId=432&classId={classId}&index=0&pageSize=20" +
                  "&searchFilter=" + Uri.EscapeDataString(query ?? "");
        if (!string.IsNullOrWhiteSpace(gameVersion))
            url += "&gameVersion=" + Uri.EscapeDataString(gameVersion);
        var loaderType = LoaderType(loader);
        if (loaderType > 0) url += "&modLoaderType=" + loaderType;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("x-api-key", apiKey);
        using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"CurseForge 请求失败：{(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
        using var doc = JsonDocument.Parse(body);
        var result = new List<CommunityItem>();
        if (!doc.RootElement.TryGetProperty("data", out var data)) return result;
        foreach (var hit in data.EnumerateArray())
        {
            var author = "";
            if (hit.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array)
            {
                var first = authors.EnumerateArray().FirstOrDefault();
                if (first.ValueKind == JsonValueKind.Object) author = Get(first, "name");
            }
            var icon = "";
            if (hit.TryGetProperty("logo", out var logo) && logo.ValueKind == JsonValueKind.Object)
                icon = Get(logo, "url");
            result.Add(new CommunityItem
            {
                Source = "curseforge",
                Id = hit.TryGetProperty("id", out var id) ? id.GetInt32().ToString() : "",
                Name = Get(hit, "name"),
                Description = Get(hit, "summary"),
                Author = author,
                Downloads = hit.TryGetProperty("downloadCount", out var d) ? d.GetInt64() : 0,
                IconUrl = icon,
                Type = type
            });
        }
        return result;
    }

    public async Task<List<CommunityFile>> GetFilesAsync(CommunityItem item, string? gameVersion,
        string? loader, CancellationToken ct = default)
    {
        if (item.Source == "curseforge") return await GetCurseForgeFilesAsync(item, gameVersion, loader, ct)
            .ConfigureAwait(false);
        var url = $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(item.Id)}/version";
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(gameVersion))
            query.Add("game_versions=" + Uri.EscapeDataString($"[\"{gameVersion}\"]"));
        if (!string.IsNullOrWhiteSpace(loader))
            query.Add("loaders=" + Uri.EscapeDataString($"[\"{loader}\"]"));
        if (query.Count > 0) url += "?" + string.Join("&", query);
        using var doc = JsonDocument.Parse(await Client.GetStringAsync(url, ct).ConfigureAwait(false));
        var result = new List<CommunityFile>();
        foreach (var version in doc.RootElement.EnumerateArray())
        {
            var versionNumber = Get(version, "version_number");
            var gameVersions = new List<string>();
            if (version.TryGetProperty("game_versions", out var gv) && gv.ValueKind == JsonValueKind.Array)
                gameVersions.AddRange(gv.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != ""));
            var loaders = new List<string>();
            if (version.TryGetProperty("loaders", out var ld) && ld.ValueKind == JsonValueKind.Array)
                loaders.AddRange(ld.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != ""));
            if (!version.TryGetProperty("files", out var files)) continue;
            foreach (var file in files.EnumerateArray())
            {
                if (file.TryGetProperty("primary", out var primary) && !primary.GetBoolean()) continue;
                var fileUrl = Get(file, "url");
                if (string.IsNullOrWhiteSpace(fileUrl)) continue;
                result.Add(new CommunityFile
                {
                    Url = fileUrl, FileName = Get(file, "filename"), Version = versionNumber,
                    GameVersions = gameVersions, Loaders = loaders
                });
                break;
            }
        }
        return result;
    }

    private static async Task<List<CommunityFile>> GetCurseForgeFilesAsync(CommunityItem item, string? gameVersion,
        string? loader, CancellationToken ct)
    {
        var apiKey = App.State.Settings.CurseForgeApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("未设置 CurseForge API Key。");
        var url = $"https://api.curseforge.com/v1/mods/{item.Id}/files?pageSize=20";
        if (!string.IsNullOrWhiteSpace(gameVersion)) url += "&gameVersion=" + Uri.EscapeDataString(gameVersion);
        var loaderType = LoaderType(loader);
        if (loaderType > 0) url += "&modLoaderType=" + loaderType;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("x-api-key", apiKey);
        using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"CurseForge 请求失败：{(int)response.StatusCode}");
        using var doc = JsonDocument.Parse(body);
        var result = new List<CommunityFile>();
        if (doc.RootElement.TryGetProperty("data", out var data))
        {
            foreach (var file in data.EnumerateArray())
            {
                var fileName = Get(file, "fileName");
                var downloadUrl = Get(file, "downloadUrl");
                if (string.IsNullOrWhiteSpace(downloadUrl) && !string.IsNullOrWhiteSpace(fileName))
                {
                    if (file.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var fileId))
                        downloadUrl = $"https://mediafilez.forgecdn.net/files/{fileId / 1000}/{fileId % 1000}/{Uri.EscapeDataString(fileName)}";
                }
                var gameVersions = new List<string>();
                if (file.TryGetProperty("gameVersions", out var gv) && gv.ValueKind == JsonValueKind.Array)
                    gameVersions.AddRange(gv.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != ""));
                result.Add(new CommunityFile
                {
                    Url = downloadUrl, FileName = fileName, Version = Get(file, "displayName"),
                    GameVersions = gameVersions, Loaders = gameVersions
                        .Where(x => x is "Fabric" or "Forge" or "NeoForge" or "Quilt")
                        .Select(x => x.ToLowerInvariant()).ToList()
                });
            }
        }
        return result;
    }

    private static int LoaderType(string? loader) => loader?.ToLowerInvariant() switch
    {
        "forge" => 1,
        "fabric" => 4,
        "quilt" => 5,
        "neoforge" => 6,
        _ => 0
    };

    private static string Get(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
