using System.Net.Http;
using System.Collections.Concurrent;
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
    public List<string> Tags { get; init; } = new();
    public string Compatibility { get; init; } = "";
    public string PageUrl { get; init; } = "";
    public DateTime? Updated { get; init; }
    public string Meta => (Source == "curseforge" ? "CurseForge" : "Modrinth") + "  ·  " +
                          (Downloads >= 1_000_000 ? $"{Downloads / 1_000_000d:0.0}M" :
                           Downloads >= 1_000 ? $"{Downloads / 1_000d:0.0}K" : Downloads.ToString());
    public string UpdatedText => TimeText(Updated);
    public string SourceLabel => Source == "curseforge" ? "CurseForge" : "Modrinth";

    internal static string TimeText(DateTime? value)
    {
        if (value is null) return "";
        var delta = DateTime.UtcNow - value.Value.ToUniversalTime();
        if (delta.TotalMinutes < 60) return $"{Math.Max(1, (int)delta.TotalMinutes)} 分钟前";
        if (delta.TotalHours < 24) return $"{(int)delta.TotalHours} 小时前";
        if (delta.TotalDays < 30) return $"{(int)delta.TotalDays} 天前";
        if (delta.TotalDays < 365) return $"{(int)(delta.TotalDays / 30)} 个月前";
        return $"{(int)(delta.TotalDays / 365)} 年前";
    }
}

public sealed class CommunityDependency
{
    public string ProjectId { get; init; } = "";
    public string Name { get; set; } = "";
    public bool Required { get; init; } = true;
}

public sealed class CommunityFile
{
    public string Source { get; init; } = "";
    public string Url { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Version { get; init; } = "";
    public List<string> GameVersions { get; init; } = new();
    public List<string> Loaders { get; init; } = new();
    public List<CommunityDependency> Dependencies { get; init; } = new();
    public long Downloads { get; init; }
    public DateTime? Published { get; init; }
    public string ReleaseType { get; init; } = "release";
    public string Label => string.IsNullOrWhiteSpace(Version) ? FileName : $"{Version}  ·  {FileName}";
    public string GameText
    {
        get
        {
            var games = string.Join(", ", GameVersions.Take(5));
            var loaders = string.Join("/", Loaders.Select(x => x.Length <= 1 ? x : char.ToUpperInvariant(x[0]) + x[1..]));
            return string.Join("  ·  ", new[] { games, loaders }.Where(x => !string.IsNullOrWhiteSpace(x)));
        }
    }
    public string DependencyText => Dependencies.Count == 0 ? "无前置" : $"前置 {Dependencies.Count} 项";
    public string ReleaseBadge => ReleaseType switch
    {
        "beta" => "B",
        "alpha" => "A",
        _ => "R"
    };
    public string DownloadsText => Downloads >= 1_000_000 ? $"{Downloads / 1_000_000d:0.0}M"
        : Downloads >= 1_000 ? $"{Downloads / 1_000d:0.0}K" : Downloads.ToString();
    public string PublishedText => CommunityItem.TimeText(Published);
    public string LoaderText => string.Join("/", Loaders.Select(x =>
        x.Length <= 1 ? x : char.ToUpperInvariant(x[0]) + x[1..]));
}

public sealed class CommunityFileGroup : List<CommunityFile>
{
    public string Key { get; }
    public CommunityFileGroup(string key) => Key = key;
}

public sealed class CommunityService
{
    private static readonly HttpClient Client = HttpService.Client;
    private static readonly ConcurrentDictionary<string, string> ChosenQueries = new();

