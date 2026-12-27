using System.Collections.ObjectModel;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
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
    private bool _filtering;
    private bool _installing;
    private DownloadSection _section = DownloadSection.Root;

    private enum DownloadSection { Root, Vanilla, Community, CommunityProject }

    /// <summary>社区相关视图（社区列表 / 项目详情）是否处于当前层级。</summary>
    private bool _communityMode => _section is DownloadSection.Community or DownloadSection.CommunityProject;
    private CancellationTokenSource? _detailCts;
    private CancellationTokenSource? _loaderCts;
    private string _loaderKind = "vanilla";
    private List<LoaderVersionInfo> _loaderOptions = new();
    private LoaderVersionInfo? _selectedLoader;
    private string _loaderKey = "";
    private readonly CommunityService _community = new();
    private readonly ObservableCollection<CommunityItem> _communityItems = new();
    private CommunityItem? _communitySelected;
    private List<CommunityFile> _communityFiles = new();
    private CommunityFile? _communityFile;
    private CancellationTokenSource? _communityFilesCts;
    private CancellationTokenSource? _dependencyCts;
    private string _communityGameVersion = "";
    private string _detailVersion = "";
    private int _communityOffset;
    private const int CommunityPageSize = 50;

    /// <summary>设置 → 下载 里的社区搜索开关（每次搜索时读取，修改后立即生效）。</summary>
    private CommunitySearchOptions CommunitySearchOptions()
        => new(_state.Settings.CommunityFuzzySearch, _state.Settings.CommunityChineseToEnglish);
    private bool _communityHasMore;

    public DownloadPage()
    {
        InitializeComponent();
        VersionList.ItemsSource = _rows;
        FilterCombo.SelectedIndex = 0;
        LoaderKindCombo.SelectedIndex = 0;
        RefreshCommunityFilters();
    }

    public async Task OnShownAsync()
    {
        SourceLabel.Text = _state.Settings.DownloadSource == "BMCLAPI" ? "BMCLAPI 镜像源" : "MOJANG 官方源";
        // 页面是缓存复用的，回来时按当前层级重新校正一次可见性，
        // 避免异步搜索 / 详情页残留把别的层盖上来。
        ApplySectionVisibility();
        BuildBreadcrumb();
        RefreshCommunityFilters();
        if (!_loaded) await LoadManifestAsync(false);
        else
        {
            await _state.RefreshVersionsAsync();
            ApplyFilter();
        }
        if (_section == DownloadSection.Community && _communityItems.Count == 0) await SearchCommunityAsync();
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
            RefreshCommunityFilters();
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
                return filter switch
                {
                    "all" => true,
                    "snapshot" => v.Type == "snapshot",
                    "april" => v.IsAprilFools,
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
                    DotBrush = new SolidColorBrush(version.IsAprilFools
                        ? ColorHelper.FromArgb(255, 0xF2, 0x8A, 0xC4)
                        : version.Type switch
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
        // 切换版本时也要丢掉上一个版本的加载器请求，否则它晚返回会用旧版本覆盖新的。
        _loaderCts?.Cancel();
        _detailCts = new CancellationTokenSource();
        var cts = _detailCts;
        var summary = _selected;
        if (summary is null)
        {
            ResetDetail();
            return;
        }

        PreviewVersion.Text = summary.Id;
        VersionDetailTitle.Text = summary.Id;
        DetailDate.Text = summary.ReleaseTime == default
            ? "—"
            : summary.ReleaseTime.ToLocalTime().ToString("yyyy年M月d日");
        DetailId.Text = summary.Id;
        DetailSize.Text = "正在计算…";
        DetailNote.Text = "正在读取版本元数据…";
        TypeBadgeText.Text = summary.TypeName;
        var color = summary.IsAprilFools
            ? ColorHelper.FromArgb(255, 0xF2, 0x8A, 0xC4)
            : summary.Type switch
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

        var failed = false;
        try
        {
            var detail = await _state.Versions.GetVersionDetailAsync(summary, cts.Token);
            if (cts.IsCancellationRequested || _selected?.Id != summary.Id) return;
            _detail = detail;
            var javaMajor = detail.JavaVersion?.MajorVersion ?? 8;
            JavaBadgeText.Text = $"JAVA {javaMajor}+";
            DetailSize.Text = FormatBytes(EstimateSize(detail));
            DetailNote.Text = "选择加载器后，会在同一次安装中补齐原版、加载器和运行库，不单独下载加载器。";
            await RefreshLoaderOptionsAsync(summary.Id, cts.Token);
            UpdateSuggestedVersionName();
            UpdateInstallButton();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            failed = true;
            if (cts.IsCancellationRequested) return;
            Log.Warn("读取版本详情失败", ex);
            DetailNote.Text = "无法读取版本详情：" + ex.Message;
            DetailSize.Text = "—";
            InstallButton.IsEnabled = false;
            InstallButton.Content = "无法安装";
        }
        finally
        {
            // 兜底：本次请求仍是当前请求、且没有进入错误态时，保证按钮不会停在"正在读取…"。
            if (!failed && ReferenceEquals(cts, _detailCts) && !cts.IsCancellationRequested)
                UpdateInstallButton();
        }
    }

    private async Task RefreshLoaderOptionsAsync(string gameVersion, CancellationToken ct)
    {
        // 记下发起时的加载器类型：等待期间用户可能又切了别的类型，
        // 旧请求晚返回时不能覆盖新选择。
        var kindAtStart = _loaderKind;
        _loaderOptions = new List<LoaderVersionInfo>();
        _selectedLoader = null;
        _loaderKey = "";
        LoaderVersionCombo.ItemsSource = null;
        LoaderVersionCombo.Visibility = _loaderKind == "vanilla" ? Visibility.Collapsed : Visibility.Visible;
        if (_loaderKind == "vanilla") return;

        LoaderVersionCombo.PlaceholderText = "正在获取加载器版本…";
        LoaderVersionCombo.IsEnabled = false;
        try
        {
            switch (_loaderKind)
            {
                case "fabric":
                {
                    var loaders = await _state.Versions.GetFabricLoadersAsync(gameVersion, ct);
                    _loaderOptions = loaders.Where(x => x.Loader is not null)
                        .OrderByDescending(x => x.Loader!.Stable)
                        .ThenByDescending(x => Version.TryParse(x.Loader!.Version.Split('+')[0], out var v)
                            ? v
                            : new Version(0, 0))
                        .Select(x => new LoaderVersionInfo
                        {
                            Version = x.Loader!.Version,
                            Label = $"Fabric {x.Loader.Version}" + (x.Loader.Stable ? "  ·  稳定版" : "  ·  测试版"),
                            Stable = x.Loader.Stable
                        }).Take(30).ToList();
                    break;
                }
                case "quilt":
                    _loaderOptions = await _state.Versions.GetQuiltLoadersAsync(gameVersion, ct);
                    break;
                case "forge":
                    _loaderOptions = await _state.Versions.GetForgeVersionsAsync(gameVersion, ct);
                    break;
                case "neoforge":
                    _loaderOptions = await _state.Versions.GetNeoForgeVersionsAsync(gameVersion, ct);
                    break;
            }

            if (ct.IsCancellationRequested) return;
            if (!string.Equals(_loaderKind, kindAtStart, StringComparison.Ordinal)) return;
            _selectedLoader = _loaderOptions.FirstOrDefault(x => x.Stable) ?? _loaderOptions.FirstOrDefault();
            LoaderVersionCombo.ItemsSource = _loaderOptions.Select(x => x.Label).ToList();
            LoaderVersionCombo.SelectedIndex = _selectedLoader is null ? -1 : 0;
            LoaderVersionCombo.IsEnabled = _loaderOptions.Count > 0;
            LoaderVersionCombo.PlaceholderText = _loaderOptions.Count == 0
                ? "该版本没有可用的加载器"
                : "选择加载器版本";
            _loaderKey = gameVersion + "|" + _loaderKind;
            UpdateSuggestedVersionName();
            UpdateInstallButton();
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            LoaderVersionCombo.PlaceholderText = "加载器列表获取失败";
            Log.Warn($"获取 {_loaderKind} 加载器失败", ex);
            UpdateInstallButton();
        }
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
        if (_loaderKind != "vanilla")
        {
            InstallButton.Content = _loaderKind switch
            {
                "fabric" => "安装 Fabric",
                "quilt" => "安装 Quilt",
                "forge" => "安装 Forge",
                "neoforge" => "安装 NeoForge",
                _ => "下载并安装"
            };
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
        VersionDetailTitle.Text = "选择一个版本";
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

    private async void LoaderKindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded) return;
        // 先记录选择：即使还没选中版本，用户选的加载器类型也要保留，
        // 否则此时切到 Fabric、再选版本，内部仍是 vanilla，最后装成原版。
        _loaderKind = (LoaderKindCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "vanilla";
        if (_selected is null) return;
        // 只取消上一次的加载器列表请求。不能取消正在进行的版本详情请求，
        // 否则详情永远加载不出来，"安装"按钮会一直停在"正在读取…"。
        _loaderCts?.Cancel();
        _loaderCts?.Dispose();
        _loaderCts = new CancellationTokenSource();
        await RefreshLoaderOptionsAsync(_selected.Id, _loaderCts.Token);
        UpdateSuggestedVersionName();
        UpdateInstallButton();
    }

    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loaded) ApplyFilter();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loaded) ApplyFilter();
    }

    private void LoaderVersionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var index = LoaderVersionCombo.SelectedIndex;
        if (index >= 0 && index < _loaderOptions.Count)
        {
            _selectedLoader = _loaderOptions[index];
            UpdateSuggestedVersionName();
            UpdateInstallButton();
        }
    }

    private void UpdateSuggestedVersionName()
    {
        if (_selected is null) return;
        var version = _selectedLoader?.Version ?? "";
        var suffix = _loaderKind switch
        {
            "fabric" => $"-Fabric_{version}",
            "quilt" => $"-Quilt_{version}",
            "forge" => $"-Forge_{version}",
            "neoforge" => $"-NeoForge_{version}",
            _ => ""
        };
        VersionNameBox.Text = _selected.Id + suffix;
    }

    // ---------------- 页面层级导航：Windows 设置风格面包屑（下载游戏 > 原版 / 社区 / 项目名） ----------------

    private void RootVanilla_Click(object sender, RoutedEventArgs e) => _ = GoToSectionAsync(DownloadSection.Vanilla);

    private void RootCommunity_Click(object sender, RoutedEventArgs e) => _ = GoToSectionAsync(DownloadSection.Community);

    private void Breadcrumb_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string tag) return;
        DownloadSection? target = tag switch
        {
            "root" => DownloadSection.Root,
            "vanilla" => DownloadSection.Vanilla,
            "community" => DownloadSection.Community,
            _ => null
        };
        if (target is null || target == _section) return;
        _ = GoToSectionAsync(target.Value);
    }

    private async Task GoToSectionAsync(DownloadSection section)
    {
        var previous = _section;
        _section = section;
        if (previous == DownloadSection.CommunityProject && section != DownloadSection.CommunityProject)
            ResetCommunityDetailState();
        ApplySectionVisibility();
        BuildBreadcrumb();
        AnimateIn(CurrentSectionElement());
        if (section == DownloadSection.Community && _communityItems.Count == 0)
            await SearchCommunityAsync();
        else if (section == DownloadSection.Vanilla && !_loaded)
            await LoadManifestAsync(false);
    }

    private FrameworkElement CurrentSectionElement() => _section switch
    {
        DownloadSection.Root => RootView,
        DownloadSection.Vanilla => VanillaContent,
        DownloadSection.Community => CommunityView,
        _ => CommunityDetailView
    };

    /// <summary>
    /// 按当前层级统一设置四个视图（根列表 / 原版 / 社区列表 / 社区项目详情）的可见性。
    /// 只有这里和打开项目详情时能改这几个 Visibility —— 异步搜索回来时不能强行盖页。
    /// </summary>
    private void ApplySectionVisibility()
    {
        RootView.Visibility = _section == DownloadSection.Root ? Visibility.Visible : Visibility.Collapsed;
        VanillaContent.Visibility = _section == DownloadSection.Vanilla ? Visibility.Visible : Visibility.Collapsed;
        CommunityView.Visibility = _section == DownloadSection.Community ? Visibility.Visible : Visibility.Collapsed;
        CommunityDetailView.Visibility = _section == DownloadSection.CommunityProject ? Visibility.Visible : Visibility.Collapsed;
        VanillaToolbar.Visibility = _section == DownloadSection.Vanilla ? Visibility.Visible : Visibility.Collapsed;
        HeaderTools.Visibility = _section == DownloadSection.Vanilla ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 重建面包屑：「下载游戏 › 原版」「下载游戏 › 社区」「下载游戏 › 社区 › 项目名」。
    /// 当前级是普通文本；前面的每一级都是可点击按钮（点击即回退到该层级），没有单独的返回按钮。
    /// </summary>
    private void BuildBreadcrumb()
    {
        BreadcrumbBar.Children.Clear();
        var crumbs = new List<(string Label, string? Tag)>();
        switch (_section)
        {
            case DownloadSection.Root:
                crumbs.Add(("下载游戏", null));
                break;
            case DownloadSection.Vanilla:
                crumbs.Add(("下载游戏", "root"));
                crumbs.Add(("原版", null));
                break;
            case DownloadSection.Community:
                crumbs.Add(("下载游戏", "root"));
                crumbs.Add(("社区", null));
                break;
            case DownloadSection.CommunityProject:
                crumbs.Add(("下载游戏", "root"));
                crumbs.Add(("社区", "community"));
                var projectName = _communitySelected?.Name ?? "项目";
                if (projectName.Length > 24) projectName = projectName[..24] + "…";
                crumbs.Add((projectName, null));
                break;
        }

        for (var i = 0; i < crumbs.Count; i++)
        {
            var (label, tag) = crumbs[i];
            var isCurrent = i == crumbs.Count - 1;
            if (isCurrent)
            {
                BreadcrumbBar.Children.Add(new TextBlock
                {
                    Text = label, FontSize = 26, FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 2)
                });
            }
            else
            {
                var button = new Button
                {
                    Content = label, Tag = tag, FontSize = 26, FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(6, 0, 6, 2), MinWidth = 0, MinHeight = 0,
                    Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center
                };
                ToolTipService.SetToolTip(button, "返回" + label);
                button.Click += Breadcrumb_Click;
                BreadcrumbBar.Children.Add(button);
            }
            if (!isCurrent)
            {
                BreadcrumbBar.Children.Add(new FontIcon
                {
                    Glyph = "\uE76C", FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                    Margin = new Thickness(4, 5, 4, 0)
                });
            }
        }
    }

    private void ResetCommunityDetailState()
    {
        DetailFileList.SelectedIndex = -1;
        DetailFilesSource.Source = null;
        DetailVersionBar.Children.Clear();
        _detailVersion = "";
        _communityFile = null;
        DetailDownloadButton.IsEnabled = false;
        DetailDependencyText.Text = "";
    }
    /// <summary>取消后清理：删除 .part 残片；目标文件若是本次新建的也一并删除（原有文件不动）。</summary>
    private static void DeletePartialDownload(string? path, bool existedBefore)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path + ".part")) File.Delete(path + ".part");
        }
        catch (Exception ex)
        {
            Log.Warn("删除下载残片失败", ex);
        }
        if (existedBefore) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Warn("删除未完成的下载文件失败", ex);
        }
    }

    private async void CommunityFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CommunityView.Visibility != Visibility.Visible) return;
        await SearchCommunityAsync();
    }

    private void RefreshCommunityFilters()
    {
        var versions = _all.Where(x => x.Type == "release").Select(x => MajorVersion(x.Id))
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (versions.Count == 0)
            versions = _state.InstalledVersions
                .Select(x => string.IsNullOrWhiteSpace(x.InheritsFrom) ? x.Id : x.InheritsFrom)
                .Select(MajorVersion).Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        RefreshCommunityVersionChips(versions);
    }

    private static string MajorVersion(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Contains('w') || id.Contains("pre", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("rc", StringComparison.OrdinalIgnoreCase) || id.StartsWith("b", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("a", StringComparison.OrdinalIgnoreCase)) return "";
        var parts = id.TrimStart('v').Split('.');
        if (parts.Length < 2) return "";
        return parts[0] + "." + parts[1];
    }

    private void RefreshCommunityVersionChips(List<string> versions)
    {
        CommunityVersionBar.Children.Clear();
        var values = new List<string> { "" };
        values.AddRange(versions);
        if (!values.Contains(_communityGameVersion)) _communityGameVersion = "";
        StackPanel? row = null;
        foreach (var value in values)
        {
            if (row is null || row.Children.Count >= 6)
            {
                row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                CommunityVersionBar.Children.Add(row);
            }
            var selected = value == _communityGameVersion;
            var button = new Button
            {
                Content = string.IsNullOrEmpty(value) ? "全部" : value,
                Tag = value,
                FontSize = 10.5,
                Padding = new Thickness(9, 2, 9, 2),
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(0),
                Style = selected ? (Style)Application.Current.Resources["AccentButtonStyle"] : null
            };
            button.Click += CommunityVersionChip_Click;
            row.Children.Add(button);
        }
    }

    private void CommunityVersionBar_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer scroll) return;
        var delta = e.GetCurrentPoint(scroll).Properties.MouseWheelDelta;
        scroll.ChangeView(Math.Max(0, scroll.HorizontalOffset - delta), null, null, true);
        e.Handled = true;
    }

    private async void CommunityVersionChip_Click(object sender, RoutedEventArgs e)
    {
        _communityGameVersion = (sender as Button)?.Tag as string ?? "";
        RefreshCommunityFilters();
        await SearchCommunityAsync();
    }

    private async void CommunitySearch_Click(object sender, RoutedEventArgs e) => await SearchCommunityAsync();

    private async Task SearchCommunityAsync()
    {
        CommunitySearchButton.IsEnabled = false;
        CommunityStatus.Visibility = Visibility.Visible;
        CommunityStatus.Text = "正在搜索…";
        CommunityScroll.Visibility = Visibility.Collapsed;
        try
        {
            var source = (CommunitySourceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "modrinth";
            var type = (CommunityTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "mod";
            var game = _communityGameVersion;
            var loader = (CommunityLoaderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            var items = await _community.SearchAsync(source, type, CommunitySearchBox.Text.Trim(),
                string.IsNullOrWhiteSpace(game) ? null : game, string.IsNullOrWhiteSpace(loader) ? null : loader,
                0, CommunityPageSize, options: CommunitySearchOptions());
            // 搜索回来时用户可能已离开社区列表（原版 / 根 / 项目详情）→ 只丢弃 UI 更新，不改可见性。
            if (_section != DownloadSection.Community) return;
            _communityItems.Clear();
            _communityFile = null;
            _communityFiles = new List<CommunityFile>();
            CommunityFileCombo.ItemsSource = null;
            CommunityFileCombo.IsEnabled = false;
            CommunityDownloadButton.IsEnabled = false;
            DetailDownloadButton.IsEnabled = false;
            CommunityDependencyText.Text = "";
            DetailDependencyText.Text = "";
            DetailVersionBar.Children.Clear();
            foreach (var item in items) _communityItems.Add(item);
            _communityOffset = items.Count;
            _communityHasMore = items.Count >= CommunityPageSize;
            RenderCommunityCards();
            CommunityStatus.Text = items.Count == 0 ? "没有找到结果。" : $"已加载 {_communityItems.Count} 个结果";
            CommunityStatus.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CommunityScroll.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            CommunityMoreButton.Visibility = _communityHasMore ? Visibility.Visible : Visibility.Collapsed;
            if (items.Count == 0)
            {
                CommunityDetailName.Text = "选择一个项目";
                CommunityDetailMeta.Text = "";
                CommunityDetailDescription.Text = "";
                CommunityFileText.Text = "";
                CommunityDownloadButton.IsEnabled = false;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("社区内容搜索失败", ex);
            CommunityStatus.Visibility = Visibility.Visible;
            CommunityStatus.Text = ex.Message;
        }
        finally
        {
            CommunitySearchButton.IsEnabled = true;
        }
    }

    private void RenderCommunityCards()
    {
        CommunityLeft.ItemsSource = _communityItems.Where((_, index) => index % 2 == 0).ToList();
        CommunityRight.ItemsSource = _communityItems.Where((_, index) => index % 2 == 1).ToList();
    }

    private void CommunityScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (CommunityScroll.ActualWidth <= 0) return;
        CommunityCardsGrid.Width = Math.Max(0, CommunityScroll.ActualWidth - 18);
    }

    private async void CommunityMore_Click(object sender, RoutedEventArgs e)
    {
        if (CommunityView.Visibility != Visibility.Visible) return;
        CommunityMoreButton.IsEnabled = false;
        try
        {
            var source = (CommunitySourceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "modrinth";
            var type = (CommunityTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "mod";
            var loader = (CommunityLoaderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            var items = await _community.SearchAsync(source, type, CommunitySearchBox.Text.Trim(),
                string.IsNullOrWhiteSpace(_communityGameVersion) ? null : _communityGameVersion,
                string.IsNullOrWhiteSpace(loader) ? null : loader, _communityOffset, CommunityPageSize,
                options: CommunitySearchOptions());
            foreach (var item in items.Where(x => _communityItems.All(y => y.Id != x.Id)))
                _communityItems.Add(item);
            _communityOffset += items.Count;
            _communityHasMore = items.Count >= CommunityPageSize;
            RenderCommunityCards();
            CommunityStatus.Text = $"已加载 {_communityItems.Count} 个结果";
            CommunityStatus.Visibility = Visibility.Collapsed;
            CommunityMoreButton.Visibility = _communityHasMore ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Log.Warn("加载更多社区内容失败", ex);
            _shell.Toast("加载更多失败", ex.Message, ToastKind.Error);
        }
        finally
        {
            CommunityMoreButton.IsEnabled = true;
        }
    }

    private void CommunitySearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        CommunitySearch_Click(sender, new RoutedEventArgs());
    }

    private async void CommunityCard_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CommunityItem item) return;
        await OpenCommunityProjectAsync(item);
    }

    private async Task OpenCommunityProjectAsync(CommunityItem item)
    {
        _communitySelected = item;
        CommunityDetailName.Text = item.Name;
        CommunityDetailMeta.Text = item.Meta + "  ·  " + item.Author;
        CommunityDetailDescription.Text = item.Description;
        DetailTitle.Text = item.Name;
        DetailIconLetter.Text = string.IsNullOrWhiteSpace(item.Name) ? "M" : item.Name[..1].ToUpperInvariant();
        DetailMeta.Text = string.Join("  ·  ", new[]
        {
            item.Compatibility, item.Downloads >= 1_000_000 ? $"{item.Downloads / 1_000_000d:0.0}M 下载" :
                item.Downloads >= 1_000 ? $"{item.Downloads / 1_000d:0.0}K 下载" : $"{item.Downloads} 下载",
            item.UpdatedText, item.SourceLabel
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        DetailDescription.Text = item.Description;
        DetailTags.ItemsSource = item.Tags;
        DetailProjectButton.Content = item.Source == "curseforge" ? "转到 CurseForge" : "转到 Modrinth";
        DetailProjectButton.Tag = item.PageUrl;
        DetailProjectButton.IsEnabled = !string.IsNullOrWhiteSpace(item.PageUrl);
        _section = DownloadSection.CommunityProject;
        ApplySectionVisibility();
        BuildBreadcrumb();
        AnimateIn(CommunityDetailView);
        await LoadCommunityFilesAsync(item);
    }

    private void DetailProject_Click(object sender, RoutedEventArgs e)
    {
        if (DetailProjectButton.Tag is string url && !string.IsNullOrWhiteSpace(url))
            OpenUrl(url);
    }

    private void DetailWiki_Click(object sender, RoutedEventArgs e)
    {
        if (_communitySelected is null) return;
        OpenUrl("https://search.mcmod.cn/s?key=" + Uri.EscapeDataString(_communitySelected.Name));
    }

    private void DetailCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_communitySelected is null) return;
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(_communitySelected.Name);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        _shell.Toast("已复制", _communitySelected.Name, ToastKind.Success);
    }

    private static void AnimateIn(FrameworkElement element)
    {
        element.Opacity = 0;
        var transform = element.RenderTransform as TranslateTransform ?? new TranslateTransform();
        element.RenderTransform = transform;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var slide = new DoubleAnimation
        {
            From = 18, To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(fade);
        storyboard.Children.Add(slide);
        storyboard.Begin();
    }

    private static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private async Task LoadCommunityFilesAsync(CommunityItem item)
    {
        _communityFilesCts?.Cancel();
        _communityFilesCts = new CancellationTokenSource();
        var ct = _communityFilesCts.Token;
        _communityFiles = new List<CommunityFile>();
        _communityFile = null;
        CommunityFileCombo.ItemsSource = null;
        CommunityFileCombo.IsEnabled = false;
        CommunityDownloadButton.IsEnabled = false;
        CommunityFileText.Text = "正在读取文件版本…";
        try
        {
            var game = _communityGameVersion;
            var loader = (CommunityLoaderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            var files = await _community.GetFilesAsync(item,
                string.IsNullOrWhiteSpace(game) ? null : game,
                string.IsNullOrWhiteSpace(loader) ? null : loader, ct);
            if (ct.IsCancellationRequested) return;
            _communityFiles = files;
            CommunityFileCombo.ItemsSource = files.Select(x => x.Label).ToList();
            CommunityFileCombo.SelectedIndex = -1;
            CommunityFileCombo.IsEnabled = files.Count > 0;
            CommunityFileText.Text = files.Count == 0
                ? "没有找到与当前版本/加载器匹配的文件。"
                : $"共 {files.Count} 个文件版本，请选择；不会自动选择最新版。";
            DetailFileList.SelectedIndex = -1;
            _detailVersion = "";
            BuildDetailVersionChips(files);
            BuildDetailGroups();
            DetailStatus.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            Log.Warn("获取社区文件版本失败", ex);
            CommunityFileText.Text = ex.Message;
        }
    }

    private void BuildDetailVersionChips(List<CommunityFile> files)
    {
        DetailVersionBar.Children.Clear();
        var versions = files.SelectMany(x => x.GameVersions).Select(MajorVersion)
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var values = new List<string> { "" };
        values.AddRange(versions);
        StackPanel? row = null;
        foreach (var value in values)
        {
            if (row is null || row.Children.Count >= 7)
            {
                row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                DetailVersionBar.Children.Add(row);
            }
            var selected = value == _detailVersion;
            var button = new Button
            {
                Content = string.IsNullOrEmpty(value) ? "全部" : value,
                Tag = value,
                FontSize = 10.5,
                Padding = new Thickness(9, 2, 9, 2),
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(0),
                Style = selected ? (Style)Application.Current.Resources["AccentButtonStyle"] : null
            };
            button.Click += DetailVersionChip_Click;
            row.Children.Add(button);
        }
    }

    private void DetailVersionChip_Click(object sender, RoutedEventArgs e)
    {
        _detailVersion = (sender as Button)?.Tag as string ?? "";
        BuildDetailVersionChips(_communityFiles);
        BuildDetailGroups();
    }

    private void BuildDetailGroups()
    {
        var filtered = _communityFiles.Where(file =>
            string.IsNullOrWhiteSpace(_detailVersion) ||
            file.GameVersions.Any(x => x.Equals(_detailVersion, StringComparison.OrdinalIgnoreCase) ||
                                       x.StartsWith(_detailVersion + ".", StringComparison.OrdinalIgnoreCase))).ToList();
        var groups = filtered
            .GroupBy(file =>
            {
                var loader = string.IsNullOrWhiteSpace(file.LoaderText) ? "原版" : file.LoaderText;
                var version = string.IsNullOrWhiteSpace(_detailVersion)
                    ? MajorVersion(file.GameVersions.FirstOrDefault() ?? "")
                    : _detailVersion;
                return string.Join(" ", new[] { loader, version }.Where(x => !string.IsNullOrWhiteSpace(x)));
            })
            .OrderByDescending(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var group = new CommunityFileGroup(g.Key);
                group.AddRange(g.OrderByDescending(x => x.Published ?? DateTime.MinValue));
                return group;
            }).ToList();
        DetailFilesSource.Source = groups;
        DetailStatus.Text = groups.Count == 0 ? "没有匹配的文件版本。" : "";
        DetailStatus.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void CommunityFileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var index = CommunityFileCombo.SelectedIndex;
        var file = index >= 0 && index < _communityFiles.Count ? _communityFiles[index] : null;
        await SelectCommunityFileAsync(file);
    }

    private async void DetailFileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        await SelectCommunityFileAsync(DetailFileList.SelectedItem as CommunityFile);
    }

    private async Task SelectCommunityFileAsync(CommunityFile? file)
    {
        _communityFile = file;
        CommunityDownloadButton.IsEnabled = false;
        DetailDownloadButton.IsEnabled = false;
        CommunityDependencyText.Text = "";
        DetailDependencyText.Text = "";
        if (file is null) return;

        var game = _communityGameVersion;
        var loader = (CommunityLoaderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var gameMatches = string.IsNullOrWhiteSpace(game) || file.GameVersions.Count == 0 ||
                          file.GameVersions.Any(x =>
                              x.Equals(game, StringComparison.OrdinalIgnoreCase) ||
                              x.StartsWith(game + ".", StringComparison.OrdinalIgnoreCase));
        if (!gameMatches)
        {
            CommunityFileText.Text = $"该文件不支持游戏版本 {game}，请换一个文件。";
            return;
        }
        if (!string.IsNullOrWhiteSpace(loader) && file.Loaders.Count > 0 &&
            !file.Loaders.Contains(loader, StringComparer.OrdinalIgnoreCase))
        {
            CommunityFileText.Text = $"该文件不支持 {loader} 加载器，请换一个文件。";
            return;
        }
        if (string.IsNullOrWhiteSpace(file.Url))
        {
            CommunityFileText.Text = "该文件没有可用的下载地址。";
            return;
        }
        CommunityFileText.Text = $"已选择：{file.Version} · {file.FileName}";
        CommunityDownloadButton.IsEnabled = true;
        DetailDownloadButton.IsEnabled = true;
        await LoadDependencyHintsAsync(file);
    }

    private async Task LoadDependencyHintsAsync(CommunityFile file)
    {
        _dependencyCts?.Cancel();
        _dependencyCts = new CancellationTokenSource();
        var ct = _dependencyCts.Token;
        if (file.Dependencies.Count == 0)
        {
            CommunityDependencyText.Text = "无必需前置。";
            DetailDependencyText.Text = "无必需前置。";
            return;
        }
        CommunityDependencyText.Text = "正在检查前置…";
        DetailDependencyText.Text = "正在检查前置…";
        try
        {
            var dependencies = await _community.ResolveDependencyNamesAsync(file, ct);
            if (ct.IsCancellationRequested) return;
            var text = dependencies.Count == 0
                ? "无必需前置。"
                : $"必需前置 {dependencies.Count} 项：{string.Join("、", dependencies.Select(x => x.Name))}";
            CommunityDependencyText.Text = text;
            DetailDependencyText.Text = text;
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested)
            {
                var text = $"有 {file.Dependencies.Count} 项必需前置，名称获取失败。";
                CommunityDependencyText.Text = text;
                DetailDependencyText.Text = text;
            }
        }
    }

    private async void CommunityDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_communitySelected is null) return;
        if (_communityFile is null)
        {
            _shell.Toast("请选择文件版本", "下载前需要先选择具体文件，不会自动选最新版。", ToastKind.Info);
            return;
        }
        var item = _communitySelected;
        var file = _communityFile;
        // 取消时用来清理：本次下载的目标文件，以及它在开始前是否已存在。
        string? downloadedPath = null;
        var existedBefore = false;
        // 整合包导入会在 versions/ 下新建目录，取消时要清掉半成品。
        var versionDirsBefore = _state.Versions.SnapshotVersionDirectories();
        var task = _shell.ShowTaskProgress("正在下载社区内容", cancelable: true, "正在准备下载…");
        CommunityDownloadButton.IsEnabled = false;
        try
        {
            var fileName = Path.GetFileName(string.IsNullOrWhiteSpace(file.FileName)
                ? new Uri(file.Url).LocalPath
                : file.FileName);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = item.Name + ".jar";

            if (item.Type == "modpack")
            {
                var temp = Path.Combine(ConfigService.CacheDirectory, "modpacks",
                    Path.ChangeExtension(fileName, ".mrpack"));
                Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
                downloadedPath = temp;
                task.Report("下载整合包", 20, fileName);
                await HttpService.DownloadFileAsync(file.Url, temp, null, task.Token);
                task.Report("导入整合包", 60, "正在创建独立版本…");
                var installed = await _state.Versions.ImportModpackAsync(temp, null, task.Token);
                await _state.RefreshVersionsAsync();
                task.Complete("整合包已导入", $"{installed.DisplayName} 已创建为独立版本。");
                _shell.Toast("整合包已导入", installed.DisplayName, ToastKind.Success);
            }
            else
            {
                var folder = item.Type switch
                {
                    "resourcepack" => "resourcepacks",
                    "shader" => "shaderpacks",
                    "datapack" => "datapacks",
                    _ => "mods"
                };
                var targetDir = Path.Combine(_state.Settings.GameDirectory, folder);
                Directory.CreateDirectory(targetDir);
                var target = Path.Combine(targetDir, fileName);
                downloadedPath = target;
                existedBefore = File.Exists(target);
                task.Report("下载中", 20, fileName);
                await HttpService.DownloadFileAsync(file.Url, target, null, task.Token);
                task.Complete("下载完成", $"{fileName} 已保存到 {folder}。");
                _shell.Toast("下载完成", $"{fileName} 已保存到 {folder}。", ToastKind.Success);
            }
        }
        catch (OperationCanceledException)
        {
            task.Hide();
            DeletePartialDownload(downloadedPath, existedBefore);
            var cleaned = _state.Versions.CleanupIncompleteVersions(versionDirsBefore);
            _shell.Toast("下载已取消", cleaned > 0
                ? $"已删除本次下载的内容，并清理了 {cleaned} 个未完成的版本目录。"
                : "已删除本次下载的内容。", ToastKind.Info);
            await _state.RefreshVersionsAsync(force: true);
        }
        catch (Exception ex)
        {
            Log.Error("下载社区内容失败", ex);
            task.Fail($"下载失败：{ex.Message}", () =>
            {
                CommunityDownload_Click(this, new RoutedEventArgs());
                return Task.CompletedTask;
            });
            _shell.Toast("下载失败", "已下载的部分会保留，可在「任务列表」里点继续。", ToastKind.Error);
        }
        finally
        {
            CommunityDownloadButton.IsEnabled = _communityFile is not null;
            DetailDownloadButton.IsEnabled = _communityFile is not null;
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
        if (_loaderKind != "vanilla" && _selectedLoader is null)
        {
            _shell.Toast("尚未选择加载器版本", "请先选择要安装的加载器版本。", ToastKind.Info);
            return;
        }
        // 重入守卫必须在第一个 await 之前占位，否则快速双击"重新安装"会启动两次安装。
        _installing = true;
        if (_loaderKind == "vanilla" && _state.InstalledVersions.Any(x =>
                x.Id.Equals(_selected.Id, StringComparison.OrdinalIgnoreCase) && x.Loader == "原版"))
        {
            var again = await _shell.ConfirmAsync("重新安装版本",
                $"“{_selected.Id}”已经安装。重新安装会校验并补全缺失文件，已存在的文件不会重复下载。",
                "继续安装");
            if (!again)
            {
                _installing = false;
                return;
            }
        }

        InstallButton.Visibility = Visibility.Collapsed;
        var loaderLabel = _loaderKind == "vanilla" ? "" :
            _loaderKind switch
            {
                "fabric" => "Fabric",
                "quilt" => "Quilt",
                "forge" => "Forge",
                "neoforge" => "NeoForge",
                _ => _loaderKind
            };
        // 记录本次安装的目标版本：重试时必须还装同一个，不能跟随用户后来的选择。
        var installTarget = _selected?.Id;
        // 记录开始前的版本目录：取消时据此删除本次产生的半成品版本（已存在的版本不动）。
        var versionDirsBefore = _state.Versions.SnapshotVersionDirectories();

        var title = _loaderKind == "vanilla"
            ? $"正在下载 {installTarget}"
            : $"正在安装 {loaderLabel} · {installTarget}";
        var task = _shell.ShowTaskProgress(title, cancelable: true, "正在准备…");
        var ct = task.Token;

        var progress = new Progress<InstallProgress>(p =>
        {
            var percent = Math.Clamp((int)Math.Round(p.Fraction * 100), 0, 100);
            var size = p.BytesTotal > 0 ? $"{FormatBytes(p.BytesDone)} / {FormatBytes(p.BytesTotal)}" : "";
            var speed = p.BytesPerSecond > 0 ? $"  ·  {FormatBytes((long)p.BytesPerSecond)}/s" : "";
            var detail = string.IsNullOrWhiteSpace(p.Detail)
                ? size + speed
                : p.Detail + "   " + size + speed;
            task.Report(p.Stage, percent, detail);
        });

        // 用局部引用：字段的可空性在 await 之后不再被编译器跟踪。
        var version = _selected!;
        try
        {
            InstalledVersion? installed = null;
            switch (_loaderKind)
            {
                case "fabric":
                    installed = await _state.Versions.InstallFabricAsync(version.Id, _selectedLoader!.Version,
                        progress, ct);
                    break;
                case "quilt":
                    installed = await _state.Versions.InstallQuiltAsync(version.Id, _selectedLoader!.Version,
                        progress, ct);
                    break;
                case "forge":
                    installed = await _state.Versions.InstallForgeAsync(version, _selectedLoader!.Version,
                        progress, ct);
                    break;
                case "neoforge":
                    installed = await _state.Versions.InstallNeoForgeAsync(version, _selectedLoader!.Version,
                        progress, ct);
                    break;
                default:
                    await _state.Versions.InstallVanillaAsync(version, progress, ct);
                    break;
            }

            var source = installed
                         ?? _state.InstalledVersions.FirstOrDefault(x =>
                             x.Id.Equals(version.Id, StringComparison.OrdinalIgnoreCase))
                         ?? (await _state.Versions.ScanInstalledAsync())
                         .FirstOrDefault(x => x.Id.Equals(version.Id, StringComparison.OrdinalIgnoreCase));
            var customName = VersionNameBox.Text.Trim();
            if (source is not null && !string.IsNullOrWhiteSpace(customName) &&
                !customName.Equals(source.Id, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    installed = await _state.Versions.CreateAliasAsync(source, customName,
                        string.IsNullOrWhiteSpace(loaderLabel) ? "原版" : loaderLabel,
                        _selectedLoader?.Version ?? "");
                }
                catch (Exception ex)
                {
                    Log.Warn("创建自定义版本名称失败", ex);
                    _shell.Toast("版本名称未应用", ex.Message, ToastKind.Info);
                }
            }

            _state.Settings.SelectedVersionId = installed?.Id ?? version.Id;
            await _state.RefreshVersionsAsync();
            var detailText = installed is null
                ? $"{version.Id} 已准备就绪，可以启动游戏。"
                : $"{installed.DisplayName} 已准备就绪，可以启动游戏。";
            task.Complete("安装完成", detailText);
            _shell.Toast("安装完成", detailText, ToastKind.Success);
            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            task.Hide();
            var removed = _state.Versions.CleanupIncompleteVersions(versionDirsBefore);
            ApplyFilter();
            _shell.Toast("下载已取消", removed > 0
                ? $"已删除本次未完成的内容（{removed} 个版本目录）。"
                : "已取消，没有产生可清理的内容。", ToastKind.Info);
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            Log.Info($"下载取消：{ex.GetType().Name}");
            task.Hide();
            var removed = _state.Versions.CleanupIncompleteVersions(versionDirsBefore);
            ApplyFilter();
            _shell.Toast("下载已取消", removed > 0
                ? $"已删除本次未完成的内容（{removed} 个版本目录）。"
                : "已取消，没有产生可清理的内容。", ToastKind.Info);
        }
        catch (InstallInProgressException ex)
        {
            // 重复安装：尚未启动任何下载，直接明确告诉用户，而不是报“网络失败”。
            Log.Info($"未开始安装：{ex.Message}");
            task.Fail($"未开始安装：{ex.Message}");
            _shell.Toast("未开始安装", ex.Message, ToastKind.Info);
        }
        catch (Exception ex)
        {
            var busy = InstallErrors.IsFileBusy(ex);
            Log.Warn(busy ? "安装失败（文件被其他任务占用）" : "安装游戏失败", ex);
            // 不再弹模态框：失败原因留在任务列表，已下载的文件保留，可直接点「继续」重试。
            task.Fail($"安装失败：{ex.Message}", () =>
            {
                if (!string.Equals(_selected?.Id, installTarget, StringComparison.OrdinalIgnoreCase))
                {
                    _shell.Toast("安装目标已变化", "请在版本列表重新选择要安装的版本。", ToastKind.Info);
                    return Task.CompletedTask;
                }
                Install_Click(this, new RoutedEventArgs());
                return Task.CompletedTask;
            });
            _shell.Toast(busy ? "文件被占用" : "安装失败",
                busy ? ex.Message : "已下载的文件会保留，可在「任务列表」里点继续。",
                busy ? ToastKind.Info : ToastKind.Error);
        }
        finally
        {
            _installing = false;
            InstallButton.Visibility = Visibility.Visible;
            UpdateInstallButton();
        }
    }
}
