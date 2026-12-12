using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayzServerManager.Models;
using DayzServerManager.Services;

namespace DayzServerManager.ViewModels;

public partial class BackupViewModel(BackupService service, SettingsService settings, DesktopDialogs dialogs,
    Func<ServerProfile?> saveAndGetServer) : ObservableObject
{
    private List<BackupRecord> _allRecords = [];
    private int _refreshVersion;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasServer))] private ServerProfile? _server;
    [ObservableProperty] private string? _selectedSource;
    [ObservableProperty] private bool _expiredOnly;
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isStopping;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _status = "添加来源并保存设置后，可立即备份。";
    [ObservableProperty] private string _nextRunText = "自动备份未启用";
    [ObservableProperty] private string _lastBackupText = "暂无备份";
    public ObservableCollection<BackupRecord> Records { get; } = [];
    public bool HasServer => Server != null;
    public bool IsEmpty => Records.Count == 0;
    public string Summary => $"共 {Records.Count} 份 · {FileSize.Format(Records.Sum(r => r.Length))} · 已选 {Records.Count(r => r.IsSelected)} 份";

    partial void OnServerChanged(ServerProfile? value)
    {
        _refreshVersion++;
        _allRecords = []; Records.Clear(); SelectedSource = null;
        LastBackupText = "暂无备份";
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsEmpty));
        _ = RefreshAsync();
    }
    partial void OnExpiredOnlyChanged(bool value) => Filter();

    private void Filter()
    {
        Records.Clear();
        foreach (var record in _allRecords.Where(r => !ExpiredOnly || r.IsExpired)) Records.Add(record);
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (Server is not { } selected) return;
        int version = ++_refreshVersion;
        var snapshot = new ServerProfile { Id = selected.Id, BackupDirectory = selected.BackupDirectory };
        try
        {
            var result = await Task.Run(() => BackupService.List(snapshot));
            if (version != _refreshVersion || selected != Server) return;
            _allRecords = result.Records;
            foreach (var record in _allRecords) record.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Summary));
            Filter();
            LastBackupText = _allRecords.FirstOrDefault()?.StartedText ?? "暂无备份";
            if (result.Warnings.Count > 0) Status = string.Join("\n", result.Warnings);
        }
        catch (Exception ex) { if (version == _refreshVersion) Status = ex.Message; }
    }

    [RelayCommand]
    private async Task AddFoldersAsync()
    {
        if (Server == null || IsStopping) return;
        try { AddSources(await dialogs.PickFoldersAsync("选择备份文件夹（可多选）", true)); }
        catch (Exception ex) { Status = ex.Message; }
    }
    [RelayCommand]
    private async Task AddFilesAsync()
    {
        if (Server == null || IsStopping) return;
        try { AddSources(await dialogs.PickFilesAsync()); }
        catch (Exception ex) { Status = ex.Message; }
    }
    private void AddSources(IEnumerable<string> paths)
    {
        if (Server == null) return;
        foreach (string path in paths)
        {
            string normalized = PathRules.Normalize(path);
            PathRules.EnsureNoLinks(normalized);
            if (Server.BackupSources.Any(s => PathRules.IsWithin(s, normalized) || PathRules.IsWithin(normalized, s)))
            { Status = $"未添加重叠来源：{normalized}"; continue; }
            Server.BackupSources.Add(normalized);
        }
    }
    [RelayCommand] private void RemoveSource() { if (Server != null && SelectedSource != null) Server.BackupSources.Remove(SelectedSource); }
    [RelayCommand]
    private async Task BrowseOutputAsync()
    {
        if (Server == null) return;
        try { if ((await dialogs.PickFoldersAsync("选择备份输出目录")).FirstOrDefault() is { } path) Server.BackupDirectory = path; }
        catch (Exception ex) { Status = ex.Message; }
    }
    [RelayCommand]
    private void OpenOutput()
    {
        try { if (Server != null) DesktopDialogs.OpenFolder(Server.BackupDirectory); }
        catch (Exception ex) { Status = ex.Message; }
    }
    [RelayCommand]
    private async Task RunBackupAsync()
    {
        if (IsStopping || IsWorking || service.IsRunning) return;
        try
        {
            var snapshot = saveAndGetServer();
            if (snapshot == null) return;
            IsWorking = true;
            await service.RunAsync(snapshot);
            settings.RecordAttempt(snapshot.Id, DateTimeOffset.UtcNow);
            await RefreshAsync();
        }
        catch (OperationCanceledException) { Status = "备份已取消。"; }
        catch (Exception ex) { Status = ex.Message; }
        finally { IsWorking = false; }
    }
    [RelayCommand] private void CancelBackup() => service.CancelCurrent();
    [RelayCommand] private void SelectExpired() { foreach (var record in Records) record.IsSelected = record.IsExpired; }
    [RelayCommand] private void ClearSelection() { foreach (var record in Records) record.IsSelected = false; }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (Server == null || IsWorking || IsStopping || service.IsRunning) return;
        var selected = Records.Where(r => r.IsSelected).ToArray();
        if (selected.Length == 0) { Status = "请先勾选要删除的备份。"; return; }
        var server = new ServerProfile { Id = Server.Id, BackupDirectory = Server.BackupDirectory };
        IsWorking = true;
        try
        {
            string warning = selected.Length == _allRecords.Count ? "\n注意：将删除当前列表中的全部成功备份。" : "";
            if (!await dialogs.ConfirmAsync("删除备份包", $"将永久删除 {selected.Length} 份备份，共 {FileSize.Format(selected.Sum(r => r.Length))}。源存档不受影响。{warning}\n\n"
                + string.Join("\n", selected.Select(r => r.FullPath)))) return;
            var result = await service.DeleteAsync(server, selected);
            await RefreshAsync();
            Status = result.Summary + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : "");
        }
        catch (Exception ex) { Status = ex.Message; }
        finally { IsWorking = false; }
    }

    public void Tick(bool paused)
    {
        var saved = settings.Snapshot().Servers.Find(s => s.Id == Server?.Id);
        NextRunText = paused ? "自动备份已暂停" : saved?.AutoBackupEnabled != true ? "自动备份未启用"
            : saved.NextBackupUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "等待调度";
        foreach (var record in _allRecords) record.RefreshAge();
        if (ExpiredOnly) Filter();
    }
}
