using System.Text.Json.Serialization;

namespace MicLauncher.Models;

public sealed class InstalledVersion
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Type { get; set; } = "release";
    public string Loader { get; set; } = "原版";
    public string VersionJson { get; set; } = "";
    public string VersionJar { get; set; } = "";
    public string InheritsFrom { get; set; } = "";
    public DateTime? ReleaseTime { get; set; }
    public long SizeBytes { get; set; }
    public bool IsValid { get; set; } = true;
    public string? Error { get; set; }

    [JsonIgnore]
    public bool IsModded => !string.Equals(Loader, "原版", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string TypeName => Type switch
    {
        "snapshot" => "快照",
        "old_beta" => "Beta",
        "old_alpha" => "Alpha",
        _ => "正式版"
    };

    [JsonIgnore]
    public string Subtitle => IsModded ? $"{Loader} · {InheritsFrom}" : TypeName;
}
