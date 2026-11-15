using System.Collections.ObjectModel;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MicLauncher.Models;
using MicLauncher.Services;

namespace MicLauncher.Views;

public sealed class VersionRow
{
    public VersionSummary Summary { get; init; } = null!;
    public string Id => Summary.Id;
    public string TypeName => Summary.TypeName;
    public string DateText => Summary.ReleaseTime == default ? "—" : Summary.ReleaseTime.ToLocalTime().ToString("yyyy-MM-dd");
    public Brush DotBrush { get; init; } = new SolidColorBrush(Colors.Gray);
    public Visibility InstalledVisibility { get; init; } = Visibility.Collapsed;
}

public sealed partial class DownloadPage : UserControl, IRefreshablePage
{
    private readonly AppState _state = App.State;
    private readonly MainWindow _shell = App.Shell!;
    private readonly ObservableCollection<VersionRow> _rows = new();
    private List<VersionSummary> _all = new();
    private VersionSummary? _selected;
    private VersionDetail? _detail;
    private bool _loaded;
    private bool _fabricMode;
    private bool _filtering;
    private bool _installing;
    private CancellationTokenSource? _detailCts;
    private CancellationTokenSource? _installCts;
    private List<FabricLoaderVersion> _loaders = new();
    private FabricLoaderVersion? _selectedLoader;
    private string _loaderGame = "";

    public DownloadPage()
    {
        InitializeComponent();
        VersionList.ItemsSource = _rows;
        ModeSelector.SelectedItem = ModeSelector.Items[0];
        FilterCombo.SelectedIndex = 0;
    }

    public async Task OnShownAsync()
    {
        SourceLabel.Text = _state.Settings.DownloadSource == "BMCLAPI" ? "BMCLAPI 镜像源" : "MOJANG 官方源";
        if (!_loaded) await LoadManifestAsync(false);
        else
        {
            await _state.RefreshVersionsAsync();
            ApplyFilter();
        }
    }

