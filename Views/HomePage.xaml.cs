using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MicLauncher.Models;
using MicLauncher.Services;

namespace MicLauncher.Views;

public sealed partial class HomePage : UserControl, IRefreshablePage
{
    private readonly AppState _state = App.State;
    private readonly MainWindow _shell = App.Shell!;
    private bool _launching;

    public HomePage()
    {
        InitializeComponent();
    }

    public async Task OnShownAsync()
    {
        Refresh();
        if (_state.Settings.RecentServers is { Count: > 0 })
        {
            // 主页的「最近游玩的服务器」需要知道推荐服务器目录（来自官网 API），进服时也要用它。
            await ServerCatalog.RefreshAsync();
            Refresh();
        }
    }

    private void Refresh()
    {
        var account = _state.SelectedAccount;
        var version = _state.SelectedVersion;
        var java = _state.CurrentJava;

        WelcomeSubtitle.Text = account is null
            ? "登录账户，准备开始新的冒险吧。"
            : $"欢迎回来，{account.Name}。你的方块世界已经准备就绪。";
        HeroTitle.Text = version is null ? "世界，从第一个方块开始。" : "世界，就在下一次点击之后。";
        HeroSubtitle.Text = account is null
            ? (version is null
                ? "先下载一个游戏版本，再登录账户即可开始。"
                : "还没有登录账户。添加 Microsoft 账户或离线账户后即可启动。")
            : (version is null
                ? $"已登录 {account.Name}。选择一个 Minecraft 版本，开启新的旅程。"
                : $"{version.Subtitle} 已就绪，使用 {account.KindName} 启动。");

        LaunchText.Text = version is null ? "下载游戏" : "启动游戏";
        LaunchIcon.Glyph = version is null ? "\uE896" : "\uE768";
        LaunchButton.IsEnabled = !_launching;
        SwitchVersionButton.Visibility = _state.InstalledVersions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SwitchVersionText.Text = version?.DisplayName ?? "选择版本";
        HeroVersionBig.Text = version?.Id ?? "—";

        var ready = account is not null && version is not null && java is not null;
        ReadyText.Text = ready ? "准备就绪" : "需要设置";
        ReadyDot.Fill = new SolidColorBrush(ready ? ColorHelper.FromArgb(255, 0x7A, 0xD9, 0x8B)
            : ColorHelper.FromArgb(255, 0xF2, 0xC9, 0x4C));

        QuickAccountName.Text = account?.Name ?? "未登录";
        QuickAccountSub.Text = account is null ? "点击登录 Microsoft 账户" : account.KindName;
        QuickAvatar.DisplayName = account?.Name ?? "未登录";
        QuickAvatar.ProfilePicture = account?.Avatar;

        QuickJavaName.Text = java is null ? "未检测到" : java.Display;
        QuickJavaSub.Text = java is null ? "前往设置指定 Java 路径" : "已检测到运行时，启动时自动匹配";
        QuickSourceName.Text = _state.Settings.DownloadSource == "BMCLAPI" ? "BMCLAPI 镜像" : "Mojang 官方源";
        QuickSourceSub.Text = $"并发下载 {_state.Settings.DownloadThreads} 个文件";

        RebuildRecent();
        RebuildRecentServers();
    }

