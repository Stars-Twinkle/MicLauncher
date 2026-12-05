using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MicLauncher.Services;

namespace MicLauncher.Views;

/// <summary>
/// 独立的「任务列表」页：显示 AppState.Tasks 里的所有任务，包括失败的（可点「继续」）。
/// 任务在页面之间共享，所以离开本页不会丢失进度。
/// </summary>
public sealed partial class TasksPage : UserControl, IRefreshablePage
{
    private readonly AppState _state = App.State;

    public TasksPage()
    {
        InitializeComponent();
        TaskList.ItemsSource = _state.Tasks.Items;
        _state.Tasks.Changed += (_, _) => Refresh();
        Refresh();
    }

    public Task OnShownAsync()
    {
        Refresh();
        return Task.CompletedTask;
    }

    private void Refresh()
    {
        var tasks = _state.Tasks.Items;
        var running = tasks.Count(x => x.IsRunning);
        var finished = tasks.Count(x => x.IsFinished);
        var failed = tasks.Count(x => x.IsFailed);

        EmptyPanel.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TaskList.Visibility = tasks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        TaskSubtitle.Text = tasks.Count == 0
            ? "下载、安装与启动任务都会出现在这里。"
            : running > 0
                ? $"{running} 个任务进行中，共 {tasks.Count} 个" + (failed > 0 ? $"，{failed} 个失败可继续。" : "。")
                : failed > 0
                    ? $"共 {tasks.Count} 个任务，{failed} 个失败，可点「继续」重试。"
                    : $"共 {tasks.Count} 个任务，全部已结束。";

        ClearFinishedButton.Visibility = finished > 0 ? Visibility.Visible : Visibility.Collapsed;
        CancelAllButton.Visibility = running > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TaskRetry_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TaskItem item) _state.Tasks.Retry(item);
    }

    private void TaskCancel_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TaskItem item) _state.Tasks.Cancel(item);
    }

    private void TaskRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TaskItem item) _state.Tasks.RemoveItem(item);
    }

    private void ClearFinished_Click(object sender, RoutedEventArgs e) => _state.Tasks.ClearFinished();

    private void CancelAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _state.Tasks.Items.Where(x => x.IsRunning).ToList())
            _state.Tasks.Cancel(item);
    }
}
