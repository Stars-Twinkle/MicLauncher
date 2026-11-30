using System.Text.Json;
using System.Text.Json.Serialization;

namespace MicLauncher.Models;

public sealed class VersionManifest
{
    [JsonPropertyName("latest")] public LatestVersions Latest { get; set; } = new();
    [JsonPropertyName("versions")] public List<VersionSummary> Versions { get; set; } = new();
}

public sealed class LatestVersions
{
    [JsonPropertyName("release")] public string Release { get; set; } = "";
    [JsonPropertyName("snapshot")] public string Snapshot { get; set; } = "";
}

public sealed class ModpackIndex
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("versionId")] public string VersionId { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("dependencies")] public Dictionary<string, string> Dependencies { get; set; } = new();
    [JsonPropertyName("files")] public List<ModpackFile> Files { get; set; } = new();
}

public sealed class ModpackFile
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("downloads")] public List<string> Downloads { get; set; } = new();
    [JsonPropertyName("fileSize")] public long FileSize { get; set; }
    [JsonPropertyName("env")] public Dictionary<string, string>? Env { get; set; }
}

public sealed class LoaderVersionInfo
{
    public string Version { get; init; } = "";
    public string Label { get; init; } = "";
    public bool Stable { get; init; }
}

public sealed class VersionSummary
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "release";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("time")] public DateTime Time { get; set; }
    [JsonPropertyName("releaseTime")] public DateTime ReleaseTime { get; set; }
    [JsonPropertyName("sha1")] public string Sha1 { get; set; } = "";
    [JsonPropertyName("complianceLevel")] public int ComplianceLevel { get; set; }

    [JsonIgnore]
    public bool IsAprilFools
    {
        get
        {
            var id = Id.ToLowerInvariant();
            if (id is "2.0" or "15w14a" or "1.rv-pre1" or "3d shareware v1.34" or
                "20w14infinite" or "22w13oneblockatatime" or "23w13a_or_b" or
                "24w14potato" or "25w14craftmine" or "26w14a")
                return true;
            // Do not treat every version released on April 1 as a joke version:
            // normal snapshots and patch releases can also ship on that date.
            return id.Contains("april", StringComparison.Ordinal) ||
                   id.Contains("potato", StringComparison.Ordinal) ||
                   id.Contains("oneblock", StringComparison.Ordinal) ||
                   id.Contains("infinite", StringComparison.Ordinal) ||
                   id.Contains("craftmine", StringComparison.Ordinal) ||
                   id.Contains("shareware", StringComparison.Ordinal) ||
                   id.Contains("rv-pre", StringComparison.Ordinal);
        }
    }

    [JsonIgnore] public string TypeName => IsAprilFools
        ? "愚人节"
        : Type switch
        {
            "snapshot" => "快照",
            "old_beta" => "Beta",
            "old_alpha" => "Alpha",
            _ => "正式版"
        };
}

public sealed class VersionDetail
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "release";
    [JsonPropertyName("mainClass")] public string MainClass { get; set; } = "";
    [JsonPropertyName("inheritsFrom")] public string? InheritsFrom { get; set; }
    [JsonPropertyName("assets")] public string? Assets { get; set; }
    [JsonPropertyName("assetIndex")] public AssetIndexInfo? AssetIndex { get; set; }
    [JsonPropertyName("downloads")] public VersionDownloads? Downloads { get; set; }
    [JsonPropertyName("javaVersion")] public JavaVersionInfo? JavaVersion { get; set; }
    [JsonPropertyName("libraries")] public List<Library> Libraries { get; set; } = new();
    [JsonPropertyName("arguments")] public VersionArguments? Arguments { get; set; }
    [JsonPropertyName("minecraftArguments")] public string? MinecraftArguments { get; set; }
    [JsonPropertyName("logging")] public LoggingInfo? Logging { get; set; }
    [JsonPropertyName("releaseTime")] public DateTime ReleaseTime { get; set; }
    [JsonPropertyName("time")] public DateTime Time { get; set; }
    [JsonPropertyName("complianceLevel")] public int ComplianceLevel { get; set; }
    [JsonPropertyName("minimumLauncherVersion")] public int MinimumLauncherVersion { get; set; }
}

public sealed class AssetIndexInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("sha1")] public string Sha1 { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("totalSize")] public long TotalSize { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";
}

public sealed class VersionDownloads
{
    [JsonPropertyName("client")] public DownloadInfo? Client { get; set; }
    [JsonPropertyName("server")] public DownloadInfo? Server { get; set; }
}

public sealed class DownloadInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("sha1")] public string Sha1 { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("path")] public string? Path { get; set; }
}

