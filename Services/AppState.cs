using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using MicLauncher.Models;

namespace MicLauncher.Services;

public sealed class AppState : INotifyPropertyChanged
{
    public ConfigService Config { get; } = new();
    public MicrosoftAuthService Auth { get; } = new();
    public VersionService Versions { get; private set; } = null!;
    public JavaService Java { get; } = new();
    public LaunchService Launcher { get; private set; } = null!;
    public SkinService Skins { get; } = new();

    /// <summary>MicLauncher 账号（auth.miclauncher.cn）登录服务（不经过浏览器）。</summary>
    public MiclauncherAuthService MlAuth { get; }

    /// <summary>服务器公告、协议更新与同意状态回传（需已登录）。</summary>
    public NoticeService Notices { get; }

    public AppState()
    {
        MlAuth = new MiclauncherAuthService(this);
        Notices = new NoticeService(this);
    }

    /// <summary>下载 / 安装 / 启动任务列表，绑定在「下载游戏」页。</summary>
    public TaskCenter Tasks { get; } = new();

    /// <summary>检查更新与下载安装包。</summary>
    public UpdateService Updates { get; private set; } = null!;

    public AppSettings Settings => Config.Settings;
    public ObservableCollection<Account> Accounts { get; } = new();
    public ObservableCollection<InstalledVersion> InstalledVersions { get; } = new();

