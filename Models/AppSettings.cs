namespace MicLauncher.Models;

public sealed class AppSettings
{
    public string GameDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

    public bool GameDirectoryConfigured { get; set; }
    public string JavaPath { get; set; } = "";
    public int MemoryMb { get; set; } = 4096;
    public int DownloadThreads { get; set; } = 12;
    public string DownloadSource { get; set; } = "Official";

    /// <summary>更新源：Official（官网，默认）/ GitHub（官方）/ Mirror（镜像前缀）。</summary>
    public string UpdateSource { get; set; } = "Official";

    /// <summary>镜像前缀，形如 https://gh-proxy.com/，仅在 UpdateSource=Mirror 时使用。</summary>
    public string UpdateMirror { get; set; } = "https://gh-proxy.com/";

    /// <summary>
    /// 更新通道：Latest（正式版，默认）/ Beta（官网 = Public Beta 公开测试版；GitHub / 镜像 = 预发布版 Pre-release）。
    /// </summary>
    public string UpdateChannel { get; set; } = "Latest";
    /// <summary>启动时自动检查更新并弹窗（默认开）；可选下载并安装、跳过该版本、暂不安装。</summary>
    public bool AutoCheckUpdates { get; set; } = true;
    /// <summary>启动后显示服务器公告与协议更新（默认开）；协议更新拒绝会退出 MicLauncher 账号登录。</summary>
    public bool ShowServerNotices { get; set; } = true;
    /// <summary>自动更新中用户选择“跳过该版本”的版本号；仅跳过该版本，出现更新版本时仍会提示。</summary>
    public string SkippedUpdateVersion { get; set; } = "";
    public string MsaClientId { get; set; } = "";
    public string MsaProfile { get; set; } = "mic";
    /// <summary>
    /// 主题色选择：DPAPI 加密后的选项 key（仅已激活用户可用；旧明文字段 Accent 已废弃，不再读取）。
    /// 自定义调色板的名称/色值不在客户端代码里，需用有效许可证哈希解密服务端下发的加密主题包。
    /// </summary>
    public string AccentProtected { get; set; } = "";

    /// <summary>服务端下发的加密主题包缓存（AES-256-GCM；离开有效许可证哈希无法解密）。</summary>
    public string ThemeVaultCache { get; set; } = "";

    /// <summary>自定义外观（色盘强调色 + 背景图）的加密包缓存：AES-256-GCM，密钥由有效许可证哈希派生；离开许可证无法解密。</summary>
    public string AppearanceVaultCache { get; set; } = "";
    public string JvmArguments { get; set; } = "";
    public bool HideAfterLaunch { get; set; } = true;
    /// <summary>启动游戏后拉起 WinUI 原生悬浮面板；关闭/隐藏面板不会停止其中的网易云音乐播放。</summary>
    public bool OverlayEnabled { get; set; } = true;
    public bool ShowSnapshots { get; set; } = false;
    /// <summary>社区搜索：拼写纠错 / 前缀补全等模糊匹配（默认开）。</summary>
    public bool CommunityFuzzySearch { get; set; } = true;
    /// <summary>社区搜索：中文关键词自动翻译成英文再搜（默认开）。</summary>
    public bool CommunityChineseToEnglish { get; set; } = true;
    public string SelectedAccountId { get; set; } = "";
    public string SelectedVersionId { get; set; } = "";

    /// <summary>MicLauncher 账号（auth.miclauncher.cn）登录邮箱。</summary>
    public string MiclauncherEmail { get; set; } = "";

    /// <summary>MicLauncher 账号登录会话 cookie（DPAPI 加密后的 ml_sess 值，不是明文）。</summary>
    public string MiclauncherSession { get; set; } = "";

    /// <summary>本机安装实例 ID（激活码一码一机用；首次激活时生成并保存）。</summary>
    public string LicenseDeviceId { get; set; } = "";

    /// <summary>MicLauncher 账号昵称（缓存自 auth API，可为空）。</summary>
    public string MiclauncherDisplayName { get; set; } = "";

    /// <summary>MicLauncher 账号头像地址（缓存自 auth API，可为空）。</summary>
    public string MiclauncherAvatarUrl { get; set; } = "";

    /// <summary>已绑定的 Microsoft 账号（身份来自 Microsoft OAuth id_token：oid / name / email；只绑定微软账号，不涉及游戏档案）。</summary>
    public string MiclauncherMsOid { get; set; } = "";
    public string MiclauncherMsName { get; set; } = "";
    public string MiclauncherMsEmail { get; set; } = "";
    public Dictionary<string, DateTime> LastPlayed { get; set; } = new();
    public List<Account> Accounts { get; set; } = new();

    /// <summary>用户自己添加的多人游戏服务器（推荐服务器由 ServerCatalog 提供，不写进配置）。</summary>
    public List<GameServer> Servers { get; set; } = new();

    /// <summary>最近游玩的服务器（最近在前）：主页展示与「上次连接通道」。</summary>
    public List<RecentServer> RecentServers { get; set; } = new();

    public List<string> FavoriteVersions { get; set; } = new();
    public Dictionary<string, List<string>> VersionResources { get; set; } = new();
    public string Language { get; set; } = "zh-CN";
}
