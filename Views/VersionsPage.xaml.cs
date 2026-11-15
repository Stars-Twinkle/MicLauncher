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

        GameDirText.Text = _state.Settings.GameDirectory;
        SizeText.Text = FormatSize(version.SizeBytes);
        LastPlayedText.Text = LastPlayed(version);
        ModsText.Text = CountMods() + " 个模组";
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
        => OpenDirectory(Path.Combine(_state.Settings.GameDirectory, "mods"));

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
}
