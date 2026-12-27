namespace MicLauncher.Services;

/// <summary>搜索结果中的一首歌曲（字段已归一化，兼容云端搜索的 ar/artists、al/album、dt/duration 两套命名）。</summary>
public sealed class NetEaseTrack
{
    public long Id { get; init; }

    public string Name { get; init; } = "";

    /// <summary>多位歌手以 “ / ” 连接；接口未给出歌手时为“未知歌手”。</summary>
    public string Artists { get; init; } = "";

    public string Album { get; init; } = "";

    /// <summary>封面地址，已尽量转为 https；没有封面时为空字符串。</summary>
    public string CoverUrl { get; init; } = "";

    /// <summary>时长（毫秒）。</summary>
    public long DurationMs { get; init; }
}

/// <summary>一次播放地址查询的结果。</summary>
public sealed class NetEasePlayUrl
{
    /// <summary>可播放地址；没有可用地址时为空字符串（不抛异常，由 Message 说明原因）。</summary>
    public string Url { get; init; } = "";

    /// <summary>接口实际返回的音质等级，如 exhigh / higher / standard。</summary>
    public string Level { get; init; } = "";

    /// <summary>是否为试听片段（接口的 freeTrialInfo 非空）。</summary>
    public bool Trial { get; init; }

    /// <summary>面向用户的提示；可完整播放时为空字符串。</summary>
    public string Message { get; init; } = "";
}

/// <summary>二维码登录会话：Key 用于轮询，Url 是编码成二维码的内容。</summary>
public sealed class NetEaseQrLogin
{
    public string Key { get; init; } = "";

    /// <summary>形如 https://music.163.com/login?codekey=KEY，请把它编码成二维码供手机扫码。</summary>
    public string Url { get; init; } = "";
}

/// <summary>二维码轮询一次的结果；800/801/802/803 都属正常业务状态，不会抛异常。</summary>
public sealed class NetEaseQrPollResult
{
    /// <summary>800 已过期 / 801 等待扫码 / 802 已扫码待确认 / 803 登录成功。</summary>
    public int Code { get; init; }

    public string Message { get; init; } = "";

    /// <summary>803 时服务端可能返回的昵称。</summary>
    public string? Nickname { get; init; }

    public NetEaseQrState State => (NetEaseQrState)Code;
}

public enum NetEaseQrState
{
    Expired = 800,
    WaitingForScan = 801,
    WaitingForConfirm = 802,
    Succeeded = 803,
}

public sealed class NetEaseAccount
{
    public long UserId { get; init; }

    public string Nickname { get; init; } = "";

    public string AvatarUrl { get; init; } = "";
}

/// <summary>
/// 可选音质，与 EAPI 的 level 参数一一对应：
/// standard / higher / exhigh / lossless / hires / jyeffect / sky / jymaster。
/// 无参的 GetPlayUrlAsync 只会自动尝试 exhigh → higher → standard。
/// </summary>
public enum NetEaseQuality
{
    Standard,
    Higher,
    ExHigh,
    Lossless,
    HiRes,
    JyeEffect,
    Sky,
    JYMaster,
}

internal static class NetEaseQualityExtensions
{
    public static string ToApiValue(this NetEaseQuality quality) => quality switch
    {
        NetEaseQuality.Standard => "standard",
        NetEaseQuality.Higher => "higher",
        NetEaseQuality.ExHigh => "exhigh",
        NetEaseQuality.Lossless => "lossless",
        NetEaseQuality.HiRes => "hires",
        NetEaseQuality.JyeEffect => "jyeffect",
        NetEaseQuality.Sky => "sky",
        NetEaseQuality.JYMaster => "jymaster",
        _ => throw new ArgumentOutOfRangeException(nameof(quality), quality, "未知的音质等级。"),
    };
}
