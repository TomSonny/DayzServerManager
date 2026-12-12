using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using DayzServerManager.Services;
using DayzServerManager.ViewModels;
using DayzServerManager.Views;

namespace DayzServerManager;

public partial class App : Application
{
    private MainWindow? _window;
    private MainWindowViewModel? _viewModel;
    private BackupService? _backup;
    private BackupScheduler? _scheduler;
    private DesktopDialogs? _dialogs;
    // ponytail: one gate serializes disk mutations; use per-volume gates only if throughput requires it.
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private TrayIcon? _tray;
    private bool _allowExit;
    private bool _exitDialogOpen;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayzServerManager");
                var settings = new SettingsService(directory);
                RequestedThemeVariant = settings.Snapshot().IsDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
                _window = new MainWindow();
                _dialogs = new DesktopDialogs(() => _window);
                _backup = new BackupService(_operationGate);
                _scheduler = new BackupScheduler(settings, _backup);
                _viewModel = new MainWindowViewModel(settings, _backup, _scheduler, new LogCleanupService(_operationGate), _dialogs);
                _window.DataContext = _viewModel;
                desktop.MainWindow = _window;
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                _window.Closing += (_, e) =>
                {
                    if (_allowExit) return;
                    e.Cancel = true;
                    _window.Hide();
                };
                _viewModel.ShowWindowRequested += ShowMainWindow;
                _viewModel.ExitRequested += async () => await RequestExitAsync();
                desktop.ShutdownRequested += (_, e) =>
                {
                    if (_allowExit) return;
                    e.Cancel = true;
                    _ = RequestExitAsync();
                };
                var menu = new NativeMenu();
                menu.Items.Add(new NativeMenuItem("打开 DayzServerManager") { Command = _viewModel.ShowWindowCommand });
                menu.Items.Add(new NativeMenuItem("暂停 / 恢复自动备份") { Command = _viewModel.TogglePauseCommand });
                menu.Items.Add(new NativeMenuItemSeparator());
                menu.Items.Add(new NativeMenuItem("退出软件") { Command = _viewModel.ExitCommand });
                using var icon = AssetLoader.Open(new Uri("avares://DayzServerManager/Assets/app.ico"));
                _tray = new TrayIcon { Icon = new WindowIcon(icon), ToolTipText = "DayzServerManager · 后台备份",
                    Command = _viewModel.ShowWindowCommand, Menu = menu, IsVisible = true };
                TrayIcon.SetIcons(this, new TrayIcons { _tray });
                _scheduler.Start();
            }
            catch (Exception ex)
            {
                _tray?.Dispose();
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                desktop.MainWindow = new Window
                {
                    Title = "DayzServerManager — 启动失败", Width = 640, Height = 300,
                    Content = new SelectableTextBlock { Margin = new Thickness(24), TextWrapping = TextWrapping.Wrap,
                        Text = $"无法启动，未覆盖原配置。\n\n{ex.Message}\n\n配置目录：{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayzServerManager")}" }
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    public void ShowMainWindow()
    {
        if (_window == null) return;
        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private async Task RequestExitAsync()
    {
        if (_viewModel == null || _scheduler == null || _backup == null || _dialogs == null || _exitDialogOpen) return;
        _exitDialogOpen = true;
        ShowMainWindow();
        bool previousPause = _viewModel.IsPaused;
        _viewModel.IsPaused = true;
        try
        {
            if (_viewModel.HasUnsavedChanges && !await _dialogs.ConfirmAsync("退出软件", "存在未保存的设置。退出将放弃这些更改。", "放弃更改并退出")) return;
            int choice = _backup.IsRunning ? await _dialogs.ChooseExitAsync() : 1;
            if (choice == 0) return;
            _viewModel.IsStopping = true;
            _viewModel.Status = "正在结束后台任务…";
            _viewModel.Logs.CancelScanCommand.Execute(null);
            if (choice == 2) _backup.CancelCurrent();
            await _scheduler.StopAsync();
            await _operationGate.WaitAsync();
            _operationGate.Release();
            _viewModel.StopClock();
            _tray?.Dispose();
            _allowExit = true;
            (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        }
        catch (Exception ex) { _viewModel.Status = $"退出失败：{ex.Message}"; }
        finally { if (!_allowExit) { _viewModel.IsPaused = previousPause; _viewModel.IsStopping = false; } _exitDialogOpen = false; }
    }
}
