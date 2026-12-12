using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayzServerManager.Models;
using DayzServerManager.Services;
using SukiUI;
using SukiUI.Dialogs;

namespace DayzServerManager.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private readonly SettingsService _settings;
    private readonly BackupScheduler _scheduler;
    private readonly DesktopDialogs _dialogs;
    private readonly DispatcherTimer _clock;
    private bool _loading;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasServer))] private ServerProfile? _selectedServer;
    [ObservableProperty] private bool _hasUnsavedChanges;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _isStopping;
    [ObservableProperty] private bool _isDarkTheme;
    [ObservableProperty] private bool _isConfigurationExpanded;
    [ObservableProperty] private string _status = "设置保存在本机用户目录。新建计划默认关闭。";
    public ObservableCollection<ServerProfile> Servers { get; } = [];
    public BackupViewModel Backup { get; }
    public LogCleanupViewModel Logs { get; }
    public ISukiDialogManager DialogManager => _dialogs.Manager;
    public bool HasServer => SelectedServer != null;
    public event Action? ExitRequested;
    public event Action? ShowWindowRequested;

    public MainWindowViewModel(SettingsService settings, BackupService backup, BackupScheduler scheduler,
        LogCleanupService logs, DesktopDialogs dialogs)
    {
        _settings = settings; _scheduler = scheduler; _dialogs = dialogs;
        Backup = new(backup, settings, dialogs, () => SaveSettings() ? settings.Snapshot().Servers.Find(s => s.Id == SelectedServer?.Id) : null);
        Logs = new(logs, dialogs);
        _loading = true;
        var snapshot = settings.Snapshot();
        IsDarkTheme = snapshot.IsDarkTheme;
        foreach (var server in snapshot.Servers) { Attach(server); Servers.Add(server); }
        SelectedServer = Servers.FirstOrDefault();
        IsConfigurationExpanded = Servers.Count == 0;
        _loading = false;
        backup.ProgressChanged += progress => Dispatcher.UIThread.Post(() =>
        {
            Backup.IsRunning = progress.IsRunning;
            Backup.Progress = progress.Percent;
            Backup.Status = progress.Message;
            Status = progress.Message;
            if (!progress.IsRunning) Backup.RefreshCommand.Execute(null);
        });
        scheduler.Error += message => Dispatcher.UIThread.Post(() => { Status = message; Backup.Status = message; IsPaused = scheduler.IsPaused; });
        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _clock.Tick += (_, _) => Backup.Tick(IsPaused);
        _clock.Start();
        Backup.Tick(IsPaused);
    }

    private void Attach(ServerProfile server)
    {
        server.PropertyChanged += OnServerEdited;
        server.BackupSources.CollectionChanged += (_, _) => { if (!_loading) HasUnsavedChanges = true; };
    }
    private void OnServerEdited(object? sender, PropertyChangedEventArgs e) { if (!_loading) HasUnsavedChanges = true; }
    partial void OnSelectedServerChanged(ServerProfile? value) { Backup.Server = value; Logs.Server = value; }
    partial void OnIsPausedChanged(bool value) { _scheduler.IsPaused = value; Backup.Tick(value); }
    partial void OnIsStoppingChanged(bool value) { Backup.IsStopping = value; Logs.IsStopping = value; }

    [RelayCommand]
    private void AddServer()
    {
        if (IsStopping) return;
        var server = new ServerProfile { Name = $"服务端 {Servers.Count + 1}" };
        Attach(server); Servers.Add(server); SelectedServer = server; HasUnsavedChanges = true;
        IsConfigurationExpanded = true;
        Status = "填写服务端目录、profiles 和备份设置，然后保存。";
    }
    [RelayCommand]
    private async Task RemoveServerAsync()
    {
        if (SelectedServer == null || IsStopping || Backup.IsRunning) return;
        var selected = SelectedServer;
        try
        {
            if (!await _dialogs.ConfirmAsync("移除服务端配置", $"移除“{selected.Name}”的管理配置和定时计划。磁盘上的服务端、存档和备份文件均保留。", "移除配置")) return;
            var remaining = Servers.Where(s => s != selected).ToList();
            _settings.SaveServers(remaining, IsDarkTheme);
            selected.PropertyChanged -= OnServerEdited;
            Servers.Remove(selected); SelectedServer = Servers.FirstOrDefault(); HasUnsavedChanges = false;
            Status = "服务端配置已移除。";
        }
        catch (Exception ex) { Status = ex.Message; }
    }
    [RelayCommand] private void Save() => SaveSettings();
    public bool SaveSettings()
    {
        if (IsStopping) return false;
        try
        {
            _settings.SaveServers(Servers, IsDarkTheme);
            HasUnsavedChanges = false;
            Status = "设置已保存。";
            Backup.Tick(IsPaused);
            return true;
        }
        catch (Exception ex) { Status = $"设置未保存：{ex.Message}"; Backup.Status = Status; return false; }
    }
    [RelayCommand]
    private async Task BrowseServerAsync()
    {
        if (SelectedServer == null) return;
        try
        {
            if ((await _dialogs.PickFoldersAsync("选择服务端目录")).FirstOrDefault() is { } path)
            {
                SelectedServer.ServerDirectory = path;
                string profiles = Path.Combine(path, "profiles");
                if (string.IsNullOrEmpty(SelectedServer.ProfilesDirectory) && Directory.Exists(profiles)) SelectedServer.ProfilesDirectory = profiles;
            }
        }
        catch (Exception ex) { Status = ex.Message; }
    }
    [RelayCommand]
    private async Task BrowseProfilesAsync()
    {
        if (SelectedServer == null) return;
        try { if ((await _dialogs.PickFoldersAsync("选择实际 profiles 目录")).FirstOrDefault() is { } path) SelectedServer.ProfilesDirectory = path; }
        catch (Exception ex) { Status = ex.Message; }
    }
    [RelayCommand]
    private void OpenSettingsFolder()
    {
        try { DesktopDialogs.OpenFolder(Path.GetDirectoryName(_settings.FilePath)!); }
        catch (Exception ex) { Status = ex.Message; }
    }
    [RelayCommand]
    private void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
        SukiTheme.GetInstance().SwitchBaseTheme();
        HasUnsavedChanges = true;
    }
    [RelayCommand] private void TogglePause() => IsPaused = !IsPaused;
    [RelayCommand] private void ShowWindow() => ShowWindowRequested?.Invoke();
    [RelayCommand] private void Exit() => ExitRequested?.Invoke();
    public void StopClock() => _clock.Stop();
}
