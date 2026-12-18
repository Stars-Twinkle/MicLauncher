using MicLauncher.Models;

namespace MicLauncher.Services;

/// <summary>内置的推荐服务器目录（不写入用户配置）。</summary>
public static class ServerCatalog
{
    public const string GorabbitId = "gorabbit";

    public static IReadOnlyList<GameServer> Recommended { get; } = BuildRecommended();

    private static IReadOnlyList<GameServer> BuildRecommended() => new[]
    {
        new GameServer
        {
            Id = GorabbitId,
            Name = "Gorabbit开放共享服务器",
            Note = "Gorabbit 开放共享服集群（主群兼讨论群）。群昵称请改为 MC 用户名！本服务器为 Java 群组服，请玩家按需连接通道。",
            IsRecommended = true,
            Addresses = new List<ServerAddress>
            {
                new() { Label = "南方移动通道", Host = "frp-tip.com", Port = 46810, ExplicitPort = true },
                new() { Label = "北方移动通道", Host = "ada4e161d491.ofalias.net", Port = 58840, ExplicitPort = true },
                new() { Label = "南方电信通道", Host = "058244d315b9.ofalias.org", Port = 54088, ExplicitPort = true },
                new() { Label = "北方电信通道", Host = "07f4acdef99b.ofalias.net", Port = 58840, ExplicitPort = true },
                new() { Label = "南方联通通道", Host = "16b507f9a0e8.ofalias.net", Port = 54088, ExplicitPort = true },
                new() { Label = "北方联通通道", Host = "frp-act.com", Port = 34567, ExplicitPort = true },
                new() { Label = "备用", Host = "43.143.183.202", Port = 43210, ExplicitPort = true },
                new() { Label = "次备用", Host = "ip.lhdyx.top", Port = 43210, ExplicitPort = true },
            }
        }
    };
}