    private void RebuildRecent()
    {
        RecentList.Children.Clear();
        var versions = _state.InstalledVersions.Take(3).ToList();
        EmptyRecentCard.Visibility = versions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (versions.Count == 0) return;

        foreach (var version in versions)
        {
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var image = new Image
            {
                Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/logo.png")),
                Width = 38,
                Height = 38
            };
            var iconBorder = new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(8),
                Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                Child = image
            };
            grid.Children.Add(iconBorder);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
            text.Children.Add(new TextBlock
            {
                Text = version.DisplayName,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var sub = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            sub.Children.Add(new TextBlock
            {
                Text = version.Loader,
                FontSize = 10,
                Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0x7A, 0xD9, 0x8B))
            });
            sub.Children.Add(new TextBlock
            {
                Text = LastPlayedText(version),
                FontSize = 10,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            text.Children.Add(sub);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var play = new Button
            {
                Content = "启动",
                Height = 30,
                MinWidth = 68,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            play.Click += async (_, _) => await StartVersionAsync(version);
            Grid.SetColumn(play, 2);
            grid.Children.Add(play);

            var open = new Button
            {
                Content = new FontIcon { Glyph = "\uE8B7", FontSize = 12 },
                Width = 32,
                Height = 30,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(open, "打开版本目录");
            open.Click += (_, _) => OpenVersionFolder(version);
            Grid.SetColumn(open, 3);
            grid.Children.Add(open);

            var card = new Border
            {
                Style = (Style)Application.Current.Resources["CardStyle"],
                Padding = new Thickness(13, 10, 13, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Child = grid
            };
            RecentList.Children.Add(card);
        }
    }

    private string LastPlayedText(InstalledVersion version)
    {
        if (!_state.Settings.LastPlayed.TryGetValue(version.Id, out var time))
            return version.ReleaseTime is null ? "尚未启动" : $"{version.ReleaseTime:yyyy.MM.dd} 发布";
        var local = time.ToLocalTime();
        var delta = DateTime.Now - local;
        if (delta.TotalMinutes < 2) return "刚刚启动";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes} 分钟前";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours} 小时前";
        if (delta.TotalDays < 7) return $"{(int)delta.TotalDays} 天前";
        return local.ToString("yyyy.MM.dd");
    }

    private void QuickCardsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Grid star columns can grow unevenly when one card's content has a
        // larger desired width. Force the three cards to share one size.
        var width = Math.Max(0, (QuickCardsGrid.ActualWidth - 24) / 3);
        if (width <= 0) return;
        AccountQuick.Width = width;
        JavaQuick.Width = width;
        SourceQuick.Width = width;
    }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        var version = _state.SelectedVersion;
        if (version is null)
        {
            await _shell.NavigateToAsync("download");
            return;
        }
        await StartVersionAsync(version);
    }

    private async Task StartVersionAsync(InstalledVersion version)
    {
        if (_launching)
        {
            _shell.Toast("正在启动", "当前启动流程还没有结束，请稍候。", ToastKind.Info);
            return;
        }
        _launching = true;
        LaunchButton.IsEnabled = false;
        LaunchText.Text = "启动中…";
        Log.Info($"用户请求启动 {version.Id}");
        try
        {
            var launched = await LaunchWorkflow.RunAsync(_state, _shell, version);
            if (!launched) Log.Info($"启动流程未完成：{version.Id}");
        }
        catch (Exception ex)
        {
            Log.Error("启动入口异常", ex);
            await _shell.ShowMessageAsync("启动失败", ex.Message);
        }
        finally
        {
            _launching = false;
            LaunchButton.IsEnabled = true;
            Refresh();
        }
    }

    private void SwitchVersion_Click(object sender, RoutedEventArgs e)
    {
        if (_state.InstalledVersions.Count == 0)
        {
            _ = _shell.NavigateToAsync("download");
            return;
        }

        var flyout = new MenuFlyout();
        foreach (var version in _state.InstalledVersions)
        {
            var item = new MenuFlyoutItem
            {
                Text = (version.Id == _state.SelectedVersion?.Id ? "✓  " : "    ") + version.DisplayName
            };
            var captured = version;
            item.Click += (_, _) =>
            {
                _state.SelectedVersion = captured;
                Refresh();
            };
            flyout.Items.Add(item);
        }
        flyout.Items.Add(new MenuFlyoutSeparator());
        var more = new MenuFlyoutItem { Text = "下载更多版本…" };
        more.Click += async (_, _) => await _shell.NavigateToAsync("download");
        flyout.Items.Add(more);
        flyout.ShowAt(SwitchVersionButton);
    }

    private void AccountQuick_Click(object sender, RoutedEventArgs e) => _ = _shell.NavigateToAsync("accounts");
    private void JavaQuick_Click(object sender, RoutedEventArgs e) => _ = _shell.NavigateToAsync("settings");
    private void SourceQuick_Click(object sender, RoutedEventArgs e) => _ = _shell.NavigateToAsync("settings");
    private void ViewVersions_Click(object sender, RoutedEventArgs e) => _ = _shell.NavigateToAsync("versions");
    private void ViewDownload_Click(object sender, RoutedEventArgs e) => _ = _shell.NavigateToAsync("download");

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_state.Settings.GameDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", _state.Settings.GameDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _shell.Toast("无法打开游戏目录", ex.Message, ToastKind.Error);
        }
    }

    private void OpenVersionFolder(InstalledVersion version)
    {
        try
        {
            var dir = _state.Versions.VersionDirectory(version.Id);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _shell.Toast("无法打开版本目录", ex.Message, ToastKind.Error);
        }
    }

    // ---------------- 最近游玩的服务器（主页） ----------------

    private void RebuildRecentServers()
    {
        RecentServersList.Children.Clear();
        var recents = _state.Settings.RecentServers ?? new List<RecentServer>();
        var shown = recents
            .GroupBy(x => x.ServerId)
            .Select(g => g.OrderByDescending(x => x.LastPlayed).First())
            .OrderByDescending(x => x.LastPlayed)
            .Take(3)
            .ToList();
        EmptyRecentServersCard.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (shown.Count == 0) return;

        foreach (var recent in shown)
        {
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconBorder = new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(8),
                Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                Child = new FontIcon
                {
                    Glyph = "\uE774",
                    FontSize = 16,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                }
            };
            grid.Children.Add(iconBorder);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
            text.Children.Add(new TextBlock
            {
                Text = recent.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var sub = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            sub.Children.Add(new TextBlock
            {
                Text = "上次连接通道：" + (string.IsNullOrWhiteSpace(recent.AddressLabel) ? recent.ConnectAddress : recent.AddressLabel),
                FontSize = 10,
                Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0x7A, 0xD9, 0x8B))
            });
            sub.Children.Add(new TextBlock
            {
                Text = RelativeTimeText(recent.LastPlayed),
                FontSize = 10,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            text.Children.Add(sub);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var enter = new Button
            {
                Content = "进入",
                Height = 30,
                MinWidth = 68,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            enter.Click += async (_, _) => await EnterRecentServerAsync(recent);
            Grid.SetColumn(enter, 2);
            grid.Children.Add(enter);

            RecentServersList.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["CardStyle"],
                Padding = new Thickness(13, 10, 13, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Child = grid
            });
        }
    }

    private static string RelativeTimeText(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var delta = DateTime.Now - local;
        if (delta.TotalMinutes < 2) return "刚刚启动";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes} 分钟前";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours} 小时前";
        if (delta.TotalDays < 7) return $"{(int)delta.TotalDays} 天前";
        return local.ToString("yyyy.MM.dd");
    }

    /// <summary>主页「最近游玩的服务器」的进入按钮：同样先检测最优线路，再一键进服。</summary>
    private async Task EnterRecentServerAsync(RecentServer recent)
    {
        if (_launching)
        {
            _shell.Toast("正在启动", "当前启动流程还没有结束，请稍候。", ToastKind.Info);
            return;
        }
        var server = ServerActions.Find(_state.Settings, recent.ServerId);
        if (server is null)
        {
            _shell.Toast("服务器已不存在", "该服务器可能已被删除，已从「最近游玩的服务器」中移除。", ToastKind.Info);
            _state.Settings.RecentServers.RemoveAll(x => x.ServerId == recent.ServerId);
            _state.Config.Save();
            Refresh();
            return;
        }
        _launching = true;
        try
        {
            await ServerActions.EnterAsync(_state, _shell, server, null);
        }
        catch (Exception ex)
        {
            Log.Error("从主页进入服务器失败", ex);
            await _shell.ShowMessageAsync("进入服务器失败", ex.Message);
        }
        finally
        {
            _launching = false;
            Refresh();
        }
    }

    private void ViewServers_Click(object sender, RoutedEventArgs e) => _ = _shell.NavigateToAsync("servers");
}
