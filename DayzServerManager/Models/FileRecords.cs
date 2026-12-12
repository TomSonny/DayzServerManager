using CommunityToolkit.Mvvm.ComponentModel;

namespace DayzServerManager.Models;

public sealed class BackupManifest
{
    public string Owner { get; set; } = "DayzServerManager";
    public int Version { get; set; } = 1;
    public Guid BackupId { get; set; } = Guid.NewGuid();
    public Guid ServerId { get; set; }
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset CompletedUtc { get; set; }
    public List<string> Sources { get; set; } = [];
    public List<BackupFile> Files { get; set; } = [];
}

public sealed record BackupFile(string EntryName, long Length, string Sha256);
public sealed record BackupProgress(Guid ServerId, bool IsRunning, double Percent, string Message);

public partial class BackupRecord : ObservableObject
{
    [ObservableProperty] private bool _isSelected;
    public required string FullPath { get; init; }
    public required BackupManifest Manifest { get; init; }
    public long Length { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public string FileName => Path.GetFileName(FullPath);
    public string StartedText => Manifest.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string SizeText => FileSize.Format(Length);
    public bool IsExpiredAt(DateTimeOffset now) => Manifest.StartedUtc < now.AddHours(-24);
    public bool IsExpired => IsExpiredAt(DateTimeOffset.UtcNow);
    public string AgeText => IsExpired ? "已过期" : "24 小时内";
    public void RefreshAge() { OnPropertyChanged(nameof(IsExpired)); OnPropertyChanged(nameof(AgeText)); }
}

public partial class LogFileEntry : ObservableObject
{
    [ObservableProperty] private bool _isSelected;
    public required string FullPath { get; init; }
    public required string RelativePath { get; init; }
    public long Length { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public string FileName => Path.GetFileName(FullPath);
    public string Extension => Path.GetExtension(FullPath).ToUpperInvariant();
    public string SizeText => FileSize.Format(Length);
    public string ModifiedText => LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
}

public sealed class DeleteResult
{
    public int Deleted { get; set; }
    public long Bytes { get; set; }
    public List<string> Errors { get; } = [];
    public string Summary => $"删除 {Deleted} 项，释放 {FileSize.Format(Bytes)}；跳过或失败 {Errors.Count} 项。";
}

public static class FileSize
{
    public static string Format(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.##} MB",
        >= 1L << 10 => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes} B"
    };
}
