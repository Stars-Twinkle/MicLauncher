namespace MicLauncher.Services;

/// <summary>
/// 内置的 Minecraft 正式版版本表（新 → 旧，随版本清单更新）。
/// 网络清单和本地缓存都不可用时，服务器版本候选仍可把「A ~ B」区间展开为全部正式版，
/// 而不是只列出正则抓到的首尾两个版本号。
/// </summary>
public static class MinecraftVersionCatalog
{
    public static readonly IReadOnlyList<string> Releases = new[]
    {
        "26.4.1", "26.4", "26.3", "26.2", "26.1.2", "26.1.1", "26.1",
        "1.21.11", "1.21.10", "1.21.9", "1.21.8", "1.21.7", "1.21.6", "1.21.5", "1.21.4", "1.21.3", "1.21.2", "1.21.1", "1.21",
        "1.20.6", "1.20.5", "1.20.4", "1.20.3", "1.20.2", "1.20.1", "1.20",
        "1.19.4", "1.19.3", "1.19.2", "1.19.1", "1.19",
        "1.18.2", "1.18.1", "1.18",
        "1.17.1", "1.17",
        "1.16.5", "1.16.4", "1.16.3", "1.16.2", "1.16.1", "1.16",
        "1.15.2", "1.15.1", "1.15",
        "1.14.4", "1.14.3", "1.14.2", "1.14.1", "1.14",
        "1.13.2", "1.13.1", "1.13",
        "1.12.2", "1.12.1", "1.12",
        "1.11.2", "1.11.1", "1.11",
        "1.10.2", "1.10.1", "1.10",
        "1.9.4", "1.9.3", "1.9.2", "1.9.1", "1.9",
        "1.8.9", "1.8.8", "1.8.7", "1.8.6", "1.8.5", "1.8.4", "1.8.3", "1.8.2", "1.8.1", "1.8",
        "1.7.10", "1.7.9", "1.7.8", "1.7.7", "1.7.6", "1.7.5", "1.7.4", "1.7.3", "1.7.2",
        "1.6.4", "1.6.2", "1.6.1",
        "1.5.2", "1.5.1",
        "1.4.7", "1.4.6", "1.4.5", "1.4.4", "1.4.2",
        "1.3.2", "1.3.1",
        "1.2.5", "1.2.4", "1.2.3", "1.2.2", "1.2.1",
        "1.1", "1.0"
    };

    private static int IndexOf(string id)
    {
        for (var i = 0; i < Releases.Count; i++)
            if (Releases[i].Equals(id, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>
    /// 把正则抓到的版本号（通常只有区间首尾）按内置正式版表展开为区间。
    /// 至少命中两个版本才展开，结果按新 → 旧排列；表里没有的端点保留在末尾。
    /// </summary>
    public static List<string> ExpandRange(IEnumerable<string> matched)
    {
        var list = matched.Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count < 2) return list;
        var idx = list.Select(IndexOf).Where(i => i >= 0).ToList();
        if (idx.Count < 2) return list;
        var lo = idx.Min();
        var hi = idx.Max();
        var range = Releases.Skip(lo).Take(hi - lo + 1).ToList();
        foreach (var id in list)
            if (!range.Contains(id, StringComparer.OrdinalIgnoreCase)) range.Add(id);
        return range;
    }
}
