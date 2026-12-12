using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayzServerManager.Models;
using DayzServerManager.Services;

namespace DayzServerManager.ViewModels;

public partial class LogCleanupViewModel(LogCleanupService service, DesktopDialogs dialogs) : ObservableObject
{
    private List<LogFileEntry> _allRecords = [];
    private CancellationTokenSource? _scanCancellation;
    private string _scannedRoot = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasServer))] private ServerProfile? _server;
    [ObservableProperty] private bool _includeLog = true;
    [ObservableProperty] private bool _includeRpt = true;
    [ObservableProperty] private bool _includeMdmp = true;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private int _olderThanHours;
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private bool _isStopping;
    [ObservableProperty] private string _status = "选择服务端后扫描日志。占用或发生变化的文件会被跳过。";
    public ObservableCollection<LogFileEntry> Records { get; } = [];
    public bool HasServer => Server != null;
    public bool IsEmpty => Records.Count == 0;
    public string Summary => $"共 {Records.Count} 项 · {FileSize.Format(Records.Sum(r => r.Length))} · 已选 {Records.Count(r => r.IsSelected)} 项";
    partial void OnServerChanged(ServerProfile? value) { _scanCancellation?.Cancel(); _allRecords = []; Records.Clear(); _scannedRoot = ""; OnPropertyChanged(nameof(Summary)); OnPropertyChanged(nameof(IsEmpty)); }
    partial void OnIncludeLogChanged(bool value) => Filter();
    partial void OnIncludeRptChanged(bool value) => Filter();
    partial void OnIncludeMdmpChanged(bool value) => Filter();
    partial void OnSearchTextChanged(string value) => Filter();
    partial void OnOlderThanHoursChanged(int value) => Filter();
    private void Filter()
    {
        Records.Clear();
        foreach (var record in _allRecords.Where(r => (r.Extension == ".LOG" && IncludeLog || r.Extension == ".RPT" && IncludeRpt || r.Extension == ".MDMP" && IncludeMdmp)
            && r.RelativePath.Contains(SearchText ?? "", StringComparison.OrdinalIgnoreCase)
            && (OlderThanHours <= 0 || r.LastWriteUtc < DateTime.UtcNow.AddHours(-Math.Clamp(OlderThanHours, 0, 87600))))) Records.Add(record);
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsEmpty));
    }
    [RelayCommand]
    private async Task ScanAsync()
    {
        if (Server == null || IsWorking || IsStopping) return;
        var selected = Server;
        string root = selected.ProfilesDirectory;
        bool recursive = selected.IncludeLogSubdirectories;
        using var cancellation = new CancellationTokenSource();
        _scanCancellation = cancellation;
        IsWorking = true;
        try
        {
            Status = "正在扫描日志…";
            var result = await Task.Run(() => LogCleanupService.Scan(root, recursive, cancellation.Token));
            if (selected != Server || root != Server.ProfilesDirectory) return;
            _scannedRoot = PathRules.Normalize(root);
            _allRecords = result.Records;
            foreach (var record in _allRecords) record.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Summary));
            Filter();
            Status = $"扫描完成：{_allRecords.Count} 项。" + (result.Warnings.Count > 0 ? "\n" + string.Join("\n", result.Warnings) : "");
        }
        catch (OperationCanceledException) { Status = "扫描已取消。"; }
        catch (Exception ex) { Status = ex.Message; }
        finally { _scanCancellation = null; IsWorking = false; }
    }
    [RelayCommand] private void CancelScan() => _scanCancellation?.Cancel();
    [RelayCommand] private void SelectVisible() { foreach (var record in Records) record.IsSelected = true; }
    [RelayCommand] private void ClearSelection() { foreach (var record in _allRecords) record.IsSelected = false; }
    [RelayCommand]
    private void OpenProfiles()
    {
        try { if (Server != null) DesktopDialogs.OpenFolder(Server.ProfilesDirectory); }
        catch (Exception ex) { Status = ex.Message; }
    }
    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (Server == null || IsWorking || IsStopping) return;
        var selected = Records.Where(r => r.IsSelected).ToArray();
        if (selected.Length == 0) { Status = "请先勾选要删除的日志。"; return; }
        if (!_scannedRoot.Equals(Server.ProfilesDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        { Status = "profiles 路径已更改，请重新扫描。"; return; }
        string root = _scannedRoot;
        IsWorking = true;
        try
        {
            if (!await dialogs.ConfirmAsync("删除日志文件", $"将永久删除 {selected.Length} 项，共 {FileSize.Format(selected.Sum(r => r.Length))}。占用或变化的文件会跳过。\n\n"
                + string.Join("\n", selected.Select(r => r.FullPath)))) return;
            var result = await service.DeleteAsync(root, selected);
            _allRecords.RemoveAll(r => !File.Exists(r.FullPath));
            Filter();
            Status = result.Summary + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : "");
        }
        catch (Exception ex) { Status = ex.Message; }
        finally { IsWorking = false; }
    }
}
