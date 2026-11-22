using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicLauncher.Models;

namespace MicLauncher.Services;

/// <summary>
/// Reimplements PCL's built-in offline skin mechanism:
/// build a resource pack that replaces the default player textures and enable it
/// in options.txt. No mods are required.
/// </summary>
public static class OfflineSkinService
{
    private const string PackFileName = "MicLauncher Skin.zip";
    private static readonly string[] ModernSkinNames =
    {
        "alex", "ari", "efe", "kai", "makena", "noor", "steve", "sunny", "zuri"
    };

    public static bool HasCustomSkin(Account account)
        => !account.IsMicrosoft && !string.IsNullOrWhiteSpace(account.SkinPath) && File.Exists(account.SkinPath);

    /// <summary>
    /// Builds/enables the pack and returns the UUID to use for this launch.
    /// PCL changes the last five UUID hex digits so the client picks the matching
    /// Steve/Alex default model. The stored account UUID is intentionally unchanged.
    /// </summary>
    public static async Task<string> PrepareAsync(InstalledVersion version, Account account, string gameDirectory)
    {
        var uuid = (account.Uuid ?? "").Replace("-", "").ToLowerInvariant();
        if (uuid.Length != 32) uuid = new string('0', 32);
        if (!HasCustomSkin(account))
        {
            await RemoveAsync(gameDirectory);
            return uuid;
        }

        var skin = await LoadSkinPngAsync(account.SkinPath);
        if (skin is null) return uuid;

        var (major, minor) = ParseVersion(version.Id);
        var packFormat = GetPackFormat(major, minor);
        var newType = major >= 13 || major < 6;
        var resPackDir = Path.Combine(gameDirectory, "resourcepacks");
        Directory.CreateDirectory(resPackDir);
        var packPath = Path.Combine(resPackDir, PackFileName);

        var meta = JsonSerializer.Serialize(new
        {
            pack = new
            {
                pack_format = packFormat,
                supported_formats = new { min_inclusive = 1, max_inclusive = 999 },
                description = "MicLauncher 离线皮肤"
            }
        });

        try
        {
            if (File.Exists(packPath)) File.Delete(packPath);
            using var zip = ZipFile.Open(packPath, ZipArchiveMode.Create);
            WriteEntry(zip, "pack.mcmeta", Encoding.UTF8.GetBytes(meta));
            var logo = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
            if (File.Exists(logo)) WriteEntry(zip, "pack.png", await File.ReadAllBytesAsync(logo));

            // Old path: 1.6 - 1.19.2.
            WriteEntry(zip, "assets/minecraft/textures/entity/steve.png", skin);
            WriteEntry(zip, "assets/minecraft/textures/entity/alex.png", skin);

            // 1.19.3+ splits every default profile into wide/slim textures.
            foreach (var name in ModernSkinNames)
            {
                WriteEntry(zip, $"assets/minecraft/textures/entity/player/wide/{name}.png", skin);
                WriteEntry(zip, $"assets/minecraft/textures/entity/player/slim/{name}.png", skin);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("构建离线皮肤资源包失败", ex);
            return uuid;
        }

        EnablePack(gameDirectory, PackFileName, newType);
        return AdjustUuidForModel(uuid, account.SkinSlim);
    }

    public static Task RemoveAsync(string gameDirectory)
    {
        try
        {
            var path = Path.Combine(gameDirectory, "resourcepacks", PackFileName);
            if (File.Exists(path)) File.Delete(path);
            DisablePack(gameDirectory, PackFileName);
        }
        catch (Exception ex)
        {
            Log.Warn("清理离线皮肤资源包失败", ex);
        }
        return Task.CompletedTask;
    }

    private static async Task<byte[]?> LoadSkinPngAsync(string path)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(path);
            using var input = new MemoryStream(bytes);
            using var image = new System.Drawing.Bitmap(input);
            if (image.Width != 64 || (image.Height != 64 && image.Height != 32)) return null;

            if (image.Height == 64) return bytes;
            using var output = new System.Drawing.Bitmap(64, 64);
            using (var g = System.Drawing.Graphics.FromImage(output))
                g.DrawImage(image, 0, 0);
            using var png = new MemoryStream();
            output.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            return png.ToArray();
        }
        catch (Exception ex)
        {
            Log.Warn($"读取离线皮肤失败：{path}", ex);
            return null;
        }
    }

    private static void WriteEntry(ZipArchive zip, string path, byte[] bytes)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static void EnablePack(string gameDirectory, string packName, bool newType)
    {
        var path = Path.Combine(gameDirectory, "options.txt");
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
        var entry = newType ? "file/" + packName : packName;
        var index = lines.FindIndex(x => x.StartsWith("resourcePacks:", StringComparison.Ordinal));
        List<string> packs;
        if (index >= 0)
            packs = ParsePacks(lines[index]["resourcePacks:".Length..]);
        else
        {
            packs = new List<string>();
            index = lines.Count;
            lines.Add("");
        }

        packs.RemoveAll(x => x.EndsWith(PackFileName, StringComparison.OrdinalIgnoreCase) ||
                             x.EndsWith("PCL2 Skin.zip", StringComparison.OrdinalIgnoreCase));
        if (!packs.Contains("vanilla", StringComparer.OrdinalIgnoreCase)) packs.Insert(0, "vanilla");
        packs.Add(entry);
        lines[index] = "resourcePacks:" + JsonSerializer.Serialize(packs);
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
    }

    private static void DisablePack(string gameDirectory, string packName)
    {
        var path = Path.Combine(gameDirectory, "options.txt");
        if (!File.Exists(path)) return;
        var lines = File.ReadAllLines(path).ToList();
        var index = lines.FindIndex(x => x.StartsWith("resourcePacks:", StringComparison.Ordinal));
        if (index < 0) return;
        var packs = ParsePacks(lines[index]["resourcePacks:".Length..]);
        var changed = packs.RemoveAll(x => x.EndsWith(packName, StringComparison.OrdinalIgnoreCase) ||
                                          x.EndsWith("PCL2 Skin.zip", StringComparison.OrdinalIgnoreCase));
        if (changed == 0) return;
        lines[index] = "resourcePacks:" + JsonSerializer.Serialize(packs);
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
    }

    private static List<string> ParsePacks(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static string AdjustUuidForModel(string uuid, bool slim)
    {
        var wantAlex = slim;
        for (var i = 0; i < 0x10000; i++)
        {
            if (IsAlex(uuid) == wantAlex) return uuid;
            var suffix = (Convert.ToInt32(uuid[^5..], 16) + 1) & 0xFFFFF;
            uuid = uuid[..27] + suffix.ToString("x5");
        }
        return uuid;
    }

    // PCL's McSkinSex: XOR of the four hex digits at positions 7, 15, 23, 31.
    private static bool IsAlex(string uuid)
        => ((Hex(uuid[7]) ^ Hex(uuid[15]) ^ Hex(uuid[23]) ^ Hex(uuid[31])) & 1) == 1;

    private static int Hex(char c)
        => c >= '0' && c <= '9' ? c - '0' : char.ToLowerInvariant(c) - 'a' + 10;

    private static (int Major, int Minor) ParseVersion(string id)
    {
        var match = Regex.Match(id, @"^(\d+)\.(\d+)");
        return match.Success
            ? (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value))
            : (0, 0);
    }

    private static int GetPackFormat(int major, int minor)
    {
        return (major, minor) switch
        {
            (0, _) => 1,
            (26, _) => 65,
            (21, <= 1) => 34,
            (21, <= 3) => 42,
            (21, 4) => 46,
            (21, 5) => 55,
            (21, 6) => 63,
            (21, 7) => 64,
            (21, _) => 65,
            (20, <= 1) => 15,
            (20, _) => 17,
            (19, <= 3) => 9,
            (19, _) => 12,
            (18, <= 2) => 8,
            (18, _) => 9,
            (17, _) => 7,
            (16, _) => 6,
            (15, _) => 5,
            (13, _) or (14, _) => 4,
            (11, _) or (12, _) => 3,
            (9, _) or (10, _) => 2,
            (6, _) or (7, _) or (8, _) => 1,
            _ => 17
        };
    }
}