    private async Task LoadManifestAsync(bool force)
    {
        LoadingPanel.Visibility = Visibility.Visible;
        EmptyPanel.Visibility = Visibility.Collapsed;
        VersionList.Visibility = Visibility.Collapsed;
        VersionCount.Text = "正在同步清单…";
        RefreshButton.IsEnabled = false;
        try
        {
            var manifest = await _state.Versions.GetManifestAsync(force);
            _all = manifest.Versions;
            _loaded = true;
            _selected = null;
            ApplyFilter();
            var preferred = _all.FirstOrDefault(x => x.Id == manifest.Latest.Release)
                            ?? _all.FirstOrDefault(x => x.Type == "release")
                            ?? _all.FirstOrDefault();
            if (preferred is not null)
            {
                var row = _rows.FirstOrDefault(x => x.Summary.Id == preferred.Id);
                if (row is not null)
                {
                    VersionList.SelectedItem = row;
                    _selected = row.Summary;
                }
            }
            VersionList.Visibility = Visibility.Visible;
            LoadingPanel.Visibility = Visibility.Collapsed;
            if (_rows.Count == 0) EmptyPanel.Visibility = Visibility.Visible;
            await ShowDetailAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("下载页加载版本清单失败", ex);
            LoadingPanel.Visibility = Visibility.Collapsed;
            VersionList.Visibility = Visibility.Visible;
            EmptyPanel.Visibility = Visibility.Visible;
            VersionCount.Text = "版本清单加载失败";
            _shell.Toast("无法获取版本清单", ex.Message, ToastKind.Error);
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private void ApplyFilter()
    {
        if (_all.Count == 0) return;
        _filtering = true;
        try
        {
            var query = SearchBox.Text.Trim();
            var installedIds = new HashSet<string>(_state.InstalledVersions.Select(x => x.Id),
                StringComparer.OrdinalIgnoreCase);
            var filter = (FilterCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "release";
            var list = _all.Where(v =>
            {
                if (!string.IsNullOrWhiteSpace(query) && !v.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (_fabricMode) return v.Type == "release";
                return filter switch
                {
                    "all" => true,
                    "snapshot" => v.Type == "snapshot",
                    "old" => v.Type is "old_beta" or "old_alpha",
                    _ => v.Type == "release"
                };
            }).ToList();

            _rows.Clear();
            foreach (var version in list)
            {
                _rows.Add(new VersionRow
                {
                    Summary = version,
                    DotBrush = new SolidColorBrush(version.Type switch
                    {
                        "release" => ColorHelper.FromArgb(255, 0x7A, 0xD9, 0x8B),
                        "snapshot" => ColorHelper.FromArgb(255, 0xF2, 0xC9, 0x4C),
                        _ => ColorHelper.FromArgb(255, 0x8A, 0x8A, 0x8A)
                    }),
                    InstalledVisibility = installedIds.Contains(version.Id) ? Visibility.Visible : Visibility.Collapsed
                });
            }

            VersionCount.Text = query.Length > 0 ? $"找到 {_rows.Count} 个版本" : $"共 {_rows.Count} 个版本";
            EmptyPanel.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_rows.Count > 0)
            {
                var keep = _selected is null ? null : _rows.FirstOrDefault(x => x.Summary.Id == _selected.Id);
                var selectedRow = keep ?? _rows[0];
                VersionList.SelectedItem = selectedRow;
                _selected = selectedRow.Summary;
            }
            else
            {
                VersionList.SelectedItem = null;
                _selected = null;
                _detail = null;
                ResetDetail();
            }
        }
        finally
        {
            _filtering = false;
        }

        if (_rows.Count > 0) _ = ShowDetailAsync();
    }

    private async Task ShowDetailAsync()
    {
        _detailCts?.Cancel();
        _detailCts = new CancellationTokenSource();
        var cts = _detailCts;
        var summary = _selected;
        if (summary is null)
        {
            ResetDetail();
            return;
        }

        PreviewVersion.Text = summary.Id;
        DetailTitle.Text = summary.Id;
        DetailDate.Text = summary.ReleaseTime.ToLocalTime().ToString("yyyy年M月d日");
        DetailId.Text = summary.Id;
        DetailSize.Text = "正在计算…";
        DetailNote.Text = "正在读取版本元数据…";
        TypeBadgeText.Text = summary.TypeName;
        var color = summary.Type switch
        {
            "snapshot" => ColorHelper.FromArgb(255, 0xF2, 0xC9, 0x4C),
            "old_beta" or "old_alpha" => ColorHelper.FromArgb(255, 0x9A, 0x9A, 0x9A),
            _ => ColorHelper.FromArgb(255, 0x7A, 0xD9, 0x8B)
        };
        TypeBadge.Background = new SolidColorBrush(ColorHelper.FromArgb(0x26, color.R, color.G, color.B));
        TypeBadgeText.Foreground = new SolidColorBrush(color);
        InstallButton.IsEnabled = false;
        InstallButton.Content = "正在读取…";
        _detail = null;

        try
        {
            var detail = await _state.Versions.GetVersionDetailAsync(summary, cts.Token);
            if (cts.IsCancellationRequested || _selected?.Id != summary.Id) return;
            _detail = detail;
            var javaMajor = detail.JavaVersion?.MajorVersion ?? 8;
            JavaBadgeText.Text = $"JAVA {javaMajor}+";
            DetailSize.Text = FormatBytes(EstimateSize(detail));
            DetailNote.Text = _fabricMode
                ? "安装时会先补全基础版本，再将 Fabric Loader 写入独立版本目录，不修改原版文件。"
                : "将自动下载客户端、运行库、资源索引与全部资源文件。重复安装会自动跳过已完整的文件。";
            if (_fabricMode) await LoadFabricLoadersAsync(summary.Id, cts.Token);
            UpdateInstallButton();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            Log.Warn("读取版本详情失败", ex);
            DetailNote.Text = "无法读取版本详情：" + ex.Message;
            DetailSize.Text = "—";
            InstallButton.IsEnabled = false;
            InstallButton.Content = "无法安装";
        }
    }

    private async Task LoadFabricLoadersAsync(string gameVersion, CancellationToken ct)
    {
        if (_loaderGame == gameVersion && _loaders.Count > 0)
        {
            UpdateLoaderSelection();
            return;
        }

        LoaderCombo.ItemsSource = null;
        LoaderCombo.PlaceholderText = "正在获取加载器版本…";
        _loaders = new List<FabricLoaderVersion>();
        _selectedLoader = null;
        try
        {
            var loaders = await _state.Versions.GetFabricLoadersAsync(gameVersion, ct);
            if (ct.IsCancellationRequested) return;
            _loaders = loaders.Where(x => x.Loader is not null)
                .OrderByDescending(x => x.Loader!.Stable)
                .ThenByDescending(x => Version.TryParse(x.Loader!.Version.Split('+')[0], out var v) ? v : new Version(0, 0))
                .Select(x => x.Loader!)
                .ToList();
            _selectedLoader = _loaders.FirstOrDefault(x => x.Stable) ?? _loaders.FirstOrDefault();
            var labels = _loaders.Take(30).Select(x => $"Fabric {x.Version}" + (x.Stable ? "  ·  稳定版" : "  ·  测试版")).ToList();
            LoaderCombo.ItemsSource = labels;
            LoaderCombo.SelectedIndex = 0;
            LoaderCombo.PlaceholderText = "选择加载器版本";
            _loaderGame = gameVersion;
            UpdateLoaderSelection();
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            LoaderCombo.PlaceholderText = "加载器列表获取失败";
            Log.Warn("获取 Fabric 加载器失败", ex);
        }
    }

    private void UpdateLoaderSelection()
    {
        if (_selectedLoader is null) return;
        var index = _loaders.IndexOf(_selectedLoader);
        if (index >= 0 && LoaderCombo.SelectedIndex != index) LoaderCombo.SelectedIndex = index;
    }

    private static long EstimateSize(VersionDetail detail)
    {
        long size = detail.Downloads?.Client?.Size ?? 0;
        size += detail.AssetIndex?.TotalSize ?? 0;
        foreach (var library in detail.Libraries.Where(x => RuleEvaluator.IsAllowed(x.Rules)))
        {
            if (library.Downloads?.Artifact is { } artifact) size += artifact.Size;
            if (library.Downloads?.Classifiers is not null)
                size += library.Downloads.Classifiers.Values.Sum(x => x.Size);
        }
        return size;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "—";
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024d / 1024 / 1024:0.00} GB";
        return $"{bytes / 1024d / 1024:0.0} MB";
    }

    private void UpdateInstallButton()
    {
        if (_installing) return;
        InstallButton.IsEnabled = _detail is not null && _selected is not null;
        if (_fabricMode)
        {
            InstallButton.Content = "安装 Fabric";
            if (_selectedLoader is null) InstallButton.IsEnabled = false;
            return;
        }

        var installed = _state.InstalledVersions.Any(x =>
            x.Id.Equals(_selected?.Id, StringComparison.OrdinalIgnoreCase) && x.Loader == "原版");
        InstallButton.Content = installed ? "重新安装" : "下载并安装";
    }

    private void ResetDetail()
    {
        PreviewVersion.Text = "—";
        DetailTitle.Text = "选择一个版本";
        DetailDate.Text = "—";
        DetailSize.Text = "—";
        DetailId.Text = "—";
        TypeBadgeText.Text = "版本";
        JavaBadgeText.Text = "JAVA";
        DetailNote.Text = "从左侧列表选择一个版本以查看详情。";
        InstallButton.Content = "下载并安装";
        InstallButton.IsEnabled = false;
    }

    private async void VersionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_filtering) return;
        if (VersionList.SelectedItem is not VersionRow row) return;
        _selected = row.Summary;
        await ShowDetailAsync();
    }

