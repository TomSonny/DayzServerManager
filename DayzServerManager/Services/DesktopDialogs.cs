using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SukiUI.Dialogs;

namespace DayzServerManager.Services;

public sealed class DesktopDialogs(Func<Window> getWindow)
{
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    public ISukiDialogManager Manager { get; } = new SukiDialogManager();
    private static Control Content(string text) => new ScrollViewer
    { MaxHeight = 360, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 } };

    public async Task<bool> ConfirmAsync(string title, string text, string confirm = "确认删除")
    {
        await _dialogGate.WaitAsync();
        try { return await Manager.CreateDialog().WithTitle(title).WithContent(Content(text))
            .WithYesNoResult(confirm, "取消").TryShowAsync(); }
        finally { _dialogGate.Release(); }
    }

    public async Task ShowAsync(string title, string text)
    {
        await _dialogGate.WaitAsync();
        try { await Manager.CreateDialog().WithTitle(title).WithContent(Content(text)).WithOkResult("知道了").TryShowAsync(); }
        finally { _dialogGate.Release(); }
    }

    public async Task<int> ChooseExitAsync()
    {
        await _dialogGate.WaitAsync();
        try
        {
            var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Complete(int value) { completion.TrySetResult(value); Manager.DismissDialog(); }
            Manager.CreateDialog().WithTitle("备份正在执行")
                .WithContent(Content("选择等待本次备份完成，或取消本次备份后退出。取消不会生成成功的备份记录。"))
                .WithActionButton("等待完成后退出", _ => Complete(1), true)
                .WithActionButton("取消备份并退出", _ => Complete(2))
                .WithActionButton("返回", _ => Complete(0))
                .OnDismissed(_ => completion.TrySetResult(0)).TryShow();
            return await completion.Task;
        }
        finally { _dialogGate.Release(); }
    }

    public async Task<string[]> PickFoldersAsync(string title, bool multiple = false)
    {
        var result = await getWindow().StorageProvider.OpenFolderPickerAsync(new() { Title = title, AllowMultiple = multiple });
        return result.Select(x => x.TryGetLocalPath()).OfType<string>().ToArray();
    }

    public async Task<string[]> PickFilesAsync()
    {
        var result = await getWindow().StorageProvider.OpenFilePickerAsync(new() { Title = "选择备份文件", AllowMultiple = true });
        return result.Select(x => x.TryGetLocalPath()).OfType<string>().ToArray();
    }

    public static void OpenFolder(string path)
    {
        if (!Directory.Exists(path)) throw new IOException("文件夹不存在。");
        Process.Start(new ProcessStartInfo(PathRules.Normalize(path)) { UseShellExecute = true });
    }
}
