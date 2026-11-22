using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MicLauncher.Models;
using Windows.Storage.Streams;

namespace MicLauncher.Services;

public sealed class SkinService
{
    private readonly string _cacheDir = Path.Combine(ConfigService.CacheDirectory, "skins");

    public async Task<bool> LoadAvatarAsync(Account account)
    {
        try
        {
            var bytes = await GetSkinBytesAsync(account);
            if (bytes is not null)
            {
                var face = BuildFace(bytes);
                if (face is not null)
                {
                    // BitmapImage must be created on the UI thread; keep all
                    // continuations on the caller's UI context.
                    account.Avatar = await CreateBitmapImageAsync(face);
                    return true;
                }
            }

            account.Avatar = await CreateBitmapImageAsync(BuildDefaultFace(account.Name));
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn("加载皮肤头像失败", ex);
            try { account.Avatar = await CreateBitmapImageAsync(BuildDefaultFace(account.Name)); }
            catch { }
            return false;
        }
    }

    public async Task<bool> RefreshAvatarAsync(Account account)
    {
        try
        {
            var file = Path.Combine(_cacheDir, account.Id + ".png");
            if (File.Exists(file)) File.Delete(file);
        }
        catch { }
        return await LoadAvatarAsync(account);
    }

    private async Task<byte[]?> GetSkinBytesAsync(Account account)
    {
        // Offline accounts can use a local PNG without touching the network.
        if (!account.IsMicrosoft && !string.IsNullOrWhiteSpace(account.SkinPath) &&
            File.Exists(account.SkinPath))
            return await File.ReadAllBytesAsync(account.SkinPath);

        if (!account.IsMicrosoft || string.IsNullOrWhiteSpace(account.SkinUrl)) return null;

        Directory.CreateDirectory(_cacheDir);
        var file = Path.Combine(_cacheDir, account.Id + ".png");
        if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(1))
            return await File.ReadAllBytesAsync(file);

        try
        {
            var bytes = await HttpService.Client.GetByteArrayAsync(account.SkinUrl);
            await File.WriteAllBytesAsync(file, bytes);
            return bytes;
        }
        catch
        {
            return File.Exists(file) ? await File.ReadAllBytesAsync(file) : null;
        }
    }

    private static byte[]? BuildFace(byte[] skinBytes)
    {
        try
        {
            using var input = new MemoryStream(skinBytes);
            using var skin = new Bitmap(input);
            if (skin.Width < 64 || skin.Height < 32) return null;

            using var face = new Bitmap(8, 8, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(face))
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(skin, new Rectangle(0, 0, 8, 8), new Rectangle(8, 8, 8, 8), GraphicsUnit.Pixel);
                using var hat = new Bitmap(8, 8, PixelFormat.Format32bppArgb);
                using (var hg = Graphics.FromImage(hat))
                {
                    hg.InterpolationMode = InterpolationMode.NearestNeighbor;
                    hg.PixelOffsetMode = PixelOffsetMode.Half;
                    hg.DrawImage(skin, new Rectangle(0, 0, 8, 8), new Rectangle(40, 8, 8, 8), GraphicsUnit.Pixel);
                }

                g.DrawImageUnscaled(hat, 0, 0);
            }

            using var scaled = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(face, new Rectangle(0, 0, 64, 64));
            }

            using var output = new MemoryStream();
            scaled.Save(output, ImageFormat.Png);
            return output.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static byte[] BuildDefaultFace(string name)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(name.ToLowerInvariant()));
        var palettes = new[]
        {
            (Color.FromArgb(238, 205, 172), Color.FromArgb(58, 40, 30)),
            (Color.FromArgb(224, 177, 131), Color.FromArgb(94, 54, 30)),
            (Color.FromArgb(245, 214, 184), Color.FromArgb(28, 24, 22)),
            (Color.FromArgb(193, 143, 105), Color.FromArgb(35, 28, 26)),
            (Color.FromArgb(215, 169, 126), Color.FromArgb(127, 84, 42))
        };
        var (skinColor, hairColor) = palettes[hash[0] % palettes.Length];
        var eyeColor = new[] { Color.FromArgb(58, 124, 170), Color.FromArgb(74, 139, 78), Color.FromArgb(92, 73, 51) }
            [hash[1] % 3];

        using var bmp = new Bitmap(8, 8, PixelFormat.Format32bppArgb);
        for (var y = 0; y < 8; y++)
        for (var x = 0; x < 8; x++)
        {
            var f = x is 0 or 7 ? 0.88f : 1f;
            bmp.SetPixel(x, y, Color.FromArgb((int)(skinColor.R * f), (int)(skinColor.G * f), (int)(skinColor.B * f)));
        }

        for (var x = 0; x < 8; x++)
        {
            bmp.SetPixel(x, 0, hairColor);
            if (x < 2 || x > 5) bmp.SetPixel(x, 1, hairColor);
        }

        bmp.SetPixel(1, 1, hairColor);
        bmp.SetPixel(6, 1, hairColor);
        bmp.SetPixel(0, 2, hairColor);
        bmp.SetPixel(7, 2, hairColor);
        bmp.SetPixel(2, 3, Color.White);
        bmp.SetPixel(5, 3, Color.White);
        bmp.SetPixel(2, 4, eyeColor);
        bmp.SetPixel(5, 4, eyeColor);
        bmp.SetPixel(3, 4, Color.FromArgb(37, 31, 28));
        bmp.SetPixel(4, 4, Color.FromArgb(37, 31, 28));
        bmp.SetPixel(4, 5, Color.FromArgb((int)(skinColor.R * 0.8), (int)(skinColor.G * 0.8), (int)(skinColor.B * 0.8)));
        bmp.SetPixel(3, 6, Color.FromArgb(130, 76, 66));
        bmp.SetPixel(4, 6, Color.FromArgb(130, 76, 66));

        using var scaled = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(bmp, new Rectangle(0, 0, 64, 64));
        }

        using var output = new MemoryStream();
        scaled.Save(output, ImageFormat.Png);
        return output.ToArray();
    }

    private static async Task<ImageSource> CreateBitmapImageAsync(byte[] png)
    {
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(png);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        var image = new BitmapImage { DecodePixelWidth = 64, DecodePixelHeight = 64 };
        await image.SetSourceAsync(stream);
        return image;
    }
}
