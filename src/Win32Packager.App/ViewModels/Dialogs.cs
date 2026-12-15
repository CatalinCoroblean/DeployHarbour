using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Win32Packager.App.ViewModels;

/// <summary>A modal card over the window. Completes with a result when the user answers.</summary>
public abstract partial class DialogViewModel : ObservableObject
{
    private readonly TaskCompletionSource<object?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public abstract string Title { get; }
    public Task<object?> Result => _result.Task;

    protected void Close(object? value) => _result.TrySetResult(value);

    [RelayCommand]
    protected virtual void Cancel() => Close(null);
}

public sealed partial class ConfirmDialog(string title, string message, string confirmText = "OK", string? cancelText = "Cancel", bool danger = false, string? detail = null) : DialogViewModel
{
    public override string Title { get; } = title;
    public string Message { get; } = message;
    public string? Detail { get; } = detail;
    public string ConfirmText { get; } = confirmText;
    public string? CancelText { get; } = cancelText;
    public bool Danger { get; } = danger;
    public bool HasCancel => CancelText is not null;

    [RelayCommand]
    private void Confirm() => Close(true);
}

/// <summary>Device code sign-in: the code, a copy button and a link to the sign-in page.</summary>
public sealed partial class DeviceCodeDialog : DialogViewModel
{
    public DeviceCodeDialog(string message)
    {
        Message = message;
        var code = Regex.Match(message, @"code\s+([A-Z0-9]{6,12})");
        Code = code.Success ? code.Groups[1].Value : string.Empty;
        var url = Regex.Match(message, @"https://\S+");
        Url = url.Success ? url.Value.TrimEnd('.', ')') : "https://microsoft.com/devicelogin";
    }

    public override string Title => "Sign in with a code";
    public string Message { get; }
    public string Code { get; }
    public string Url { get; }

    [RelayCommand]
    private void CopyCode()
    {
        try { Clipboard.SetText(Code); } catch (System.Runtime.InteropServices.COMException) { }
    }

    [RelayCommand]
    private void OpenPage()
    {
        CopyCode();
        Process.Start(new ProcessStartInfo(Url) { UseShellExecute = true });
    }

    public void Dismiss() => Close(null);
}