    public async Task<List<CommunityItem>> SearchAsync(string source, string type, string query,
        string? gameVersion, string? loader, int offset = 0, int limit = 50, CancellationToken ct = default,
        CommunitySearchOptions? options = null)
    {
        options ??= new CommunitySearchOptions();
        var plan = await CommunitySearchQuery.BuildAsync(query, options.FuzzySearch, options.ChineseToEnglish,
            CommunityTranslationService.TranslateAsync, ct).ConfigureAwait(false);
        if (plan.Candidates.Count <= 1)
            return await SearchCoreAsync(source, type, plan.Candidates.Count == 1 ? plan.Candidates[0] : "",
                gameVersion, loader, offset, limit, ct).ConfigureAwait(false);

        if (offset == 0 && plan.Note.Length > 0)
            Log.Info($"社区搜索：\"{plan.RawQuery}\" → 候选「{string.Join(" / ", plan.Candidates)}」（{plan.Note}）");

        var key = string.Join("|", source, type, gameVersion ?? "", loader ?? "",
            options.FuzzySearch ? "f1" : "f0", options.ChineseToEnglish ? "c1" : "c0", plan.RawQuery);
        if (offset > 0 && ChosenQueries.TryGetValue(key, out var chosen))
            return await SearchCoreAsync(source, type, chosen, gameVersion, loader, offset, limit, ct).ConfigureAwait(false);

        // 分页后续页若没有缓存（例如重启后），直接用主查询，避免逐页试探。
        if (offset > 0)
            return await SearchCoreAsync(source, type, plan.Candidates[0], gameVersion, loader, offset, limit, ct).ConfigureAwait(false);

        // 依次尝试改写后的候选：主查询（翻译 + 模糊纠正）无结果时回退原词 / 分词。
        for (var i = 0; i < plan.Candidates.Count; i++)
        {
            var candidate = plan.Candidates[i];
            var items = await SearchCoreAsync(source, type, candidate, gameVersion, loader, offset, limit, ct)
                .ConfigureAwait(false);
            if (items.Count > 0 || i == plan.Candidates.Count - 1)
            {
                if (ChosenQueries.Count > 128) ChosenQueries.Clear();
                ChosenQueries[key] = candidate;
                if (i > 0)
                    Log.Info($"社区搜索主查询无结果，已回退到候选「{candidate}」");
                return items;
            }
        }
        return new List<CommunityItem>();
    }

    private static Task<List<CommunityItem>> SearchCoreAsync(string source, string type, string query,
        string? gameVersion, string? loader, int offset, int limit, CancellationToken ct)
        => source == "curseforge"
            ? SearchCurseForgeAsync(type, query, gameVersion, loader, offset, limit, ct)
            : SearchModrinthAsync(type, query, gameVersion, loader, offset, limit, ct);

