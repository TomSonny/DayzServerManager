using System.Text.Json;
using DayzServerManager.Models;

namespace DayzServerManager.Services;

public sealed class SettingsService
{
    public static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _sync = new();
    private AppSettings _settings;
    public string FilePath { get; }

    public SettingsService(string directory)
    {
        Directory.CreateDirectory(directory);
        FilePath = Path.Combine(directory, "settings.json");
        _settings = File.Exists(FilePath)
            ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions)
                ?? throw new IOException("配置内容为空，原文件已保留。")
            : new AppSettings();
        if (_settings.Version != 1 || _settings.Servers == null
            || _settings.Servers.Any(s => s == null || s.Id == Guid.Empty || s.BackupSources == null)
            || _settings.Servers.Select(s => s.Id).Distinct().Count() != _settings.Servers.Count)
            throw new IOException("配置版本或服务端记录无效，原文件已保留。");
    }

    private static AppSettings Clone(AppSettings settings) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, JsonOptions), JsonOptions)!;

    public AppSettings Snapshot() { lock (_sync) return Clone(_settings); }

    public void SaveServers(IEnumerable<ServerProfile> servers, bool darkTheme)
    {
        lock (_sync)
        {
            var next = Clone(new AppSettings { Servers = servers.ToList(), IsDarkTheme = darkTheme });
            foreach (var server in next.Servers)
            {
                if (string.IsNullOrWhiteSpace(server.Name)) throw new IOException("服务端名称不能为空。");
                if (server.IntervalMinutes is < 1 or > 525600) throw new IOException("间隔必须为 1 至 525600 分钟。");
                if (server.AutoBackupEnabled) PathRules.ValidateBackup(server);
                var old = _settings.Servers.Find(s => s.Id == server.Id);
                server.NextBackupUtc = !server.AutoBackupEnabled ? null
                    : old?.AutoBackupEnabled == true && old.IntervalMinutes == server.IntervalMinutes
                        ? old.NextBackupUtc ?? DateTimeOffset.UtcNow.AddMinutes(server.IntervalMinutes)
                        : DateTimeOffset.UtcNow.AddMinutes(server.IntervalMinutes);
            }
            Write(next);
        }
    }

    public void RecordAttempt(Guid serverId, DateTimeOffset now)
    {
        lock (_sync)
        {
            var next = Clone(_settings);
            var server = next.Servers.Find(s => s.Id == serverId);
            if (server == null) return;
            server.NextBackupUtc = server.AutoBackupEnabled ? now.AddMinutes(server.IntervalMinutes) : null;
            Write(next);
        }
    }

    private void Write(AppSettings next)
    {
        string temporary = FilePath + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, JsonOptions);
                stream.Flush(true);
            }
            if (File.Exists(FilePath)) File.Replace(temporary, FilePath, FilePath + ".bak");
            else File.Move(temporary, FilePath);
            _settings = next;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
