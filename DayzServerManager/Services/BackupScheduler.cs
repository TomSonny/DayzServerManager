namespace DayzServerManager.Services;

public sealed class BackupScheduler(SettingsService settings, BackupService backup)
{
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    public bool IsPaused { get; set; }
    public event Action<string>? Error;
    public void Start() => _loop = RunAsync();
    public static bool IsDue(Models.ServerProfile server, DateTimeOffset now) =>
        server.AutoBackupEnabled && server.NextBackupUtc.HasValue && server.NextBackupUtc <= now;

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token);
                if (IsPaused || backup.IsOperationBusy) continue;
                foreach (var id in settings.Snapshot().Servers.Select(s => s.Id))
                {
                    if (_stop.IsCancellationRequested || IsPaused) break;
                    if (backup.IsOperationBusy) break;
                    var server = settings.Snapshot().Servers.Find(s => s.Id == id);
                    if (server == null || !IsDue(server, DateTimeOffset.UtcNow)) continue;
                    // Persist the next attempt before starting, so a crash does not create a rapid retry loop.
                    settings.RecordAttempt(server.Id, DateTimeOffset.UtcNow);
                    try { await backup.RunAsync(server); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { Error?.Invoke($"{server.Name}：{ex.Message}"); }
                    settings.RecordAttempt(server.Id, DateTimeOffset.UtcNow);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) { IsPaused = true; Error?.Invoke($"自动备份已暂停：{ex.Message}"); }
        }
    }

    public async Task StopAsync() { _stop.Cancel(); await _loop; }
}