public sealed class JavaVersionInfo
{
    [JsonPropertyName("component")] public string Component { get; set; } = "";
    [JsonPropertyName("majorVersion")] public int MajorVersion { get; set; } = 8;
}

public sealed class VersionArguments
{
    [JsonPropertyName("game")] public List<VersionArgument> Game { get; set; } = new();
    [JsonPropertyName("jvm")] public List<VersionArgument> Jvm { get; set; } = new();
}

[JsonConverter(typeof(VersionArgumentConverter))]
public sealed class VersionArgument
{
    public List<Rule> Rules { get; set; } = new();
    public List<string> Values { get; set; } = new();
}

public sealed class Rule
{
    [JsonPropertyName("action")] public string Action { get; set; } = "allow";
    [JsonPropertyName("os")] public OsRule? Os { get; set; }
    [JsonPropertyName("features")] public Dictionary<string, bool>? Features { get; set; }
}

public sealed class OsRule
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("arch")] public string? Arch { get; set; }
}

public sealed class Library
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("downloads")] public LibraryDownloads? Downloads { get; set; }
    [JsonPropertyName("natives")] public Dictionary<string, string>? Natives { get; set; }
    [JsonPropertyName("rules")] public List<Rule> Rules { get; set; } = new();
    [JsonPropertyName("extract")] public ExtractRule? Extract { get; set; }

    [JsonIgnore]
    public string MavenPath => NameToPath(Name);

    public static string NameToPath(string name)
    {
        // group:artifact:version[:classifier][@ext]
        var extension = "jar";
        var at = name.IndexOf('@');
        if (at >= 0)
        {
            extension = name[(at + 1)..];
            name = name[..at];
        }

        var parts = name.Split(':');
        if (parts.Length < 3) return name.Replace(':', '/') + "." + extension;
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? "-" + parts[3] : "";
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.{extension}";
    }

    [JsonIgnore]
    public string ArtifactId
    {
        get
        {
            var parts = Name.Split(':');
            return parts.Length >= 2 ? parts[0] + ":" + parts[1] : Name;
        }
    }

    /// <summary>
    /// Inheritance merge key. Classifier must be part of the key: newer manifests
    /// list the main jar and each native classifier as separate libraries, and
    /// collapsing them would remove the main classes from the classpath.
    /// </summary>
    [JsonIgnore]
    public string MergeKey
    {
        get
        {
            var name = Name;
            var at = name.IndexOf('@');
            if (at >= 0) name = name[..at];
            var parts = name.Split(':');
            var group = parts.Length > 0 ? parts[0] : name;
            var artifact = parts.Length > 1 ? parts[1] : "";
            var classifier = parts.Length > 3 ? parts[3] : "";
            return $"{group}:{artifact}:{classifier}";
        }
    }
}

public sealed class LibraryDownloads
{
    [JsonPropertyName("artifact")] public DownloadInfo? Artifact { get; set; }
    [JsonPropertyName("classifiers")] public Dictionary<string, DownloadInfo>? Classifiers { get; set; }
}

public sealed class ExtractRule
{
    [JsonPropertyName("exclude")] public List<string> Exclude { get; set; } = new();
}

public sealed class LoggingInfo
{
    [JsonPropertyName("client")] public LoggingClient? Client { get; set; }
}

public sealed class LoggingClient
{
    [JsonPropertyName("argument")] public string Argument { get; set; } = "";
    [JsonPropertyName("file")] public DownloadInfo? File { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "";
}

public sealed class AssetIndex
{
    [JsonPropertyName("objects")] public Dictionary<string, AssetObject> Objects { get; set; } = new();
}

public sealed class AssetObject
{
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
}

public sealed class VersionArgumentConverter : JsonConverter<VersionArgument>
{
    public override VersionArgument Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var result = new VersionArgument();
        if (doc.RootElement.ValueKind == JsonValueKind.String)
        {
            result.Values.Add(doc.RootElement.GetString() ?? "");
            return result;
        }

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return result;

        if (doc.RootElement.TryGetProperty("rules", out var rules))
            result.Rules = JsonSerializer.Deserialize<List<Rule>>(rules.GetRawText(), options) ?? new List<Rule>();

        if (doc.RootElement.TryGetProperty("value", out var value))
        {
            if (value.ValueKind == JsonValueKind.String)
                result.Values.Add(value.GetString() ?? "");
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String)
                        result.Values.Add(item.GetString() ?? "");
        }

        return result;
    }

    public override void Write(Utf8JsonWriter writer, VersionArgument value, JsonSerializerOptions options)
        => throw new NotSupportedException();
}
