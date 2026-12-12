using System.Diagnostics;
using System.IO.Compression;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DayzServerManager;
using DayzServerManager.Models;
using DayzServerManager.Services;
using DayzServerManager.ViewModels;
using DayzServerManager.Views;
using SukiUI.Controls;

internal static class Checks
{
    private static int _passed;
    private static string _root = "";
    private static ServerProfile _server = null!;
    private static SettingsService _settings = null!;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly BackupService Backup = new(Gate);

    [STAThread]
    private static int Main(string[] args)
    {
        string artifacts = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/checks");
        Directory.CreateDirectory(artifacts);
        _root = Path.Combine(artifacts, "fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        try
        {
            BackendAsync().GetAwaiter().GetResult();
            RenderAndCheckUi(artifacts);
            Console.WriteLine($"PASS: {_passed} checks. UI previews: {artifacts}");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            // Only delete the fixture directory created by this invocation, never a configured server path.
            if (PathRules.IsWithin(_root, artifacts) && Path.GetFileName(_root).StartsWith("fixture-"))
            {
                try { Directory.Delete(_root, true); }
                catch (Exception ex) { Console.Error.WriteLine($"Fixture cleanup: {ex.Message}"); }
            }
        }
    }
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS: " + name); _passed++;
    }
    private static async Task RejectAsync(Func<Task> action, string name)
    {
        bool rejected = false;
        try { await action(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { rejected = true; }
        Check(rejected, name);
    }
    private static void Reject(Action action, string name) => RejectAsync(() => { action(); return Task.CompletedTask; }, name).GetAwaiter().GetResult();

    private static async Task BackendAsync()
    {
        string a = Path.Combine(_root, "甲", "storage_1"), b = Path.Combine(_root, "乙", "storage_1");
        Directory.CreateDirectory(Path.Combine(a, "empty")); Directory.CreateDirectory(b);
        await File.WriteAllTextAsync(Path.Combine(a, "玩家.bin"), "玩家存档 A");
        await File.WriteAllTextAsync(Path.Combine(b, "玩家.bin"), "玩家存档 B");
        string config = Path.Combine(_root, "serverDZ.cfg"); await File.WriteAllTextAsync(config, "hostname=\"测试服\";");
        _server = new ServerProfile { Name = "切尔纳鲁斯 / 测试服", ServerDirectory = _root,
            ProfilesDirectory = Path.Combine(_root, "profiles"), BackupDirectory = Path.Combine(_root, "backups"),
            BackupSources = [a, b, config], AutoBackupEnabled = true };
        Directory.CreateDirectory(_server.ProfilesDirectory);
        _settings = new SettingsService(Path.Combine(_root, "settings"));
        _settings.SaveServers([_server], true);
        var persisted = new SettingsService(Path.Combine(_root, "settings"));
        Check(persisted.Snapshot().Servers.Single().BackupSources.Count == 3, "JSON settings round trip");
        _server.Name = "正式测试服";
        Check(persisted.Snapshot().Servers.Single().Name != _server.Name, "unsaved edits do not change scheduler snapshot");
        _settings.SaveServers([_server], true);
        Check(File.Exists(_settings.FilePath + ".bak"), "atomic settings replacement retains previous version");
        var scheduled = _settings.Snapshot().Servers.Single();
        Check(!BackupScheduler.IsDue(scheduled, scheduled.NextBackupUtc!.Value.AddTicks(-1))
            && BackupScheduler.IsDue(scheduled, scheduled.NextBackupUtc.Value), "scheduler due boundary");
        _settings.RecordAttempt(_server.Id, DateTimeOffset.UtcNow);
        Check(new SettingsService(Path.GetDirectoryName(_settings.FilePath)!).Snapshot().Servers.Single().NextBackupUtc > DateTimeOffset.UtcNow,
            "next attempt survives reload");
        string output = _server.BackupDirectory;
        _server.BackupDirectory = Path.Combine(a, "backup");
        Reject(() => PathRules.ValidateBackup(_server), "output inside source rejected");
        _server.BackupDirectory = output;
        _server.BackupSources.Add(Path.Combine(a, "empty"));
        Reject(() => PathRules.ValidateBackup(_server), "overlapping sources rejected");
        _server.BackupSources.RemoveAt(3);
        Check(!PathRules.IsWithin(Path.Combine(_root, "profiles-other", "x.log"), _server.ProfilesDirectory), "sibling prefix is outside deletion root");

        var archive = await Backup.RunAsync(_server);
        await BackupService.VerifyAsync(archive.FullPath);
        Check(archive.Manifest.Files.Count == 3, "multiple sources merged and SHA256 verified");
        using (var zip = ZipFile.OpenRead(archive.FullPath))
        {
            Check(zip.GetEntry("01_storage_1/玩家.bin") != null && zip.GetEntry("02_storage_1/玩家.bin") != null,
                "same-name source folders remain separate");
            Check(zip.GetEntry("01_storage_1/empty/") != null, "empty directory preserved");
        }
        var duplicate = await Backup.RunAsync(_server);
        Check(duplicate.FullPath != archive.FullPath && File.Exists(archive.FullPath), "same-second backup never overwrites");
        string tampered = Path.Combine(_root, "tampered.zip");
        File.Copy(archive.FullPath, tampered);
        using (var zip = ZipFile.Open(tampered, ZipArchiveMode.Update))
        {
            zip.GetEntry("01_storage_1/玩家.bin")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("01_storage_1/玩家.bin").Open());
            writer.Write("玩家存档 B");
        }
        await RejectAsync(() => BackupService.VerifyAsync(tampered), "modified archive fails content verification");
        var now = DateTimeOffset.UtcNow;
        archive.Manifest.StartedUtc = now.AddHours(-24);
        Check(!archive.IsExpiredAt(now) && archive.IsExpiredAt(now.AddTicks(1)), "rolling 24-hour boundary");
        int before = Directory.GetFiles(output, "*.zip").Length;
        using (var locked = new FileStream(Path.Combine(a, "玩家.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await RejectAsync(() => Backup.RunAsync(_server), "locked source fails whole backup");
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel(); await RejectAsync(() => Backup.RunAsync(_server, canceled.Token), "canceled backup rejected");
        }
        void CancelAfterFirstFile(BackupProgress progress) { if (progress.Message.StartsWith("打包 1/")) Backup.CancelCurrent(); }
        Backup.ProgressChanged += CancelAfterFirstFile;
        try { await RejectAsync(() => Backup.RunAsync(_server), "mid-backup cancellation discards partial archive"); }
        finally { Backup.ProgressChanged -= CancelAfterFirstFile; }
        Check(Directory.GetFiles(output, "*.zip").Length == before && Directory.GetFiles(output, "*.partial").Length == 0,
            "failed and canceled backups leave no successful or partial files");
        await Gate.WaitAsync();
        try { await RejectAsync(() => Backup.RunAsync(_server), "disk mutation gate prevents overlap"); }
        finally { Gate.Release(); }

        string root = _server.ProfilesDirectory;
        Directory.CreateDirectory(Path.Combine(root, "ExpansionMod", "Logs"));
        string deletable = Path.Combine(root, "script.LOG"), held = Path.Combine(root, "current.RPT"),
            changed = Path.Combine(root, "crash.mdmp"), nested = Path.Combine(root, "ExpansionMod", "Logs", "ai.log"),
            protectedFile = Path.Combine(root, "settings.json");
        foreach (string file in new[] { deletable, held, changed, nested, protectedFile }) await File.WriteAllTextAsync(file, "original data");
        var scan = LogCleanupService.Scan(root, true, default);
        Check(scan.Records.Count == 4 && LogCleanupService.Scan(root, false, default).Records.Count == 3,
            "case-insensitive whitelist and optional recursion");
        await File.AppendAllTextAsync(changed, " appended");
        var logs = new LogCleanupService(Gate);
        using (var locked = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            var result = await logs.DeleteAsync(root, scan.Records);
            Check(result.Deleted == 2 && result.Errors.Count == 2 && File.Exists(held) && File.Exists(changed),
                "exclusive-handle deletion skips active and changed logs");
        }
        Check(File.Exists(protectedFile), "non-log source preserved");
        var forbidden = new LogFileEntry { FullPath = protectedFile, RelativePath = "settings.json", Length = new FileInfo(protectedFile).Length,
            LastWriteUtc = File.GetLastWriteTimeUtc(protectedFile) };
        Check((await logs.DeleteAsync(root, [forbidden])).Deleted == 0, "deletion rechecks extension whitelist");
        var outsider = new LogFileEntry { FullPath = Path.Combine(_root, "outside.log"), RelativePath = "../outside.log" };
        await File.WriteAllTextAsync(outsider.FullPath, "outside");
        Check((await logs.DeleteAsync(root, [outsider])).Deleted == 0 && File.Exists(outsider.FullPath), "deletion refuses outside path");
        var wrongOwner = new ServerProfile { Id = Guid.NewGuid(), BackupDirectory = output };
        Check((await Backup.DeleteAsync(wrongOwner, [duplicate])).Deleted == 0 && File.Exists(duplicate.FullPath), "backup deletion checks server identity");
        Check((await Backup.DeleteAsync(_server, [duplicate])).Deleted == 1 && !File.Exists(duplicate.FullPath), "managed backup deletion succeeds");
        await File.WriteAllTextAsync(Path.Combine(output, "unrelated.zip"), "not our archive");
        Check(BackupService.List(_server).Records.Count == 1, "backup listing excludes unrelated ZIP files");
        File.Delete(Path.Combine(output, "unrelated.zip"));
        string corrupted = Path.Combine(_root, "bad-settings"); Directory.CreateDirectory(corrupted);
        await File.WriteAllTextAsync(Path.Combine(corrupted, "settings.json"), "broken JSON");
        bool invalid = false;
        try { _ = new SettingsService(corrupted); } catch (System.Text.Json.JsonException) { invalid = true; }
        Check(invalid && await File.ReadAllTextAsync(Path.Combine(corrupted, "settings.json")) == "broken JSON", "corrupt settings preserved");
        var scheduledSettings = _settings.Snapshot();
        scheduledSettings.Servers[0].BackupDirectory = Path.Combine(_root, "scheduled-backups");
        scheduledSettings.Servers[0].NextBackupUtc = DateTimeOffset.UtcNow.AddHours(-5);
        string scheduledDirectory = Path.Combine(_root, "scheduled-settings"); Directory.CreateDirectory(scheduledDirectory);
        await File.WriteAllTextAsync(Path.Combine(scheduledDirectory, "settings.json"),
            System.Text.Json.JsonSerializer.Serialize(scheduledSettings, SettingsService.JsonOptions));
        var scheduleStore = new SettingsService(scheduledDirectory);
        var scheduler = new BackupScheduler(scheduleStore, Backup) { IsPaused = true };
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(BackupProgress value) { if (!value.IsRunning) finished.TrySetResult(true); }
        Backup.ProgressChanged += Completed;
        scheduler.Start();
        try
        {
            await Task.Delay(5500);
            Check(!Directory.Exists(scheduledSettings.Servers[0].BackupDirectory), "paused scheduler does not write backup");
            scheduler.IsPaused = false;
            Check(await Task.WhenAny(finished.Task, Task.Delay(15000)) == finished.Task, "scheduler actually executes an overdue backup");
        }
        finally { await scheduler.StopAsync(); Backup.ProgressChanged -= Completed; }
        Check(Directory.GetFiles(scheduledSettings.Servers[0].BackupDirectory, "*.zip").Length == 1
            && scheduleStore.Snapshot().Servers[0].NextBackupUtc > DateTimeOffset.UtcNow,
            "missed intervals coalesce into one run and advance schedule");
    }

    private static void Pump()
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromMilliseconds(800)) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Thread.Sleep(10); }
    }
    private static void RenderAndCheckUi(string artifacts)
    {
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        var window = new MainWindow();
        var dialogs = new DesktopDialogs(() => window);
        var scheduler = new BackupScheduler(_settings, Backup);
        var vm = new MainWindowViewModel(_settings, Backup, scheduler, new LogCleanupService(Gate), dialogs);
        window.DataContext = vm;
        window.Show(); Pump();
        Check(vm.Backup.Records.Count == 1, "UI loads real backup records");
        Check(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "存档备份"), "backup page loads");
        using (var frame = window.CaptureRenderedFrame())
        { Check(frame != null, "headless UI renders pixels"); frame!.Save(Path.Combine(artifacts, "backup-page.png"), PngBitmapEncoderOptions.Default); }
        var sideMenu = window.GetVisualDescendants().OfType<SukiSideMenu>().Single();
        sideMenu.SelectedItem = sideMenu.Items[1]; Pump();
        vm.Logs.ScanCommand.Execute(null); Pump();
        Check(vm.Logs.Records.Count == 2, "log page scans through bound view model command");
        using (var frame = window.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, "logs-page.png"), PngBitmapEncoderOptions.Default);
        vm.AddServerCommand.Execute(null); Pump();
        Check(vm.Servers.Count == 2 && vm.HasUnsavedChanges && vm.Backup.Server == vm.SelectedServer && vm.Logs.Records.Count == 0,
            "server selection propagates to both pages and clears stale records");
        vm.SelectedServer = vm.Servers[0];
        sideMenu.SelectedItem = sideMenu.Items[0];
        window.Width = 1100; window.Height = 820; Pump();
        using (var frame = window.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, "backup-page-minimum.png"), PngBitmapEncoderOptions.Default);
        window.Hide(); Check(!window.IsVisible, "window can hide without discarding view model");
        window.Show(); Pump(); Check(window.DataContext == vm, "window reopens with same view model");
        vm.StopClock(); window.Close();
    }
}
