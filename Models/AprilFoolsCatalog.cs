using System.Text.Json;

namespace MicLauncher.Models;

/// <summary>
/// Minecraft's version manifest has no "April Fools" flag. Known joke builds
/// are kept in a list, and an external data/aprils.json can add new ones without
/// rebuilding the launcher.
/// </summary>
public static class AprilFoolsCatalog
{
    private static readonly HashSet<string> BuiltIn = new(StringComparer.OrdinalIgnoreCase)
    {
        "2.0", "15w14a", "1.RV-Pre1", "3D Shareware v1.34", "20w14infinite",
        "22w13oneblockatatime", "23w13a_or_b", "24w14potato", "25w14craftmine", "26w14a"
    };

    private static readonly object Gate = new();
    private static HashSet<string>? _ids;

    public static bool Contains(string id)
    {
        EnsureLoaded();
        var lower = id.ToLowerInvariant();
        if (_ids!.Contains(lower)) return true;
        return lower.Contains("april", StringComparison.Ordinal) ||
               lower.Contains("potato", StringComparison.Ordinal) ||
               lower.Contains("oneblock", StringComparison.Ordinal) ||
               lower.Contains("infinite", StringComparison.Ordinal) ||
               lower.Contains("craftmine", StringComparison.Ordinal) ||
               lower.Contains("shareware", StringComparison.Ordinal) ||
               lower.Contains("rv-pre", StringComparison.Ordinal);
    }

    private static void EnsureLoaded()
    {
        if (_ids is not null) return;
        lock (Gate)
        {
            if (_ids is not null) return;
            var ids = new HashSet<string>(BuiltIn, StringComparer.OrdinalIgnoreCase);
            foreach (var path in CandidateFiles())
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in root.EnumerateArray())
                            if (item.GetString() is { Length: > 0 } value) ids.Add(value.Trim());
                    }
                    else if (root.TryGetProperty("versions", out var versions) &&
                             versions.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in versions.EnumerateArray())
                            if (item.GetString() is { Length: > 0 } value) ids.Add(value.Trim());
                    }
                }
                catch
                {
                    // A malformed external list must not break version loading.
                }
            }
            _ids = ids;
            TryWriteTemplate();
        }
    }

    private static IEnumerable<string> CandidateFiles()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "aprils.json");
        yield return Path.Combine(AppContext.BaseDirectory, "data", "aprils.json");
    }

    private static void TryWriteTemplate()
    {
        try
        {
            var data = Path.Combine(AppContext.BaseDirectory, "data");
            Directory.CreateDirectory(data);
            var path = Path.Combine(data, "aprils.json");
            if (File.Exists(path)) return;
            var json = JsonSerializer.Serialize(new
            {
                note = "添加新的愚人节版本 ID，无需重新编译启动器。",
                versions = BuiltIn.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
        }
        catch
        {
            // Installed under Program Files, or read-only media: built-ins still work.
        }
    }
}
