using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MicLauncher.Models;
using MicLauncher.Services;

namespace MicLauncher.Views;

public sealed partial class VersionsPage : UserControl, IRefreshablePage
{
    private readonly AppState _state = App.State;
    private readonly MainWindow _shell = App.Shell!;
    private InstalledVersion? _selected;
    private bool _launching;
    private string _selectedId = "";

    public VersionsPage()
    {
        InitializeComponent();
        VersionList.ItemsSource = _state.InstalledVersions;
    }

    public void SelectVersion(string id)
    {
        var version = _state.InstalledVersions.FirstOrDefault(x =>
            x.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ||
            x.DisplayName.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (version is null) return;
        _selected = version;
        _selectedId = version.Id;
        VersionList.SelectedItem = version;
        VersionList.ScrollIntoView(version);
        ShowDetail(version);
    }

    public async Task OnShownAsync()
    {
        _selectedId = _selected?.Id ?? _state.SelectedVersion?.Id ?? _selectedId;
        await _state.RefreshVersionsAsync();
        Rebuild();
    }

    private void Rebuild()
    {
        var versions = _state.InstalledVersions.ToList();
        CountText.Text = $"{versions.Count} 个";
        SummaryText.Text = versions.Count == 0
            ? "尚未安装游戏版本，前往下载页开始。"
            : $"共 {versions.Count} 个版本，游戏目录：{_state.Settings.GameDirectory}";
        EmptyPanel.Visibility = versions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        VersionList.Visibility = versions.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        var chosen = versions.FirstOrDefault(x => x.Id == _selectedId)
                     ?? versions.FirstOrDefault(x => x.Id == _state.SelectedVersion?.Id)
                     ?? versions.FirstOrDefault();
        VersionList.SelectedItem = chosen;
        if (chosen is null)
        {
            _selected = null;
            ResetDetail();
        }
        else
        {
            _selected = chosen;
            ShowDetail(chosen);
        }
    }

    private void VersionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VersionList.SelectedItem is not InstalledVersion version) return;
        _selected = version;
        _selectedId = version.Id;
        ShowDetail(version);
    }

    private void ShowDetail(InstalledVersion version)
    {
        PreviewName.Text = version.Id;
        DetailName.Text = version.DisplayName;
        LoaderBadgeText.Text = version.Loader;
        TypeBadgeText.Text = version.TypeName;
        var accent = version.Loader switch
        {
            "Fabric" => ColorHelper.FromArgb(255, 0x62, 0xB8, 0xFF),
            "Forge" => ColorHelper.FromArgb(255, 0xF2, 0xC9, 0x4C),
            "NeoForge" => ColorHelper.FromArgb(255, 0xFF, 0xB0, 0x66),
            "Quilt" => ColorHelper.FromArgb(255, 0xB1, 0x8C, 0xFF),
            _ => ColorHelper.FromArgb(255, 0x7A, 0xD9, 0x8B)
        };
        LoaderBadge.Background = new SolidColorBrush(ColorHelper.FromArgb(0x26, accent.R, accent.G, accent.B));
        LoaderBadgeText.Foreground = new SolidColorBrush(accent);

        var selectedResources = SelectedResources(version.Id);
        var isModpack = IsModpackVersion(version.Id);
        var isolated = selectedResources.Count > 0 || isModpack;
        GameDirText.Text = isolated
            ? Path.Combine(_state.Settings.GameDirectory, "versions", version.Id)
            : _state.Settings.GameDirectory;
        SizeText.Text = FormatSize(version.SizeBytes);
        LastPlayedText.Text = LastPlayed(version);
        if (isModpack)
        {
            var packMods = Path.Combine(_state.Settings.GameDirectory, "versions", version.Id, "mods");
            var count = Directory.Exists(packMods) ? Directory.EnumerateFiles(packMods, "*.jar").Count() : 0;
            ModsText.Text = count + " 个模组";
        }
        else
        {
            ModsText.Text = isolated
                ? selectedResources.Count(x => x.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)) + " 个模组"
                : CountMods() + " 个模组";
        }
        ResourcesButton.Content = selectedResources.Count == 0 ? "版本资源" : $"资源 {selectedResources.Count}";
        DetailPath.Text = version.VersionJson;
        LaunchButton.IsEnabled = File.Exists(version.VersionJson) && !_launching;
    }

    private void ResetDetail()
    {
        PreviewName.Text = "—";
        DetailName.Text = "选择一个版本";
        LoaderBadgeText.Text = "版本";
        TypeBadgeText.Text = "—";
        GameDirText.Text = "—";
        SizeText.Text = "—";
        LastPlayedText.Text = "—";
        ModsText.Text = "—";
        DetailPath.Text = "";
        LaunchButton.IsEnabled = false;
    }

    private List<string> SelectedResources(string versionId)
        => _state.Settings.VersionResources.TryGetValue(versionId, out var list) ? list : new List<string>();

    private bool IsModpackVersion(string versionId)
        => File.Exists(Path.Combine(_state.Versions.VersionDirectory(versionId), ".mic-pack"));

    private async void Resources_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var selected = new HashSet<string>(SelectedResources(_selected.Id), StringComparer.OrdinalIgnoreCase);
        var panel = new StackPanel { Spacing = 6, MinWidth = 420 };
        var boxes = new List<CheckBox>();
        var root = _state.Settings.GameDirectory;
        var categories = new[]
        {
            ("mods", "Mod", "*.jar"),
            ("resourcepacks", "资源包", "*.zip"),
            ("shaderpacks", "光影包", "*.zip"),
            ("datapacks", "数据包", "*.zip")
        };
        foreach (var (folder, title, pattern) in categories)
        {
            var dir = Path.Combine(root, folder);
            if (!Directory.Exists(dir)) continue;
            var files = Directory.EnumerateFiles(dir, pattern).OrderBy(Path.GetFileName).ToList();
            var dirs = Directory.EnumerateDirectories(dir).ToList();
            if (files.Count == 0 && dirs.Count == 0) continue;
            panel.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 8, 0, 0)
            });
            foreach (var file in files)
            {
                var relative = folder + "/" + Path.GetFileName(file);
                var box = new CheckBox
                {
                    Content = Path.GetFileName(file),
                    Tag = relative,
                    IsChecked = selected.Contains(relative)
                };
                boxes.Add(box);
                panel.Children.Add(box);
            }
            foreach (var directory in dirs)
            {
                var relative = folder + "/" + Path.GetFileName(directory);
                var box = new CheckBox
                {
                    Content = Path.GetFileName(directory) + "/",
                    Tag = relative,
                    IsChecked = selected.Contains(relative)
                };
                boxes.Add(box);
                panel.Children.Add(box);
            }
        }

        if (boxes.Count == 0)
            panel.Children.Add(new TextBlock
            {
                Text = "全局资源目录为空。请先把 Mod、资源包、光影或数据包放到游戏目录的对应文件夹。",
                TextWrapping = TextWrapping.Wrap
            });

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = $"版本资源 · {_selected.DisplayName}",
            Content = new ScrollViewer { Content = panel, MaxHeight = 430, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var chosen = boxes.Where(x => x.IsChecked == true).Select(x => (string)x.Tag).Distinct().ToList();
        if (chosen.Count == 0) _state.Settings.VersionResources.Remove(_selected.Id);
        else _state.Settings.VersionResources[_selected.Id] = chosen;
        _state.Config.Save();
        ShowDetail(_selected);
        _shell.Toast(chosen.Count == 0 ? "已取消版本资源" : "版本资源已保存",
            chosen.Count == 0 ? "该版本将使用全局游戏目录。" : "启动时会把选中的资源复制到版本目录。",
            ToastKind.Success);
    }

    private string LastPlayed(InstalledVersion version)
    {
        if (!_state.Settings.LastPlayed.TryGetValue(version.Id, out var utc)) return "尚未启动";
        var local = utc.ToLocalTime();
        var delta = DateTime.Now - local;
        if (delta.TotalMinutes < 2) return "刚刚";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes} 分钟前";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours} 小时前";
        if (delta.TotalDays < 7) return $"{(int)delta.TotalDays} 天前";
        return local.ToString("yyyy.MM.dd");
    }

    private string CountMods()
    {
        try
        {
            var dir = Path.Combine(_state.Settings.GameDirectory, "mods");
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.jar").Count().ToString() : "0";
        }
        catch { return "0"; }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "—";
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024d / 1024 / 1024:0.00} GB";
        return $"{bytes / 1024d / 1024:0.0} MB";
    }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        if (_launching)
        {
            _shell.Toast("正在启动", "当前启动流程还没有结束，请稍候。", ToastKind.Info);
            return;
        }
        _launching = true;
        LaunchButton.IsEnabled = false;
        Log.Info($"用户请求启动 {_selected.Id}");
        try
        {
            var launched = await LaunchWorkflow.RunAsync(_state, _shell, _selected);
            if (!launched) Log.Info($"启动流程未完成：{_selected.Id}");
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
            Rebuild();
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        OpenDirectory(_state.Versions.VersionDirectory(_selected.Id));
    }

    private void OpenMods_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var isolated = SelectedResources(_selected.Id).Count > 0 || IsModpackVersion(_selected.Id);
        OpenDirectory(isolated
            ? Path.Combine(_state.Settings.GameDirectory, "versions", _selected.Id, "mods")
            : Path.Combine(_state.Settings.GameDirectory, "mods"));
    }

    private void OpenDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _shell.Toast("无法打开目录", ex.Message, ToastKind.Error);
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var ok = await _shell.ConfirmAsync("删除版本",
            $"确定要删除“{_selected.DisplayName}”吗？\r\n\r\n只移除 versions 下的版本目录，不会删除存档、资源或模组。",
            "删除", danger: true);
        if (!ok) return;
        try
        {
            var id = _selected.Id;
            await _state.Versions.DeleteVersionAsync(id);
            _selected = null;
            _selectedId = "";
            await _state.RefreshVersionsAsync();
            Rebuild();
            _shell.Toast("版本已删除", id, ToastKind.Success);
        }
        catch (Exception ex)
        {
            Log.Error("删除版本失败", ex);
            await _shell.ShowMessageAsync("删除失败", ex.Message);
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await _state.RefreshVersionsAsync();
        Rebuild();
        _shell.Toast("已刷新", "本地版本列表已更新。", ToastKind.Success);
    }

    private async void AddVersion_Click(object sender, RoutedEventArgs e) => await _shell.NavigateToAsync("download");

    private async void ImportModpack_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads
        };
        picker.FileTypeFilter.Add(".mrpack");
        picker.FileTypeFilter.Add(".zip");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_shell));
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        var task = _shell.ShowTaskProgress("正在导入整合包", cancelable: true, "正在解析整合包…");
        var progress = new Progress<InstallProgress>(p =>
        {
            var percent = Math.Clamp((int)Math.Round(p.Fraction * 100), 0, 100);
            var detail = string.IsNullOrWhiteSpace(p.Detail) ? p.Stage : p.Detail;
            task.Report(p.Stage, percent, detail);
        });
        try
        {
            var installed = await _state.Versions.ImportModpackAsync(file.Path, progress, task.Token);
            _state.Settings.SelectedVersionId = installed.Id;
            await _state.RefreshVersionsAsync();
            _selectedId = installed.Id;
            _selected = _state.InstalledVersions.FirstOrDefault(x => x.Id == installed.Id);
            if (_selected is not null)
            {
                VersionList.SelectedItem = _selected;
                ShowDetail(_selected);
            }
            task.Complete("整合包导入完成", $"{installed.DisplayName} 已创建为独立版本。");
            _shell.Toast("整合包导入完成", $"{installed.DisplayName} 已创建为独立版本。", ToastKind.Success);
        }
        catch (OperationCanceledException)
        {
            task.Hide();
            _shell.Toast("已取消导入", "已下载的文件会保留。", ToastKind.Info);
        }
        catch (Exception ex)
        {
            Log.Error("导入整合包失败", ex);
            task.Hide();
            await _shell.ShowMessageAsync("导入整合包失败", ex.Message);
        }
    }
}