    private static bool IsMajorVersion(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Count(c => c == '.') == 1;

    private static bool MatchesMajor(IEnumerable<string> versions, string major)
        => versions.Any(x => x.Equals(major, StringComparison.OrdinalIgnoreCase) ||
                             x.StartsWith(major + ".", StringComparison.OrdinalIgnoreCase));

    private static async Task<List<CommunityItem>> SearchModrinthAsync(string type, string query,
        string? gameVersion, string? loader, int offset, int limit, CancellationToken ct)
    {
        var facet = new List<List<string>> { new() { "project_type:" + type } };
        var majorFilter = IsMajorVersion(gameVersion);
        if (!string.IsNullOrWhiteSpace(gameVersion) && !majorFilter) facet.Add(new() { "versions:" + gameVersion });
        if (!string.IsNullOrWhiteSpace(loader) && type is "mod" or "modpack")
            facet.Add(new() { "categories:" + loader });
        var url = $"https://api.modrinth.com/v2/search?limit={limit}&offset={offset}&query=" +
                  Uri.EscapeDataString(query ?? "") +
                  "&facets=" + Uri.EscapeDataString(JsonSerializer.Serialize(facet));
        using var doc = JsonDocument.Parse(await Client.GetStringAsync(url, ct).ConfigureAwait(false));
        var result = new List<CommunityItem>();
        if (!doc.RootElement.TryGetProperty("hits", out var hits)) return result;
        foreach (var hit in hits.EnumerateArray())
        {
            var categories = ReadStrings(hit, "display_categories");
            if (categories.Count == 0) categories = ReadStrings(hit, "categories");
            var loaders = categories.Where(IsLoader).Select(LoaderLabel).Distinct().ToList();
            var tags = categories.Where(x => !IsLoader(x)).Select(LocalizeTag)
                .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Take(6).ToList();
            var versions = ReadStrings(hit, "versions");
            if (majorFilter && !MatchesMajor(versions, gameVersion!)) continue;
            var slug = Get(hit, "slug");
            var modrinthType = type switch
            {
                "modpack" => "modpack",
                "resourcepack" => "resourcepack",
                "shader" => "shader",
                "datapack" => "datapack",
                _ => "mod"
            };
            result.Add(new CommunityItem
            {
                Source = "modrinth",
                Id = Get(hit, "project_id"),
                Name = Get(hit, "title"),
                Description = Get(hit, "description"),
                Author = Get(hit, "author"),
                Downloads = hit.TryGetProperty("downloads", out var d) ? d.GetInt64() : 0,
                IconUrl = Get(hit, "icon_url"),
                Type = type,
                Tags = tags,
                Compatibility = BuildCompatibility(loaders, versions),
                PageUrl = string.IsNullOrWhiteSpace(slug) ? "" : $"https://modrinth.com/{modrinthType}/{slug}",
                Updated = GetDate(hit, "date_modified")
            });
        }
        return result;
    }

    private static async Task<List<CommunityItem>> SearchCurseForgeAsync(string type, string query,
        string? gameVersion, string? loader, int offset, int limit, CancellationToken ct)
    {
        var apiKey = CurseForgeCredentials.ApiKey;
        var classId = type switch
        {
            "modpack" => 4471,
            "resourcepack" => 12,
            "shader" => 6552,
            "datapack" => 6945,
            _ => 6
        };
        var majorFilter = IsMajorVersion(gameVersion);
        var url = $"https://api.curseforge.com/v1/mods/search?gameId=432&classId={classId}&index={offset}&pageSize={Math.Min(limit, 50)}" +
                  "&searchFilter=" + Uri.EscapeDataString(query ?? "");
        if (!string.IsNullOrWhiteSpace(gameVersion) && !majorFilter)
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
            var tags = new List<string>();
            if (hit.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array)
            {
                foreach (var category in categories.EnumerateArray())
                {
                    var slug = Get(category, "slug");
                    var name = Get(category, "name");
                    var label = LocalizeTag(string.IsNullOrWhiteSpace(slug) ? name : slug);
                    if (!string.IsNullOrWhiteSpace(label)) tags.Add(label);
                }
            }
            var loaders = new List<string>();
            var versions = new List<string>();
            if (hit.TryGetProperty("latestFilesIndexes", out var indexes) &&
                indexes.ValueKind == JsonValueKind.Array)
            {
                foreach (var index in indexes.EnumerateArray())
                {
                    var loaderName = LoaderLabelFromCurse(GetInt(index, "modLoader"));
                    if (!string.IsNullOrWhiteSpace(loaderName) && !loaders.Contains(loaderName)) loaders.Add(loaderName);
                    var version = Get(index, "gameVersion");
                    if (!string.IsNullOrWhiteSpace(version) && !versions.Contains(version)) versions.Add(version);
                }
            }
            if (majorFilter && !MatchesMajor(versions, gameVersion!)) continue;
            var pageUrl = "";
            if (hit.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Object)
                pageUrl = Get(links, "websiteUrl");
            result.Add(new CommunityItem
            {
                Source = "curseforge",
                Id = hit.TryGetProperty("id", out var id) ? id.GetInt32().ToString() : "",
                Name = Get(hit, "name"),
                Description = Get(hit, "summary"),
                Author = author,
                Downloads = hit.TryGetProperty("downloadCount", out var d) ? d.GetInt64() : 0,
                IconUrl = icon,
                Type = type,
                Tags = tags.Distinct().Take(6).ToList(),
                Compatibility = BuildCompatibility(loaders, versions),
                PageUrl = pageUrl,
                Updated = GetDate(hit, "dateModified")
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
        var majorFilter = IsMajorVersion(gameVersion);
        if (!string.IsNullOrWhiteSpace(gameVersion) && !majorFilter)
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
            if (majorFilter && !MatchesMajor(gameVersions, gameVersion!)) continue;
            var loaders = new List<string>();
            if (version.TryGetProperty("loaders", out var ld) && ld.ValueKind == JsonValueKind.Array)
                loaders.AddRange(ld.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != ""));
            var dependencies = new List<CommunityDependency>();
            if (version.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Array)
            {
                foreach (var dep in deps.EnumerateArray())
                {
                    if (Get(dep, "dependency_type") != "required") continue;
                    var projectId = Get(dep, "project_id");
                    if (string.IsNullOrWhiteSpace(projectId)) continue;
                    dependencies.Add(new CommunityDependency { ProjectId = projectId });
                }
            }
            if (!version.TryGetProperty("files", out var files)) continue;
            foreach (var file in files.EnumerateArray())
            {
                if (file.TryGetProperty("primary", out var primary) && !primary.GetBoolean()) continue;
                var fileUrl = Get(file, "url");
                if (string.IsNullOrWhiteSpace(fileUrl)) continue;
                result.Add(new CommunityFile
                {
                    Source = "modrinth", Url = fileUrl, FileName = Get(file, "filename"), Version = versionNumber,
                    GameVersions = gameVersions, Loaders = loaders, Dependencies = dependencies,
                    Downloads = file.TryGetProperty("downloads", out var fd) ? fd.GetInt64() : 0,
                    Published = GetDate(version, "date_published"),
                    ReleaseType = Get(version, "version_type") is { Length: > 0 } vt ? vt : "release"
                });
                break;
            }
        }
        return result;
    }

    private static readonly Dictionary<string, string> DependencyNameCache = new();

    public async Task<List<CommunityDependency>> ResolveDependencyNamesAsync(CommunityFile file,
        CancellationToken ct = default)
    {
        var result = new List<CommunityDependency>();
        foreach (var dep in file.Dependencies.Where(x => x.Required))
        {
            var name = "";
            var key = file.Source + ":" + dep.ProjectId;
            lock (DependencyNameCache)
            {
                DependencyNameCache.TryGetValue(key, out name);
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                try
                {
                    if (file.Source == "curseforge")
                    {
                        var apiKey = CurseForgeCredentials.ApiKey;
                        {
                            using var request = new HttpRequestMessage(HttpMethod.Get,
                                $"https://api.curseforge.com/v1/mods/{dep.ProjectId}");
                            request.Headers.Add("x-api-key", apiKey);
                            using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
                            if (response.IsSuccessStatusCode)
                            {
                                using var doc = JsonDocument.Parse(
                                    await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                                if (doc.RootElement.TryGetProperty("data", out var data))
                                    name = Get(data, "name");
                            }
                        }
                    }
                    else
                    {
                        using var doc = JsonDocument.Parse(await Client.GetStringAsync(
                            $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(dep.ProjectId)}", ct)
                            .ConfigureAwait(false));
                        name = Get(doc.RootElement, "title");
                    }
                }
                catch { }
                if (string.IsNullOrWhiteSpace(name)) name = dep.ProjectId;
                lock (DependencyNameCache) DependencyNameCache[key] = name;
            }
            result.Add(new CommunityDependency { ProjectId = dep.ProjectId, Name = name });
        }
        return result;
    }

    private static async Task<List<CommunityFile>> GetCurseForgeFilesAsync(CommunityItem item, string? gameVersion,
        string? loader, CancellationToken ct)
    {
        var apiKey = CurseForgeCredentials.ApiKey;
        var majorFilter = IsMajorVersion(gameVersion);
        var loaderType = LoaderType(loader);
        var result = new List<CommunityFile>();
        var index = 0;
        while (true)
        {
            var url = $"https://api.curseforge.com/v1/mods/{item.Id}/files?pageSize=50&index={index}";
            if (!string.IsNullOrWhiteSpace(gameVersion) && !majorFilter)
                url += "&gameVersion=" + Uri.EscapeDataString(gameVersion);
            if (loaderType > 0) url += "&modLoaderType=" + loaderType;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("x-api-key", apiKey);
            using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"CurseForge 请求失败：{(int)response.StatusCode}");
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array) break;
            var count = data.GetArrayLength();
            if (count == 0) break;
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
                if (majorFilter && !MatchesMajor(gameVersions, gameVersion!)) continue;
                var dependencies = new List<CommunityDependency>();
                if (file.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Array)
                {
                    foreach (var dep in deps.EnumerateArray())
                    {
                        if (GetInt(dep, "relationType") != 3) continue;
                        var projectId = GetInt(dep, "modId").ToString();
                        if (projectId != "0") dependencies.Add(new CommunityDependency { ProjectId = projectId });
                    }
                }
                result.Add(new CommunityFile
                {
                    Source = "curseforge", Url = downloadUrl, FileName = fileName, Version = Get(file, "displayName"),
                    GameVersions = gameVersions, Loaders = gameVersions
                        .Where(x => x is "Fabric" or "Forge" or "NeoForge" or "Quilt")
                        .Select(x => x.ToLowerInvariant()).ToList(),
                    Dependencies = dependencies,
                    Downloads = file.TryGetProperty("downloadCount", out var fd) ? fd.GetInt64() : 0,
                    Published = GetDate(file, "fileDate"),
                    ReleaseType = GetInt(file, "releaseType") switch { 2 => "beta", 3 => "alpha", _ => "release" }
                });
            }
            if (count < 50) break;
            index += count;
            if (index > 2000) break;
        }
        return result;
    }

