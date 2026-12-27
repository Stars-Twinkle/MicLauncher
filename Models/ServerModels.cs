using System.Text.Json.Serialization;

namespace MicLauncher.Models;

/// <summary>服务器的一条线路（一个地址）。一个服务器可以有多个地址 / 线路。</summary>
public sealed class ServerAddress
{
    /// <summary>线路名称，如「南方移动通道」「备用」。可为空。</summary>
    public string Label { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 25565;
    /// <summary>输入时是否显式写了端口。没写时连接串不带端口，让游戏走默认端口 / SRV 解析。</summary>
    public bool ExplicitPort { get; set; }

    public string DisplayAddress => ExplicitPort ? $"{Host}:{Port}" : Host;
    public string ConnectAddress => DisplayAddress;
    public string DisplayLabel => string.IsNullOrWhiteSpace(Label) ? DisplayAddress : Label;

    /// <summary>解析 "host" / "host:port"，容忍前后空格和 minecraft:// 前缀。</summary>
    public static bool TryParse(string text, out ServerAddress address)
    {
        address = new ServerAddress();
        var s = (text ?? "").Trim();
        if (s.StartsWith("minecraft://", StringComparison.OrdinalIgnoreCase)) s = s["minecraft://".Length..];
        s = s.Trim().TrimEnd('/');
        if (s.Length == 0) return false;

        var host = s;
        var port = 25565;
        var explicitPort = false;
        var firstColon = s.IndexOf(':');
        var lastColon = s.LastIndexOf(':');
        if (firstColon > 0 && firstColon == lastColon)
        {
            var portText = s[(lastColon + 1)..];
            if (!int.TryParse(portText, out var parsed) || parsed < 1 || parsed > 65535) return false;
            host = s[..lastColon];
            port = parsed;
            explicitPort = true;
        }
        host = host.Trim();
        if (host.Length == 0 || host.Any(char.IsWhiteSpace)) return false;
        address = new ServerAddress { Host = host, Port = port, ExplicitPort = explicitPort };
        return true;
    }
}

/// <summary>一个多人游戏服务器（可包含多条线路）。</summary>
public sealed class GameServer
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>是否为我们内置的推荐服务器（推荐服务器不写入用户配置）。</summary>
    public bool IsRecommended { get; set; }
    public List<ServerAddress> Addresses { get; set; } = new();
    /// <summary>服务器小图标（推荐服务器目录下发；供推荐服务器栏的服务器徽章展示）。</summary>
    public string IconUrl { get; set; } = "";
    /// <summary>推荐服务器当前已激活并关联账号的服主（无绑定服主时为空）。</summary>
    public string OwnerMicid { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public string OwnerAvatarUrl { get; set; } = "";
    public string OwnerIconUrl { get; set; } = "";
    [JsonIgnore] public bool HasOwner => !string.IsNullOrWhiteSpace(OwnerName);
}

/// <summary>最近游玩过的服务器（主页展示 + 「上次连接通道」）。</summary>
public sealed class RecentServer
{
    public string ServerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ConnectAddress { get; set; } = "";
    public string AddressLabel { get; set; } = "";
    public DateTime LastPlayed { get; set; }
}
