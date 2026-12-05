using System.IO.Compression;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>
/// 一条 Mod 依赖声明。<see cref="ModId"/> 是上游 Mod 的标识（不是文件名），
/// <see cref="Range"/> 是原始版本约束字符串（可能为空），<see cref="Required"/> 为 false 表示可选依赖。
/// </summary>
public sealed record ModDependency(string ModId, string Range, bool Required);

/// <summary>
/// 从一个 Mod jar 的元数据里读出来的信息。
/// 解析失败时 <see cref="Parsed"/> 为 false，此时 <see cref="ModId"/> 退化用文件名，依赖为空。
/// </summary>
public sealed record ModMetadata(
    string FilePath,
    string FileName,
    string ModId,
    string DisplayName,
    string Version,
    string Loader,
    bool Parsed,
    IReadOnlyList<ModDependency> Dependencies);

/// <summary>
/// 读取 Mod jar 内嵌的元数据（<c>fabric.mod.json</c> / <c>quilt.mod.json</c> /
/// <c>META-INF/mods.toml</c> / <c>META-INF/neoforge.mods.toml</c> / <c>mcmod.info</c>），
/// 用于在版本资源页展示依赖关系。
///
/// 只读 zip 目录里的几个小条目，不解压、不加载到游戏；纯 BCL 实现，不新增 NuGet 依赖。
/// </summary>
public static class ModMetadataReader
{
    /// <summary>加载器/平台自带的环境依赖，不参与"缺失依赖"判定。</summary>
    private static readonly HashSet<string> EnvironmentIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "minecraft", "java", "forge", "neoforge", "fabricloader", "fabric-loader",
        "quilt_loader", "quiltloader", "javafml", "lowcodefml", "mcp", "fabric_loader"
    };

    private static readonly Dictionary<string, (ModMetadata Meta, long Stamp, long Length)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ModDependency> FilterEnvironment(IEnumerable<ModDependency> dependencies)
        => dependencies.Where(x => !EnvironmentIds.Contains(x.ModId)).ToList();

    /// <summary>读取单个 jar 的元数据；结果按「路径 + 修改时间 + 大小」缓存。</summary>
    public static ModMetadata Read(string filePath)
    {
        FileInfo info;
        try { info = new FileInfo(filePath); }
        catch { return Unparsed(filePath); }
        if (!info.Exists) return Unparsed(filePath);

        var stamp = info.LastWriteTimeUtc.Ticks;
        lock (Cache)
        {
            if (Cache.TryGetValue(filePath, out var cached) && cached.Stamp == stamp && cached.Length == info.Length)
                return cached.Meta;
        }

        var meta = ReadCore(filePath);
        lock (Cache) Cache[filePath] = (meta, stamp, info.Length);
        return meta;
    }

    /// <summary>批量读取目录下的 jar（非递归），忽略无法读取的文件。</summary>
    public static IReadOnlyList<ModMetadata> ReadDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return Array.Empty<ModMetadata>();
        var result = new List<ModMetadata>();
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(directory, "*.jar"); }
        catch { return result; }

        foreach (var file in files.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            try { result.Add(Read(file)); }
            catch { }
        }
        return result;
    }

    private static ModMetadata ReadCore(string filePath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(filePath);

            // 少数打包工具写出的条目名用反斜杠（不符合 zip 规范），这里统一成 '/' 再匹配。
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
                entries[entry.FullName.Replace('\\', '/')] = entry;

            if (entries.TryGetValue("fabric.mod.json", out var fabric))
                return ParseFabric(filePath, ReadText(fabric));

            if (entries.TryGetValue("quilt.mod.json", out var quilt))
                return ParseQuilt(filePath, ReadText(quilt));

            foreach (var name in new[] { "META-INF/neoforge.mods.toml", "META-INF/mods.toml" })
            {
                if (entries.TryGetValue(name, out var toml))
                    return ParseForgeToml(filePath, ReadText(toml), name.Contains("neoforge", StringComparison.OrdinalIgnoreCase) ? "NeoForge" : "Forge");
            }

            if (entries.TryGetValue("mcmod.info", out var legacy))
                return ParseMcmodInfo(filePath, ReadText(legacy));
        }
        catch
        {
            // 损坏的 jar、非法 zip、编码错误：一律降级为"未识别"，不影响其它 Mod。
        }

        return Unparsed(filePath);
    }

    private static string ReadText(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string StripExtension(string path) => Path.GetFileNameWithoutExtension(path);

    private static ModMetadata Unparsed(string filePath)
        => new(filePath, Path.GetFileName(filePath), StripExtension(filePath), StripExtension(filePath), "", "未知", false,
            Array.Empty<ModDependency>());

    private static ModMetadata ParseFabric(string filePath, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var id = GetString(root, "id") ?? StripExtension(filePath);
        var name = GetString(root, "name") ?? id;
        var version = GetString(root, "version") ?? "";
        var dependencies = new List<ModDependency>();

        if (root.TryGetProperty("depends", out var depends) && depends.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in depends.EnumerateObject())
                dependencies.AddRange(ParseVersionValue(property.Name, property.Value));
        }
        // recommends / suggests 属于可选依赖，一并展示但不参与硬性判定。
        if (root.TryGetProperty("recommends", out var recommends) && recommends.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in recommends.EnumerateObject())
                dependencies.AddRange(ParseVersionValue(property.Name, property.Value).Select(x => x with { Required = false }));
        }

        return new ModMetadata(filePath, Path.GetFileName(filePath), id, name, version, "Fabric", true, dependencies);
    }

    private static IEnumerable<ModDependency> ParseVersionValue(string modId, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                yield return new ModDependency(modId, value.GetString() ?? "", true);
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                        yield return new ModDependency(modId, item.GetString() ?? "", true);
                }
                break;
            default:
                yield return new ModDependency(modId, "", true);
                break;
        }
    }

    private static ModMetadata ParseQuilt(string filePath, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("quilt_loader", out var loader) || loader.ValueKind != JsonValueKind.Object)
            return Unparsed(filePath);

        var id = GetString(loader, "id") ?? StripExtension(filePath);
        var version = GetString(loader, "version") ?? "";
        var name = id;
        if (loader.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
            name = GetString(metadata, "name") ?? id;

        var dependencies = new List<ModDependency>();
        if (loader.TryGetProperty("depends", out var depends) && depends.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in depends.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var depId = GetString(item, "id");
                if (string.IsNullOrWhiteSpace(depId)) continue;
                // 带 unless 的依赖表示"除非另一个 Mod 存在"，按可选处理。
                var optional = item.TryGetProperty("unless", out _);
                var range = item.TryGetProperty("versions", out var versions)
                    ? versions.ValueKind == JsonValueKind.String ? versions.GetString() ?? "" : versions.ToString()
                    : "";
                dependencies.Add(new ModDependency(depId, range, !optional));
            }
        }

        return new ModMetadata(filePath, Path.GetFileName(filePath), id, name, version, "Quilt", true, dependencies);
    }

    /// <summary>
    /// Forge / NeoForge 的 TOML 只做行扫描，不引入 TOML 依赖：
    /// 我们只需要 <c>[[mods]]</c> 里的 modId/displayName/version，
    /// 以及 <c>[[dependencies.*]]</c> 里的 modId/mandatory/versionRange。
    /// </summary>
    private static ModMetadata ParseForgeToml(string filePath, string toml, string loader)
    {
        string? id = null, displayName = null, version = null;
        var dependencies = new List<ModDependency>();
        var section = "";

        foreach (var raw in toml.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            if (line.StartsWith("[[", StringComparison.Ordinal))
            {
                var end = line.IndexOf("]]", StringComparison.Ordinal);
                section = end > 2 ? line[2..end].Trim() : "";
                continue;
            }

            var split = line.IndexOf('=');
            if (split <= 0) continue;
            var key = line[..split].Trim();
            var value = Unquote(line[(split + 1)..].Trim());

            if (section.Equals("mods", StringComparison.OrdinalIgnoreCase))
            {
                id ??= key switch { "modId" => value, _ => null };
                displayName ??= key switch { "displayName" => value, _ => null };
                version ??= key switch { "version" => value, _ => null };
            }
            else if (section.StartsWith("dependencies", StringComparison.OrdinalIgnoreCase))
            {
                if (key.Equals("modId", StringComparison.OrdinalIgnoreCase))
                {
                    dependencies.Add(new ModDependency(value, "", true));
                }
                else if (key.Equals("mandatory", StringComparison.OrdinalIgnoreCase) && dependencies.Count > 0)
                {
                    var required = !value.Equals("false", StringComparison.OrdinalIgnoreCase);
                    dependencies[^1] = dependencies[^1] with { Required = required };
                }
                else if (key.Equals("versionRange", StringComparison.OrdinalIgnoreCase) && dependencies.Count > 0)
                {
                    dependencies[^1] = dependencies[^1] with { Range = value };
                }
            }
        }

        if (string.IsNullOrWhiteSpace(id)) return Unparsed(filePath);
        return new ModMetadata(filePath, Path.GetFileName(filePath), id!, displayName ?? id!, version ?? "", loader, true, dependencies);
    }

    /// <summary>1.12 及更早的 Forge 使用 mcmod.info（JSON 数组或带 modList 的对象）。</summary>
    private static ModMetadata ParseMcmodInfo(string filePath, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("modList", out var list))
                root = list;
            if (root.ValueKind != JsonValueKind.Array) return Unparsed(filePath);

            var first = root.EnumerateArray().FirstOrDefault();
            if (first.ValueKind != JsonValueKind.Object) return Unparsed(filePath);

            var id = GetString(first, "modid") ?? StripExtension(filePath);
            var name = GetString(first, "name") ?? id;
            var version = GetString(first, "version") ?? "";
            var dependencies = new List<ModDependency>();

            if (first.TryGetProperty("requiredMods", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in required.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var text = item.GetString() ?? "";
                    var at = text.IndexOf('@');
                    dependencies.Add(at > 0
                        ? new ModDependency(text[..at], text[(at + 1)..], true)
                        : new ModDependency(text, "", true));
                }
            }

            return new ModMetadata(filePath, Path.GetFileName(filePath), id, name, version, "Forge (legacy)", true, dependencies);
        }
        catch
        {
            return Unparsed(filePath);
        }
    }

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>去掉 TOML 值两侧的引号与行尾注释。</summary>
    private static string Unquote(string value)
    {
        var hash = value.IndexOf('#');
        if (hash >= 0) value = value[..hash].Trim();
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            value = value[1..^1];
        return value.Trim();
    }
}