    private static List<string> ReadStrings(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
            return new List<string>();
        return value.EnumerateArray().Select(x => x.GetString() ?? "")
            .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
    }

    private static bool IsLoader(string value) => value.ToLowerInvariant() is
        "fabric" or "forge" or "neoforge" or "quilt";

    private static string LoaderLabel(string value) => value.ToLowerInvariant() switch
    {
        "fabric" => "Fabric",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        "quilt" => "Quilt",
        _ => value
    };

    private static string LoaderLabelFromCurse(int type) => type switch
    {
        1 => "Forge",
        4 => "Fabric",
        5 => "Quilt",
        6 => "NeoForge",
        _ => ""
    };

    private static string LocalizeTag(string value) => value.ToLowerInvariant() switch
    {
        "multiplayer" => "多人",
        "optimization" => "性能优化",
        "lightweight" => "轻量",
        "adventure" => "冒险",
        "magic" => "魔法",
        "technology" => "科技",
        "storage" => "存储",
        "worldgen" => "世界生成",
        "decoration" => "装饰",
        "library" => "库",
        "utility" => "实用",
        "equipment" => "装备",
        "mobs" => "生物",
        "food" => "食物",
        "game-mechanics" => "游戏机制",
        "transportation" => "交通",
        "cursed" => "邪门",
        "challenging" => "挑战",
        "quests" => "任务",
        "combat" => "战斗",
        "hardcore" => "硬核",
        "survival" => "生存",
        "datapack" => "数据包",
        "world" => "世界",
        "biomes" => "生物群系",
        "dimensions" => "维度",
        "structures" => "结构",
        "client" => "客户端",
        "server" => "服务端",
        _ => value
    };

    private static string BuildCompatibility(IEnumerable<string> loaders, IEnumerable<string> versions)
    {
        var loaderText = string.Join("/", loaders.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
        Version? min = null;
        foreach (var raw in versions)
        {
            var clean = raw.Split('-')[0];
            if (Version.TryParse(clean, out var parsed) && (min is null || parsed < min)) min = parsed;
        }
        var versionText = min is null ? "" : $"{min.Major}.{min.Minor}+";
        return string.Join(" ", new[] { loaderText, versionText }.Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    private static DateTime? GetDate(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.TryGetDateTime(out var date) ? date : null;

    private static int GetInt(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.TryGetInt32(out var number) ? number : 0;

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
