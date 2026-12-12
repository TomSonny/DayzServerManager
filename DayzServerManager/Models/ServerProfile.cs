using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DayzServerManager.Models;

public partial class ServerProfile : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [ObservableProperty] private string _name = "新服务端";
    [ObservableProperty] private string _serverDirectory = "";
    [ObservableProperty] private string _profilesDirectory = "";
    [ObservableProperty] private string _backupDirectory = "";
    [ObservableProperty] private int _intervalMinutes = 60;
    [ObservableProperty] private bool _autoBackupEnabled;
    [ObservableProperty] private bool _includeLogSubdirectories = true;
    public ObservableCollection<string> BackupSources { get; set; } = [];
    public DateTimeOffset? NextBackupUtc { get; set; }
}

public sealed class AppSettings
{
    public int Version { get; set; } = 1;
    public bool IsDarkTheme { get; set; } = true;
    public List<ServerProfile> Servers { get; set; } = [];
}
