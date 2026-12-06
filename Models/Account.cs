using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml.Media;

namespace MicLauncher.Models;

public enum AccountKind
{
    Microsoft,
    Offline
}

public sealed class Account : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public AccountKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string Uuid { get; set; } = "";
    public string ClientId { get; set; } = "";

    /// <summary>
    /// Xbox 用户 ID（XUID）。1.20.5+ 的启动参数 <c>--xuid</c> 需要它，
    /// 缺失时服务端会认为客户端未完成正版身份校验（例如 SkinsRestorer 判定为"盗版启动器"）。
    /// </summary>
    public string Xuid { get; set; } = "";
    public long ExpiresAt { get; set; }
    public string SkinUrl { get; set; } = "";
    public string SkinPath { get; set; } = "";
    public bool SkinSlim { get; set; }
    public string ProtectedAccessToken { get; set; } = "";
    public string ProtectedRefreshToken { get; set; } = "";
    public string? LastError { get; set; }

    private ImageSource? _avatar;
    [JsonIgnore]
    public ImageSource? Avatar
    {
        get => _avatar;
        set { _avatar = value; OnPropertyChanged(); }
    }

    [JsonIgnore]
    public bool IsMicrosoft => Kind == AccountKind.Microsoft;

    [JsonIgnore]
    public string KindName => Kind == AccountKind.Microsoft ? "Microsoft 账户" : "离线账户";

    [JsonIgnore]
    public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : Name[..1].ToUpperInvariant();

    [JsonIgnore]
    public string UuidDashed
    {
        get
        {
            if (Uuid.Length != 32) return Uuid;
            return $"{Uuid[..8]}-{Uuid[8..12]}-{Uuid[12..16]}-{Uuid[16..20]}-{Uuid[20..]}";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void NotifyAvatar() => OnPropertyChanged(nameof(Avatar));
}
