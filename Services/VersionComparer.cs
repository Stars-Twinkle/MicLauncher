namespace MicLauncher.Services;

/// <summary>
/// 轻量 SemVer 比较：支持 1.0.17 / 1.1.0-beta / 1.1.0-beta.1 / 1.1.0-rc.1 / 1.1.0+build，也接受空格写法 "1.1.0 Beta"（等价于 1.1.0-beta）。
/// 规则：数字核心逐段比较；核心相同则「无预发布标识 &gt; 有预发布标识」（1.1.0 &gt; 1.1.0-beta）；
/// 预发布标识按 . 分段，数字段按数值比较，数字段 &lt; 字母段，字母段按序数比较。
/// </summary>
internal static class VersionComparer
{
    public static bool IsNewer(string? remote, string? local) => Compare(remote, local) > 0;

    public static int Compare(string? a, string? b)
    {
        var (coreA, preA) = Parse(a);
        var (coreB, preB) = Parse(b);
        for (var i = 0; i < 4; i++)
        {
            var x = i < coreA.Length ? coreA[i] : 0;
            var y = i < coreB.Length ? coreB[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        if (preA.Length == 0 && preB.Length == 0) return 0;
        if (preA.Length == 0) return 1;
        if (preB.Length == 0) return -1;
        var n = Math.Max(preA.Length, preB.Length);
        for (var i = 0; i < n; i++)
        {
            if (i >= preA.Length) return -1;
            if (i >= preB.Length) return 1;
            var pa = preA[i];
            var pb = preB[i];
            var na = int.TryParse(pa, out var ia);
            var nb = int.TryParse(pb, out var ib);
            int cmp;
            if (na && nb) cmp = ia.CompareTo(ib);
            else if (na) cmp = -1;
            else if (nb) cmp = 1;
            else cmp = string.Compare(pa, pb, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    private static (int[] Core, string[] Pre) Parse(string? v)
    {
        var s = (v ?? "").Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        // 预发布标识分隔符：'-'（1.1.0-beta）或空格（1.1.0 Beta，官网后台里可以这样写版本号）。
        var sep = s.IndexOf('-');
        if (sep < 0) sep = s.IndexOf(' ');
        var coreText = sep >= 0 ? s[..sep] : s;
        var preText = sep >= 0 ? s[(sep + 1)..].Trim() : "";
        var core = coreText.Trim().Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var pre = preText.Length == 0 ? Array.Empty<string>() : preText.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (core, pre);
    }
}