    private void ModeSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _fabricMode = sender.SelectedItem == sender.Items[1];
        FabricPanel.Visibility = _fabricMode ? Visibility.Visible : Visibility.Collapsed;
        FilterCombo.IsEnabled = !_fabricMode;
        if (!_loaded) return;
        ApplyFilter();
    }

    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded) return;
        ApplyFilter();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loaded) ApplyFilter();
    }

    private void LoaderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var index = LoaderCombo.SelectedIndex;
        if (index >= 0 && index < _loaders.Count)
        {
            _selectedLoader = _loaders[index];
            UpdateInstallButton();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_installing) return;
        await LoadManifestAsync(true);
        _shell.Toast("版本清单已更新", "已从所选下载源获取最新版本。", ToastKind.Success);
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_installing || _selected is null || _detail is null) return;
        if (_fabricMode && _selectedLoader is null)
        {
            _shell.Toast("尚未选择加载器", "请先选择 Fabric Loader 版本。", ToastKind.Info);
            return;
        }

        if (!_fabricMode && _state.InstalledVersions.Any(x =>
                x.Id.Equals(_selected.Id, StringComparison.OrdinalIgnoreCase) && x.Loader == "原版"))
        {
            var again = await _shell.ConfirmAsync("重新安装版本",
                $"“{_selected.Id}”已经安装。重新安装会校验并补全缺失文件，已存在的文件不会重复下载。",
                "继续安装");
            if (!again) return;
        }

        _installing = true;
        _installCts = new CancellationTokenSource();
        var ct = _installCts.Token;
        SetBusy(true);
        InstallButton.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        InstallProgressBar.Value = 0;
        ProgressStage.Text = _fabricMode ? "准备安装 Fabric…" : "准备下载游戏…";
        ProgressPercent.Text = "0%";
        ProgressDetail.Text = "正在连接服务器…";

        var progress = new Progress<InstallProgress>(p =>
        {
            var percent = Math.Clamp((int)Math.Round(p.Fraction * 100), 0, 100);
            InstallProgressBar.Value = percent;
            ProgressPercent.Text = percent + "%";
            ProgressStage.Text = p.Stage;
            var size = p.BytesTotal > 0 ? $"{FormatBytes(p.BytesDone)} / {FormatBytes(p.BytesTotal)}" : "";
            var speed = p.BytesPerSecond > 0 ? $"  ·  {FormatBytes((long)p.BytesPerSecond)}/s" : "";
            ProgressDetail.Text = string.IsNullOrWhiteSpace(p.Detail)
                ? size + speed
                : p.Detail + "   " + size + speed;
        });

        try
        {
            if (_fabricMode)
            {
                var installed = await _state.Versions.InstallFabricAsync(_selected.Id, _selectedLoader!.Version,
                    progress, ct);
                _state.Settings.SelectedVersionId = installed.Id;
                await _state.RefreshVersionsAsync();
                _shell.Toast("Fabric 安装完成", $"{_selected.Id} · Fabric {_selectedLoader.Version}", ToastKind.Success);
            }
            else
            {
                await _state.Versions.InstallVanillaAsync(_selected, progress, ct);
                _state.Settings.SelectedVersionId = _selected.Id;
                await _state.RefreshVersionsAsync();
                _shell.Toast("安装完成", $"{_selected.Id} 已准备就绪，可以启动游戏。", ToastKind.Success);
            }

            InstallProgressBar.Value = 100;
            ProgressPercent.Text = "100%";
            ProgressStage.Text = "安装完成";
            await Task.Delay(500);
            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            _shell.Toast("下载已取消", "已下载的完整文件会被保留，下次可继续。", ToastKind.Info);
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            Log.Info($"下载取消：{ex.GetType().Name}");
            _shell.Toast("下载已取消", "已下载的完整文件会被保留，下次可继续。", ToastKind.Info);
        }
        catch (Exception ex)
        {
            Log.Error("安装游戏失败", ex);
            await _shell.ShowMessageAsync("安装失败", ex.Message);
        }
        finally
        {
            _installing = false;
            _installCts?.Dispose();
            _installCts = null;
            ProgressPanel.Visibility = Visibility.Collapsed;
            InstallButton.Visibility = Visibility.Visible;
            SetBusy(false);
            UpdateInstallButton();
        }
    }

    private void CancelInstall_Click(object sender, RoutedEventArgs e)
    {
        try { _installCts?.Cancel(); } catch { }
    }

    private void SetBusy(bool busy)
    {
        ModeSelector.IsEnabled = !busy;
        VersionList.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        SearchBox.IsEnabled = !busy;
        FilterCombo.IsEnabled = !busy && !_fabricMode;
        LoaderCombo.IsEnabled = !busy;
    }
}
