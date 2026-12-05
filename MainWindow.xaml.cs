using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using MicLauncher.Models;
using MicLauncher.Services;
using MicLauncher.Views;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace MicLauncher;

public sealed partial class MainWindow : Window, IDialogService
{
    private readonly AppState _state = App.State;
    private readonly Dictionary<string, FrameworkElement> _pages = new();
    private bool _ready;
    private bool _navigating;
    private Account? _watchedAccount;
    private string _currentKey = "";
    private CancellationTokenSource? _taskCancellation;
    private TaskProgressHandle? _activeTask;

    public MainWindow()
    {
        InitializeComponent();
        TitleBarVersionText.Text = AppInfo.Version;
        PaneFooterVersionText.Text = $"MicLauncher {AppInfo.Version}";
        RootGrid.RequestedTheme = ElementTheme.Default;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        TryEnableMica();
        ConfigureWindow();
        RootGrid.ActualThemeChanged += (_, _) =>
        {
            TryEnableMica();
            UpdateTitleBarTheme();
        };
        RootGrid.Loaded += MainWindow_Loaded;
        _state.PropertyChanged += State_PropertyChanged;
        _state.AccountsChanged += (_, _) => UpdatePaneAccount();
    }

    public XamlRoot XamlRoot => RootGrid.XamlRoot;

