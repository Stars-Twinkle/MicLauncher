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
        // 每次都重新探测磁盘：用户可能在资源管理器里直接删过版本目录。
        await _state.RefreshVersionsAsync(force: true);
        Rebuild();
    }

    private void Rebuild()
    {
        var versions = _state.InstalledVersions.ToList();
        CountText.Text = $"{versions.Count} 个";
        SummaryText.Text = versions.Count == 0
            ? "尚未安装游戏版本，前往下载页开始。"
            : $"共 {versions.Count} 个版本，游戏目录：{_state.Settings.GameDirectory}";

        // 让"装好的版本不见了"有个明确原因，而不是只在日志里。
        var skipped = _state.Versions.SkippedVersions;
        if (skipped.Count > 0)
        {
            var names = string.Join("、", skipped.Take(3));
            if (skipped.Count > 3) names += " 等";
            SummaryText.Text += $"；另有 {skipped.Count} 个版本因不完整被隐藏：{names}（重新安装该版本可修复）";
        }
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
        var version = _selected;
        var root = _state.Settings.GameDirectory;
        var versionDir = _state.Versions.VersionDirectory(version.Id);
        var selected = new HashSet<string>(SelectedResources(version.Id), StringComparer.OrdinalIgnoreCase);

        // Mod 元数据要读 jar，文件多时放后台线程，避免对话框弹出前卡住 UI。
        var mods = await Task.Run(() => ReadModMetadata(root, versionDir));

        var tertiary = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
        var critical = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];

        var panel = new StackPanel { Spacing = 6, MinWidth = 460 };
        panel.Children.Add(new TextBlock
        {
            Text = "「已在版本内」是这个版本目录里现有的资源，取消勾选会把它从该版本删除；" +
                   "「全局目录」里的资源勾选后会复制进这个版本。全局 mods / resourcepacks 等目录的原文件始终不会被删除。",
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = tertiary
        });

        var boxes = new List<CheckBox>();
        // 记录"版本目录内已有"的项：它们默认勾选，取消即从版本内删除。
        var localTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var categories = new[]
        {
            ("mods", "Mod", "*.jar"),
            ("resourcepacks", "资源包", "*.zip"),
            ("shaderpacks", "光影包", "*.zip"),
            ("datapacks", "数据包", "*.zip")
        };

        var dependentsOf = BuildDependentsIndex(mods);

        foreach (var (folder, title, pattern) in categories)
        {
            var globalDir = Path.Combine(root, folder);
            var localDir = Path.Combine(versionDir, folder);

            var localFiles = SafeEnumerateFiles(localDir, pattern);
            var localDirs = SafeEnumerateDirectories(localDir);
            var localNames = localFiles.Select(Path.GetFileName).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var localDirNames = localDirs.Select(Path.GetFileName).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // 已经复制/导入到版本目录的项不再在"全局目录"里重复列出。
            var globalFiles = SafeEnumerateFiles(globalDir, pattern)
                .Where(f => !localNames.Contains(Path.GetFileName(f))).ToList();
            var globalDirs = SafeEnumerateDirectories(globalDir)
                .Where(d => !localDirNames.Contains(Path.GetFileName(d))).ToList();

            if (localFiles.Count + localDirs.Count + globalFiles.Count + globalDirs.Count == 0) continue;

            AddSectionHeader(panel, title);

            if (localFiles.Count + localDirs.Count > 0)
            {
                AddSubHeader(panel, $"已在版本内（{localFiles.Count + localDirs.Count}）");
                foreach (var file in localFiles)
                {
                    var name = Path.GetFileName(file);
                    var relative = folder + "/" + name;
                    var box = new CheckBox { Tag = relative, IsChecked = true };
                    localTags.Add(relative);
                    boxes.Add(box);

                    if (folder == "mods" && mods.TryGetValue(name, out var meta))
                    {
                        box.Content = BuildModLabel(meta, tertiary);
                        panel.Children.Add(box);
                        var note = BuildModDependencyNote(meta, mods, dependentsOf, tertiary, critical);
                        if (note is not null)
                        {
                            note.Margin = new Thickness(26, -4, 0, 4);
                            panel.Children.Add(note);
                        }
                    }
                    else
                    {
                        box.Content = name;
                        panel.Children.Add(box);
                    }
                }

                foreach (var directory in localDirs)
                {
                    var relative = folder + "/" + Path.GetFileName(directory);
                    var box = new CheckBox
                    {
                        Content = Path.GetFileName(directory) + "/",
                        Tag = relative,
                        IsChecked = true
                    };
                    localTags.Add(relative);
                    boxes.Add(box);
                    panel.Children.Add(box);
                }
            }

            if (globalFiles.Count + globalDirs.Count > 0)
            {
                AddSubHeader(panel, $"全局目录（{globalFiles.Count + globalDirs.Count}）");
                foreach (var file in globalFiles)
                {
                    var name = Path.GetFileName(file);
                    var relative = folder + "/" + name;
                    var box = new CheckBox { Tag = relative, IsChecked = selected.Contains(relative) };
                    boxes.Add(box);

                    if (folder == "mods" && mods.TryGetValue(name, out var meta))
                    {
                        box.Content = BuildModLabel(meta, tertiary);
                        panel.Children.Add(box);
                        var note = BuildModDependencyNote(meta, mods, dependentsOf, tertiary, critical);
                        if (note is not null)
                        {
                            note.Margin = new Thickness(26, -4, 0, 4);
                            panel.Children.Add(note);
                        }
                    }
                    else
                    {
                        box.Content = name;
                        panel.Children.Add(box);
                    }
                }

                foreach (var directory in globalDirs)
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
        }

        if (boxes.Count == 0)
            panel.Children.Add(new TextBlock
            {
                Text = "这个版本和全局资源目录里都没有可管理的 Mod、资源包、光影或数据包。",
                TextWrapping = TextWrapping.Wrap
            });

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = $"版本资源 · {version.DisplayName}",
            Content = new ScrollViewer { Content = panel, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // 区分两类：版本内取消勾选（= 从该版本卸载），全局勾选（= 复制进该版本）。
        var kept = new HashSet<string>(
            boxes.Where(x => x.IsChecked == true).Select(x => (string)x.Tag),
            StringComparer.OrdinalIgnoreCase);
        var chosenGlobal = new List<string>();
        var removedFromVersion = new List<string>();
        foreach (var box in boxes)
        {
            var relative = (string)box.Tag;
            var isChecked = box.IsChecked == true;
            if (localTags.Contains(relative))
            {
                if (!isChecked) removedFromVersion.Add(relative);
            }
            else if (isChecked)
            {
                chosenGlobal.Add(relative);
            }
        }

        // 取消勾选前先看反向依赖：仍要保留的 Mod 是否依赖了即将卸载的项。
        // Confirm 返回 true 表示"仍有依赖，但用户选择仍要卸载"，所以这里要取反：
        // 只有用户选择"保留"（返回 false）才放弃。
        var uncheckingMods = removedFromVersion
            .Where(x => x.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (uncheckingMods.Count > 0 &&
            !await ConfirmRemoveDependenciesAsync(uncheckingMods, kept.ToList(), mods))
            return;

        // 勾选没有实际变化时不必建任务。
        var unchanged = removedFromVersion.Count == 0 &&
                        chosenGlobal.Count == selected.Count &&
                        chosenGlobal.All(selected.Contains);
        if (unchanged)
        {
            _shell.Toast("版本资源未变化", "勾选状态与之前一致。", ToastKind.Info);
            return;
        }

        // 保存后把整个应用过程放进任务列表：228 个资源的删除/复制不该阻塞界面。
        var task = _shell.ShowTaskProgress($"正在应用版本资源 · {version.DisplayName}",
            cancelable: true, "正在准备…");
        var ct = task.Token;
        var total = removedFromVersion.Count + chosenGlobal.Count;
        var done = 0;
        var removedCount = 0;
        var addedCount = 0;

        void Report(string stage, string name)
        {
            var current = Interlocked.Increment(ref done);
            var fraction = total > 0 ? Math.Min(100, current * 100.0 / total) : -1;
            task.Report(stage, fraction, $"{current} / {total}" + (string.IsNullOrEmpty(name) ? "" : $"  ·  {name}"));
        }

        try
        {
            // Progress 在 UI 线程创建，回调才能正确回到 UI 线程，
            // 不会出现"完成之后又被迟到的进度覆盖"。
            var reporter = new Progress<string>(relative =>
                Report("正在应用版本资源", Path.GetFileName(relative)));

            await Task.Run(async () =>
            {
                var result = await _state.Versions.ApplyVersionResourceChangesAsync(
                    version, removedFromVersion, chosenGlobal, kept, reporter, ct).ConfigureAwait(false);
                removedCount = result.Removed;
                addedCount = result.Added;
            }, ct).ConfigureAwait(true);

            task.Complete("版本资源已更新",
                $"卸载 {removedCount} 项，纳入 {addedCount} 项；全局目录中的原文件保持不变。");
            // **成功之后**才落盘：失败或取消时设置保持原样，不会与磁盘上的实际内容不一致。
            // 写"全部勾选项"（含版本内保留的），否则重开对话框后那些项会失去清单记录。
            var finalSelection = kept.ToList();
            if (finalSelection.Count == 0) _state.Settings.VersionResources.Remove(version.Id);
            else _state.Settings.VersionResources[version.Id] = finalSelection;
            _state.Config.Save();
            ShowDetail(version);
        }
        catch (OperationCanceledException)
        {
            // 文件已由服务层回退；设置本来就没改，无需恢复。
            task.Hide();
            _shell.Toast("已取消并回退", "本次对 Mod / 资源的修改已全部恢复到操作前。", ToastKind.Info);
            ShowDetail(version);
            return;
        }
        catch (Exception ex)
        {
            Log.Error("应用版本资源失败", ex);
            task.Fail($"应用版本资源失败：{ex.Message}");
            _shell.Toast("应用资源失败", ex.Message, ToastKind.Error);
            ShowDetail(version);
            return;
        }
    }

    private static List<string> SafeEnumerateFiles(string dir, string pattern)
    {
        try
        {
            return Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir, pattern).OrderBy(Path.GetFileName).ToList()
                : new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static List<string> SafeEnumerateDirectories(string dir)
    {
        try
        {
            return Directory.Exists(dir)
                ? Directory.EnumerateDirectories(dir).OrderBy(Path.GetFileName).ToList()
                : new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static void AddSubHeader(Panel panel, string text)
    {
        panel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 10,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
        });
    }

    /// <summary>合并「版本目录已有」与「全局目录可纳入」的 Mod 元数据，键为文件名。</summary>
    private static Dictionary<string, ModMetadata> ReadModMetadata(string root, string versionDir)
    {
        var map = new Dictionary<string, ModMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (var meta in ModMetadataReader.ReadDirectory(Path.Combine(versionDir, "mods")))
            map[meta.FileName] = meta;
        foreach (var meta in ModMetadataReader.ReadDirectory(Path.Combine(root, "mods")))
            map[meta.FileName] = meta;
        return map;
    }

    /// <summary>modId → 依赖它的 Mod 名称列表（只统计必选依赖）。</summary>
    private static Dictionary<string, List<string>> BuildDependentsIndex(Dictionary<string, ModMetadata> mods)
    {
        var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var meta in mods.Values)
        {
            foreach (var dependency in ModMetadataReader.FilterEnvironment(meta.Dependencies).Where(x => x.Required))
            {
                if (!index.TryGetValue(dependency.ModId, out var list))
                    index[dependency.ModId] = list = new List<string>();
                if (!list.Contains(meta.DisplayName, StringComparer.OrdinalIgnoreCase))
                    list.Add(meta.DisplayName);
            }
        }
        return index;
    }

    private static void AddSectionHeader(Panel panel, string title)
    {
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 10, 0, 0)
        });
    }

    private static StackPanel BuildModLabel(ModMetadata meta, Brush tertiary)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        line.Children.Add(new TextBlock { Text = meta.DisplayName, FontSize = 12 });
        var idText = string.IsNullOrWhiteSpace(meta.Version) ? meta.ModId : $"{meta.ModId} {meta.Version}";
        line.Children.Add(new TextBlock
        {
            Text = meta.Parsed ? idText : $"{meta.FileName}（未识别元数据）",
            FontSize = 9.5,
            Foreground = tertiary,
            VerticalAlignment = VerticalAlignment.Center
        });
        return line;
    }

    /// <summary>
    /// 生成依赖说明：需要哪些 Mod、哪些在可用集合里缺失、以及被谁依赖。
    /// 没有可展示信息时返回 null，避免刷屏。
    /// </summary>
    private static TextBlock? BuildModDependencyNote(ModMetadata meta, Dictionary<string, ModMetadata> mods,
        Dictionary<string, List<string>> dependentsOf, Brush tertiary, Brush critical)
    {
        var dependencies = ModMetadataReader.FilterEnvironment(meta.Dependencies)
            .GroupBy(x => x.ModId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var lines = new List<(string Text, bool Missing)>();
        if (dependencies.Count > 0)
        {
            var text = "依赖：" + string.Join("、", dependencies.Select(x =>
                string.IsNullOrWhiteSpace(x.Range) ? x.ModId : $"{x.ModId} {x.Range}"));
            var missing = dependencies.Any(x => x.Required && !mods.Values.Any(m =>
                m.ModId.Equals(x.ModId, StringComparison.OrdinalIgnoreCase)));
            lines.Add((text, missing));
        }

        if (dependentsOf.TryGetValue(meta.ModId, out var dependents) && dependents.Count > 0)
        {
            var shown = string.Join("、", dependents.Take(3));
            if (dependents.Count > 3) shown += $" 等 {dependents.Count} 个";
            lines.Add(( $"被依赖：{shown}", false));
        }

        if (lines.Count == 0) return null;

        var block = new TextBlock
        {
            FontSize = 9.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = tertiary
        };
        foreach (var (text, missing) in lines)
        {
            if (block.Inlines.Count > 0) block.Inlines.Add(new Microsoft.UI.Xaml.Documents.LineBreak());
            block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = missing ? text + "（缺失）" : text,
                Foreground = missing ? critical : tertiary
            });
        }
        return block;
    }

    /// <summary>取消勾选被其它 Mod 依赖的项时，让用户确认（默认保留，避免误删）。</summary>
    private async Task<bool> ConfirmRemoveDependenciesAsync(List<string> unchecking, List<string> chosen,
        Dictionary<string, ModMetadata> mods)
    {
        var removedIds = new HashSet<string>(
            unchecking.Select(x => Path.GetFileName(x))
                .Where(mods.ContainsKey)
                .Select(x => mods[x].ModId),
            StringComparer.OrdinalIgnoreCase);
        if (removedIds.Count == 0) return false;

        var stillChosen = new HashSet<string>(chosen, StringComparer.OrdinalIgnoreCase);
        var blockers = new List<string>();
        foreach (var meta in mods.Values)
        {
            var relative = "mods/" + meta.FileName;
            if (!stillChosen.Contains(relative)) continue;
            var hit = ModMetadataReader.FilterEnvironment(meta.Dependencies)
                .Where(x => x.Required && removedIds.Contains(x.ModId))
                .Select(x => x.ModId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (hit.Count > 0) blockers.Add($"{meta.DisplayName} 依赖 {string.Join("、", hit)}");
        }
        if (blockers.Count == 0) return false;

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "仍有 Mod 依赖它",
            Content = new TextBlock
            {
                Text = string.Join("\n", blockers) + "\n\n继续卸载后，这些 Mod 可能无法启动。仍要卸载吗？",
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 21
            },
            PrimaryButtonText = "仍要卸载",
            CloseButtonText = "保留",
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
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

    private async Task<bool> ConfirmDeleteVersionAsync(InstalledVersion version)
    {
        const string phrase = "确认删除";
        var input = new TextBox { Header = $"请输入“{phrase}”以继续" };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = $"将永久删除“{version.DisplayName}”的整个版本目录 versions\\{version.Id}，" +
                   "包括其中的本地存档、模组和资源。此操作不会备份，也不会移入回收站。",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(input);

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "永久删除版本",
            Content = content,
            PrimaryButtonText = "永久删除",
            CloseButtonText = "取消",
            IsPrimaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.None
        };
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = input.Text == phrase;
        return await dialog.ShowAsync() == ContentDialogResult.Primary && input.Text == phrase;
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var version = _selected;
        if (version is null) return;
        var id = version.Id;
        try
        {
            if (!await ConfirmDeleteVersionAsync(version)) return;
            await _state.Versions.DeleteVersionAsync(id);
            _selected = null;
            _selectedId = "";
            await _state.RefreshVersionsAsync(force: true);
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
        await _state.RefreshVersionsAsync(force: true);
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

        await ImportModpackAsync(file.Path);
    }

    /// <summary>导入整合包。失败时把原因留在任务列表，可点「继续」重试；取消则删除本次产生的半成品。</summary>
    private async Task ImportModpackAsync(string packPath)
    {
        var versionDirsBefore = _state.Versions.SnapshotVersionDirectories();
        var task = _shell.ShowTaskProgress("正在导入整合包", cancelable: true, "正在解析整合包…");
        var progress = new Progress<InstallProgress>(p =>
        {
            var percent = Math.Clamp((int)Math.Round(p.Fraction * 100), 0, 100);
            var detail = string.IsNullOrWhiteSpace(p.Detail) ? p.Stage : p.Detail;
            task.Report(p.Stage, percent, detail);
        });
        try
        {
            var installed = await _state.Versions.ImportModpackAsync(packPath, progress, task.Token);
            _state.Settings.SelectedVersionId = installed.Id;
            await _state.RefreshVersionsAsync(force: true);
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
            var removed = _state.Versions.CleanupIncompleteVersions(versionDirsBefore);
            await _state.RefreshVersionsAsync(force: true);
            Rebuild();
            _shell.Toast("已取消导入", removed > 0
                ? $"已删除本次未完成的整合包内容（{removed} 个版本目录）。"
                : "已取消，没有产生可清理的内容。", ToastKind.Info);
        }
        catch (Exception ex)
        {
            Log.Error("导入整合包失败", ex);
            task.Fail($"导入失败：{ex.Message}", () => ImportModpackAsync(packPath));
            _shell.Toast("导入失败", "已下载的文件会保留，可在「任务列表」里点继续。", ToastKind.Error);
        }
    }
}