    private Account? _selectedAccount;
    public Account? SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            if (ReferenceEquals(_selectedAccount, value)) return;
            _selectedAccount = value;
            Settings.SelectedAccountId = value?.Id ?? "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(AccountDisplayName));
            OnPropertyChanged(nameof(AccountKindName));
            OnPropertyChanged(nameof(HasAccount));
            Config.Save();
        }
    }

    private InstalledVersion? _selectedVersion;
    public InstalledVersion? SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (ReferenceEquals(_selectedVersion, value)) return;
            _selectedVersion = value;
            Settings.SelectedVersionId = value?.Id ?? "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedVersionName));
            OnPropertyChanged(nameof(LaunchButtonText));
            Config.Save();
        }
    }

    private JavaInfo? _currentJava;
    public JavaInfo? CurrentJava
    {
        get => _currentJava;
        set
        {
            _currentJava = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(JavaStatus));
            OnPropertyChanged(nameof(HasJava));
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set { _isBusy = value; OnPropertyChanged(); }
    }

    private string _busyText = "";
    public string BusyText
    {
        get => _busyText;
        set { _busyText = value; OnPropertyChanged(); }
    }

    public bool HasAccount => SelectedAccount is not null;
    public bool HasJava => CurrentJava is not null;
    public string AccountDisplayName => SelectedAccount?.Name ?? "未登录";
    public string AccountKindName => SelectedAccount?.KindName ?? "点击此处登录账户";
    public string SelectedVersionName => SelectedVersion?.DisplayName ?? "尚未安装游戏";
    public string LaunchButtonText => SelectedVersion is null ? "下载游戏" : "启动游戏";

    public string JavaStatus => CurrentJava is null
        ? "未检测到 Java"
        : $"{CurrentJava.Display}";

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? AccountsChanged;
    public event EventHandler? VersionsChanged;

    /// <summary>MicLauncher 账户登录态 / 资料变化（登录、退出、资料更新、会话失效）。</summary>
    public event EventHandler? MiclauncherAuthChanged;

    /// <summary>通知界面刷新 MicLauncher 账户信息（可能来自后台线程，订阅方自行切回 UI 线程）。</summary>
    public void NotifyMiclauncherAuthChanged() => MiclauncherAuthChanged?.Invoke(this, EventArgs.Empty);

    public async Task InitializeAsync()
    {
        Config.Load();
        Versions = new VersionService(Config, Java);
        Launcher = new LaunchService(Config, Versions, Java, Auth);
        Updates = new UpdateService(Config, this);

        Accounts.Clear();
        foreach (var account in Settings.Accounts)
            Accounts.Add(account);

        SelectedAccount = Accounts.FirstOrDefault(x => x.Id == Settings.SelectedAccountId)
                          ?? Accounts.FirstOrDefault();

        await Task.WhenAll(RefreshVersionsAsync(), ScanJavaAsync(), LoadAvatarsAsync()).ConfigureAwait(true);
    }

    public async Task LoadAvatarsAsync()
    {
        foreach (var account in Accounts.ToList())
        {
            try { await Skins.LoadAvatarAsync(account).ConfigureAwait(true); }
            catch (Exception ex) { Log.Warn("头像加载失败", ex); }
        }
    }

    private Task? _versionScan;

    /// <summary>
    /// 重新扫描已安装版本。
    ///
    /// 两个刻意的设计：
    /// 1. 并发去重——每个页面出现时都会调用它，快速连点导航会叠加多次全量扫描，
    ///    这里复用进行中的那次。
    /// 2. 扫描（含逐版本目录递归统计大小）整体放到线程池，避免阻塞 UI 线程，
    ///    否则连点页面会表现为整个界面卡住。
    ///
    /// <paramref name="force"/> 为 true 时**不复用**进行中的扫描：先等它结束，
    /// 再重新扫一次。用于「用户可能在资源管理器里手动删过版本目录」的场景，
    /// 否则刚删完立刻刷新会拿到删除之前的旧结果。
    /// </summary>
    public async Task RefreshVersionsAsync(bool force = false)
    {
        if (!force && _versionScan is { IsCompleted: false })
        {
            await _versionScan.ConfigureAwait(true);
            return;
        }

        if (force && _versionScan is { IsCompleted: false })
        {
            try { await _versionScan.ConfigureAwait(true); } catch { }
        }

        _versionScan = RefreshVersionsCoreAsync();
        await _versionScan.ConfigureAwait(true);
    }

    private async Task RefreshVersionsCoreAsync()
    {
        try
        {
            var versions = await Task.Run(() => Versions.ScanInstalledAsync()).ConfigureAwait(true);
            InstalledVersions.Clear();
            foreach (var version in versions) InstalledVersions.Add(version);
            var wanted = InstalledVersions.FirstOrDefault(x => x.Id == Settings.SelectedVersionId);
            SelectedVersion = wanted ?? InstalledVersions.FirstOrDefault();
            VersionsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.Warn("扫描已安装版本失败", ex);
        }
    }

    public async Task ScanJavaAsync()
    {
        try
        {
            var list = await Java.ScanAsync(Settings.JavaPath, Settings.GameDirectory).ConfigureAwait(true);
            CurrentJava = list.OrderByDescending(x => x.Major).FirstOrDefault();
        }
        catch (Exception ex)
        {
            Log.Warn("扫描 Java 失败", ex);
            CurrentJava = null;
        }
    }

    public Account AddOrUpdateMicrosoftAccount(MicrosoftAuthResult result)
    {
        var existing = Accounts.FirstOrDefault(x =>
            x.Kind == AccountKind.Microsoft && x.Uuid.Equals(result.Uuid, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new Account { Id = Guid.NewGuid().ToString("N"), Kind = AccountKind.Microsoft };
            Accounts.Add(existing);
        }

        existing.Name = result.Name;
        existing.Uuid = result.Uuid;
        existing.SkinUrl = result.SkinUrl;
        existing.ExpiresAt = result.ExpiresAt;
        existing.ClientId = result.ClientId;
        if (!string.IsNullOrWhiteSpace(result.Xuid)) existing.Xuid = result.Xuid;
        existing.ProtectedAccessToken = SecretProtector.Protect(result.AccessToken);
        existing.ProtectedRefreshToken = SecretProtector.Protect(result.RefreshToken);
        existing.LastError = null;
        SelectedAccount = existing;
        SyncAccountsToSettings();
        Config.Save();
        AccountsChanged?.Invoke(this, EventArgs.Empty);
        _ = LoadAvatarSafeAsync(existing);
        return existing;
    }

    public Account AddOfflineAccount(string name)
    {
        name = name.Trim();
        if (name.Length < 3 || name.Length > 16)
            throw new InvalidOperationException("玩家名称长度需要在 3 到 16 个字符之间。");
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_]+$"))
            throw new InvalidOperationException("玩家名称只能包含英文字母、数字与下划线。");
        if (Accounts.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                              && x.Kind == AccountKind.Offline))
            throw new InvalidOperationException("已经存在同名的离线账户。");

        var uuid = OfflineUuid(name);
        var account = new Account
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = AccountKind.Offline,
            Name = name,
            Uuid = uuid,
            LastError = null
        };
        Accounts.Add(account);
        SelectedAccount = account;
        SyncAccountsToSettings();
        Config.Save();
        AccountsChanged?.Invoke(this, EventArgs.Empty);
        _ = LoadAvatarSafeAsync(account);
        return account;
    }

    public void RemoveAccount(Account account)
    {
        Accounts.Remove(account);
        if (ReferenceEquals(SelectedAccount, account))
            SelectedAccount = Accounts.FirstOrDefault();
        SyncAccountsToSettings();
        Config.Save();
        AccountsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SyncAccountsToSettings()
    {
        Settings.Accounts = Accounts.ToList();
        Settings.SelectedAccountId = SelectedAccount?.Id ?? "";
    }

    public void MarkPlayed(InstalledVersion version)
    {
        Settings.LastPlayed[version.Id] = DateTime.UtcNow;
        SelectedVersion = version;
        Config.Save();
    }

    /// <summary>记录最近游玩的服务器（含通道），供主页展示与「上次连接通道」。</summary>
    public void MarkServerPlayed(GameServer server, ServerAddress address)
    {
        var list = Settings.RecentServers;
        list.RemoveAll(x => string.Equals(x.ServerId, server.Id, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, new RecentServer
        {
            ServerId = server.Id,
            Name = server.Name,
            ConnectAddress = address.DisplayAddress,
            AddressLabel = address.DisplayLabel,
            LastPlayed = DateTime.UtcNow
        });
        if (list.Count > 20) list.RemoveRange(20, list.Count - 20);
        Config.Save();
    }

    private async Task LoadAvatarSafeAsync(Account account)
    {
        try { await Skins.LoadAvatarAsync(account).ConfigureAwait(true); }
        catch { }
    }

    private static string OfflineUuid(string name)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