    private void ConfigureWindow()
    {
        try
        {
            AppWindow.Title = "MicLauncher";
            AppWindow.Resize(new SizeInt32(1240, 800));
            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = display.WorkArea;
            AppWindow.Move(new PointInt32(work.X + (work.Width - 1240) / 2, work.Y + (work.Height - 800) / 2));
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "mic.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
            if (AppWindow.TitleBar is not null)
            {
                AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
                AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
                UpdateTitleBarTheme();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("窗口初始化失败", ex);
        }
    }

    private bool IsLightTheme =>
        RootGrid.ActualTheme == ElementTheme.Light ||
        (RootGrid.ActualTheme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Light);

    private void TryEnableMica()
    {
        var fallback = IsLightTheme
            ? ColorHelper.FromArgb(255, 243, 243, 243)
            : ColorHelper.FromArgb(255, 30, 30, 30);
        try
        {
            if (MicaController.IsSupported())
            {
                SystemBackdrop = new MicaBackdrop();
                RootGrid.Background = new SolidColorBrush(Colors.Transparent);
            }
            else
            {
                SystemBackdrop = null;
                RootGrid.Background = new SolidColorBrush(fallback);
            }
        }
        catch
        {
            SystemBackdrop = null;
            RootGrid.Background = new SolidColorBrush(fallback);
        }
    }

    private void UpdateTitleBarTheme()
    {
        if (AppWindow.TitleBar is null) return;
        var light = IsLightTheme;
        AppWindow.TitleBar.ButtonForegroundColor = light ? Colors.Black : Colors.White;
        AppWindow.TitleBar.ButtonHoverForegroundColor = light ? Colors.Black : Colors.White;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = light
            ? ColorHelper.FromArgb(0x18, 0x00, 0x00, 0x00)
            : ColorHelper.FromArgb(0x20, 0xFF, 0xFF, 0xFF);
        AppWindow.TitleBar.ButtonPressedForegroundColor = light ? Colors.Black : Colors.White;
        AppWindow.TitleBar.ButtonPressedBackgroundColor = light
            ? ColorHelper.FromArgb(0x24, 0x00, 0x00, 0x00)
            : ColorHelper.FromArgb(0x2A, 0xFF, 0xFF, 0xFF);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdatePaneAccount();
        WatchAccount();
        try
        {
            await _state.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("启动器初始化失败", ex);
            Toast("初始化失败", ex.Message, ToastKind.Error);
        }

        if (!_state.Settings.GameDirectoryConfigured)
            await PromptGameDirectoryAsync();

        SplashOverlay.Visibility = Visibility.Collapsed;
        _ready = true;
        TryEnableMica();
        UpdateTitleBarTheme();
        UpdatePaneAccount();
        await NavigateAsync("home");
    }

    private void State_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppState.SelectedAccount) or nameof(AppState.SelectedVersion)
            or nameof(AppState.CurrentJava))
        {
            UpdatePaneAccount();
            if (e.PropertyName == nameof(AppState.SelectedAccount)) WatchAccount();
        }
    }

    private void WatchAccount()
    {
        if (_watchedAccount is not null) _watchedAccount.PropertyChanged -= Account_PropertyChanged;
        _watchedAccount = _state.SelectedAccount;
        if (_watchedAccount is not null) _watchedAccount.PropertyChanged += Account_PropertyChanged;
    }

    private void Account_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        => UpdatePaneAccount();

    private void UpdatePaneAccount()
    {
        var account = _state.SelectedAccount;
        PaneAccountName.Text = account?.Name ?? "未登录";
        PaneAccountKind.Text = account?.KindName ?? "点击此处登录账户";
        PaneAvatar.DisplayName = account?.Name ?? "未登录";
        PaneAvatar.ProfilePicture = account?.Avatar;
    }

    public Task NavigateToAsync(string key) => NavigateAsync(key);

    private async Task NavigateAsync(string key)
    {
        if (!_ready) return;
        if (_currentKey == key && ContentFrame.Content is not null)
        {
            SyncNavSelection(key);
            return;
        }

        _navigating = true;
        try
        {
            if (!_pages.TryGetValue(key, out var page))
            {
                page = key switch
                {
                    "versions" => new VersionsPage(),
                    "download" => new DownloadPage(),
                    "accounts" => new AccountsPage(),
                    "settings" => new SettingsPage(),
                    _ => new HomePage()
                };
                _pages[key] = page;
            }

            ContentFrame.Content = page;
            _currentKey = key;
            SyncNavSelection(key);
            if (page is IRefreshablePage refreshable)
            {
                try { await refreshable.OnShownAsync(); }
                catch (Exception ex)
                {
                    Log.Warn($"页面 {key} 刷新失败", ex);
                    Toast("页面加载失败", ex.Message, ToastKind.Error);
                }
            }
        }
        finally
        {
            _navigating = false;
        }
    }

    private void SyncNavSelection(string key)
    {
        if (NavView.SelectedItem is NavigationViewItem current && current.Tag as string == key) return;
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            if (item.Tag as string == key)
            {
                NavView.SelectedItem = item;
                return;
            }
        }
    }

    private async void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!_ready || _navigating) return;
        if (args.SelectedItemContainer is NavigationViewItem item && item.Tag is string key)
            await NavigateAsync(key);
    }

    private async void AccountCard_Click(object sender, RoutedEventArgs e)
    {
        await NavigateAsync("accounts");
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ConfigService.LogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", ConfigService.LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Toast("无法打开日志目录", ex.Message, ToastKind.Error);
        }
    }

    public void MinimizeAfterLaunch()
    {
        if (!_state.Settings.HideAfterLaunch) return;
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize();
        }
        catch { }
    }

    // ---------------- Non-modal task card ----------------
    public TaskProgressHandle ShowTaskProgress(string title, bool cancelable, string initialStatus)
    {
        if (_activeTask is not null)
        {
            _taskCancellation?.Cancel();
            HideTaskCard();
        }

        _taskCancellation = new CancellationTokenSource();
        TaskTitle.Text = title;
        TaskStatus.Text = initialStatus;
        TaskDetail.Text = "";
        TaskProgress.Value = 0;
        TaskProgress.IsIndeterminate = false;
        TaskCancelButton.IsEnabled = true;
        TaskCancelButton.Visibility = cancelable ? Visibility.Visible : Visibility.Collapsed;
        TaskCard.Visibility = Visibility.Visible;
        TaskCard.Opacity = 0;
        TaskCardTransform.Y = 14;
        var entrance = (Storyboard)RootGrid.Resources["TaskCardInStoryboard"];
        entrance.Stop();
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            entrance.Begin();
        else
        {
            TaskCard.Opacity = 1;
            TaskCardTransform.Y = 0;
        }

        // 每个句柄只在自己仍是当前任务时才允许操作卡片。
        // 否则被取代的旧任务在取消路径里调用 Hide()/Report() 会把新任务的卡片拆掉，
        // 并且会 dispose 新任务自己的 CancellationTokenSource。
        TaskProgressHandle? handle = null;
        handle = new TaskProgressHandle(
            _taskCancellation.Token,
            (status, fraction, detail) =>
            {
                if (ReferenceEquals(handle, _activeTask)) UpdateTaskProgress(status, fraction, detail);
            },
            (status, detail) =>
            {
                if (ReferenceEquals(handle, _activeTask)) CompleteTask(status, detail);
            },
            () =>
            {
                if (ReferenceEquals(handle, _activeTask)) HideTaskCard();
            });
        _activeTask = handle;
        return handle;
    }

    private void UpdateTaskProgress(string status, double fraction, string detail)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => UpdateTaskProgress(status, fraction, detail));
            return;
        }
        if (_activeTask is null) return;
        TaskStatus.Text = status;
        TaskDetail.Text = detail;
        if (fraction >= 0)
        {
            TaskProgress.IsIndeterminate = false;
            TaskProgress.Value = Math.Clamp(fraction, 0, 100);
        }
    }

    private async void CompleteTask(string status, string detail)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => CompleteTask(status, detail));
            return;
        }
        if (_activeTask is null) return;
        TaskProgress.IsIndeterminate = false;
        TaskProgress.Value = 100;
        TaskStatus.Text = status;
        TaskDetail.Text = detail;
        TaskCancelButton.Visibility = Visibility.Collapsed;
        var current = _activeTask;
        await Task.Delay(1800);
        if (ReferenceEquals(current, _activeTask)) HideTaskCard();
    }

    private void HideTaskCard()
    {
        TaskCard.Visibility = Visibility.Collapsed;
        _activeTask = null;
        _taskCancellation?.Dispose();
        _taskCancellation = null;
    }

    private void TaskCancel_Click(object sender, RoutedEventArgs e)
    {
        _taskCancellation?.Cancel();
        TaskStatus.Text = "正在取消…";
        TaskCancelButton.IsEnabled = false;
    }

    private void TaskClose_Click(object sender, RoutedEventArgs e)
    {
        _taskCancellation?.Cancel();
        HideTaskCard();
    }

    // ---------------- Search ----------------
    private static readonly string[] PageNames = { "主页", "版本管理", "下载游戏", "账户", "设置" };

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        var query = sender.Text.Trim();
        if (query.Length == 0)
        {
            sender.ItemsSource = null;
            return;
        }

        var items = PageNames.Where(x => x.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        items.AddRange(_state.InstalledVersions
            .Where(x => x.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        x.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(5)
            .Select(x => x.DisplayName));
        sender.ItemsSource = items.Distinct().ToList();
    }

    private async void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = (args.ChosenSuggestion as string ?? args.QueryText).Trim();
        if (query.Length == 0) return;
        var version = _state.InstalledVersions.FirstOrDefault(x =>
            x.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            x.Id.Contains(query, StringComparison.OrdinalIgnoreCase));
        var page = query switch
        {
            "主页" => "home",
            "版本管理" => "versions",
            "下载游戏" => "download",
            "账户" => "accounts",
            "设置" => "settings",
            _ => version is not null ? "versions" : ""
        };
        if (page.Length == 0) return;
        sender.Text = "";
        await NavigateAsync(page);
        if (version is not null && _pages.TryGetValue("versions", out var pageView) &&
            pageView is VersionsPage versionsPage)
            versionsPage.SelectVersion(version.Id);
    }

    private async Task PromptGameDirectoryAsync()
    {
        var defaultDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        var pathBox = new TextBox
        {
            Text = _state.Settings.GameDirectory,
            PlaceholderText = @"例如 C:\Users\你的名字\AppData\Roaming\.minecraft",
            FontSize = 12
        };
        var error = new TextBlock
        {
            Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        var browse = new Button { Content = "浏览…", VerticalAlignment = VerticalAlignment.Bottom };
        var pathRow = new Grid { ColumnSpacing = 8 };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pathRow.Children.Add(pathBox);
        Grid.SetColumn(browse, 1);
        pathRow.Children.Add(browse);

        var panel = new StackPanel { Spacing = 10, MinWidth = 470 };
        panel.Children.Add(new TextBlock
        {
            Text = "MicLauncher 需要一个文件夹来存放游戏版本、资源与存档。你可以选择现有的 .minecraft 目录，或创建一个新的目录。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(pathRow);
        panel.Children.Add(error);
        panel.Children.Add(new TextBlock
        {
            Text = "此设置之后可以随时在“设置 → 游戏目录”中修改。",
            FontSize = 10.5,
            Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
        });

        browse.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null) pathBox.Text = folder.Path;
            }
            catch (Exception ex)
            {
                error.Text = "无法打开文件夹选择器：" + ex.Message;
                error.Visibility = Visibility.Visible;
            }
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "选择游戏目录",
            Content = panel,
            PrimaryButtonText = "使用此目录",
            SecondaryButtonText = "使用默认目录",
            CloseButtonText = "稍后设置",
            DefaultButton = ContentDialogButton.Primary
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            var path = pathBox.Text.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(path))
            {
                error.Text = "请选择一个有效的文件夹。";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }
            try
            {
                Directory.CreateDirectory(path);
                _state.Settings.GameDirectory = path;
            }
            catch (Exception ex)
            {
                error.Text = "无法使用该目录：" + ex.Message;
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };
        dialog.SecondaryButtonClick += (_, _) =>
        {
            _state.Settings.GameDirectory = defaultDir;
            try { Directory.CreateDirectory(defaultDir); } catch { }
        };

        await dialog.ShowAsync();
        _state.Settings.GameDirectoryConfigured = true;
        _state.Config.Save();
        await _state.RefreshVersionsAsync();
    }

    // ---------------- Dialogs ----------------
    public async Task<bool> ConfirmAsync(string title, string message, string primaryText = "确定", bool danger = false)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 21 },
            PrimaryButtonText = primaryText,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public async Task ShowMessageAsync(string title, string message, string buttonText = "知道了")
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 21 },
            CloseButtonText = buttonText,
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();
    }

    public void Toast(string title, string message, ToastKind kind = ToastKind.Info)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => Toast(title, message, kind));
            return;
        }

        var bar = new InfoBar
        {
            Severity = kind switch
            {
                ToastKind.Success => InfoBarSeverity.Success,
                ToastKind.Error => InfoBarSeverity.Error,
                _ => InfoBarSeverity.Informational
            },
            Title = title,
            Message = message,
            IsOpen = true,
            IsClosable = true,
            Width = 360,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        ToastPanel.Children.Add(bar);
        bar.CloseButtonClick += (_, _) => ToastPanel.Children.Remove(bar);
        _ = DismissToastAsync(bar);
    }

    private async Task DismissToastAsync(InfoBar bar)
    {
        await Task.Delay(4500);
        if (!ToastPanel.Children.Contains(bar)) return;
        if (DispatcherQueue.HasThreadAccess)
        {
            bar.IsOpen = false;
            ToastPanel.Children.Remove(bar);
        }
        else
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                bar.IsOpen = false;
                ToastPanel.Children.Remove(bar);
            });
        }
    }
}
