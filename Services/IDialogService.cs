using Microsoft.UI.Xaml;

namespace MicLauncher.Services;

public enum ToastKind
{
    Info,
    Success,
    Error
}

public interface IDialogService
{
    XamlRoot XamlRoot { get; }
    Task<bool> ConfirmAsync(string title, string message, string primaryText = "确定", bool danger = false);
    Task ShowMessageAsync(string title, string message, string buttonText = "知道了");
    void Toast(string title, string message, ToastKind kind = ToastKind.Info);
}
