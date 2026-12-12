using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
using DayzServerManager.Models;

namespace DayzServerManager.Services;

public sealed class BackupService(SemaphoreSlim operationGate)
{
    public const string ManifestEntry = "_DayzServerManager/manifest.json";
    private CancellationTokenSource? _currentCancellation;
    public bool IsRunning { get; private set; }
    public bool IsOperationBusy => operationGate.CurrentCount == 0;
    public event Action<BackupProgress>? ProgressChanged;
    public void CancelCurrent() { lock (operationGate) _currentCancellation?.Cancel(); }

    public async Task<BackupRecord> RunAsync(ServerProfile server, CancellationToken cancellationToken = default)
    {
        if (!await operationGate.WaitAsync(0, cancellationToken)) throw new IOException("已有备份或清理任务正在执行。");
        string? temporary = null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (operationGate) _currentCancellation = cancellation;
        var token = cancellation.Token;
        IsRunning = true;
        void Report(double percent, string message) => ProgressChanged?.Invoke(new(server.Id, true, percent, message));
        string result = "备份已结束";
        try
        {
            Report(0, $"{server.Name}：检查备份来源");
            return await Task.Run(async () =>
            {
                PathRules.ValidateBackup(server);
                var manifest = new BackupManifest
                {
                    ServerId = server.Id, StartedUtc = DateTimeOffset.UtcNow,
                    Sources = server.BackupSources.Select(PathRules.Normalize).ToList()
                };
                var files = new List<(string Source, string Entry)>();
                var directories = new List<string>();
                for (int i = 0; i < manifest.Sources.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    string source = manifest.Sources[i];
                    string name = Path.GetFileName(source);
                    string prefix = $"{i + 1:00}_{(string.IsNullOrEmpty(name) ? "root" : name)}";
                    if (File.Exists(source)) files.Add((source, prefix));
                    else
                    {
                        var pending = new Stack<string>();
                        pending.Push(source);
                        while (pending.TryPop(out var directory))
                        {
                            token.ThrowIfCancellationRequested();
                            PathRules.EnsureNoLinks(directory);
                            string relative = Path.GetRelativePath(source, directory);
                            directories.Add(prefix + (relative == "." ? "" : "/" + relative.Replace('\\', '/')) + "/");
                            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                            {
                                PathRules.EnsureNoLinks(path);
                                if (Directory.Exists(path)) pending.Push(path);
                                else files.Add((path, prefix + "/" + Path.GetRelativePath(source, path).Replace('\\', '/')));
                            }
                        }
                    }
                }
                string output = PathRules.Normalize(server.BackupDirectory);
                Directory.CreateDirectory(output);
                PathRules.EnsureNoLinks(output);
                string safeName = new(server.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
                safeName = safeName.Trim().TrimEnd('.');
                if (safeName.Length > 60) safeName = safeName[..60];
                string destination = Path.Combine(output,
                    $"Backup-{safeName}_{manifest.StartedUtc.ToLocalTime():yyyy-MM-dd_HH-mm-ss}_{manifest.BackupId:N}.zip");
                temporary = destination + ".partial";
                using (var outputStream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    using (var archive = new ZipArchive(outputStream, ZipArchiveMode.Create, true))
                    {
                        foreach (string directory in directories) archive.CreateEntry(directory);
                        byte[] buffer = new byte[131072];
                        for (int i = 0; i < files.Count; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            var file = files[i];
                            PathRules.EnsureNoLinks(file.Source);
                            await using var input = new FileStream(file.Source, FileMode.Open, FileAccess.Read,
                                FileShare.ReadWrite | FileShare.Delete, buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan);
                            long initialLength = input.Length;
                            DateTime initialWrite = File.GetLastWriteTimeUtc(input.SafeFileHandle);
                            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                            var progressClock = Stopwatch.StartNew();
                            Report(i * 80d / Math.Max(1, files.Count), $"正在打包：{Path.GetFileName(file.Source)}");
                            await using (var entryStream = archive.CreateEntry(file.Entry, CompressionLevel.Fastest).Open())
                            {
                                long copied = 0;
                                int read;
                                while ((read = await input.ReadAsync(buffer, token)) > 0)
                                {
                                    await entryStream.WriteAsync(buffer.AsMemory(0, read), token);
                                    hash.AppendData(buffer, 0, read);
                                    copied += read;
                                    if (copied > initialLength) throw new IOException($"读取时文件持续增长，请稍后重试：{file.Source}");
                                    if (progressClock.ElapsedMilliseconds >= 250)
                                    {
                                        Report((i + copied / (double)Math.Max(1, initialLength)) * 80d / Math.Max(1, files.Count),
                                            $"{Path.GetFileName(file.Source)}：{FileSize.Format(copied)} / {FileSize.Format(initialLength)}");
                                        progressClock.Restart();
                                    }
                                }
                                if (copied != initialLength || input.Length != initialLength
                                    || File.GetLastWriteTimeUtc(input.SafeFileHandle) != initialWrite)
                                    throw new IOException($"读取时文件发生变化，请稍后重试：{file.Source}");
                            }
                            manifest.Files.Add(new(file.Entry, initialLength, Convert.ToHexString(hash.GetHashAndReset())));
                            Report((i + 1) * 80d / Math.Max(1, files.Count), $"打包 {i + 1}/{files.Count}：{Path.GetFileName(file.Source)}");
                        }
                        manifest.CompletedUtc = DateTimeOffset.UtcNow;
                        await using var metadata = archive.CreateEntry(ManifestEntry).Open();
                        await JsonSerializer.SerializeAsync(metadata, manifest, SettingsService.JsonOptions, token);
                    }
                    outputStream.Flush(true);
                }
                Report(85, "校验压缩包内容");
                await VerifyAsync(temporary, token);
                token.ThrowIfCancellationRequested();
                PathRules.EnsureNoLinks(output);
                File.Move(temporary, destination, false);
                temporary = null;
                result = $"{server.Name}：打包完成，{files.Count} 个文件（运行中存档一致性未验证）";
                return ReadRecord(destination, server.Id) ?? throw new IOException("无法读取已生成的备份记录。");
            }, token);
        }
        catch (OperationCanceledException) { result = $"{server.Name}：备份已取消"; throw; }
        catch (Exception ex) { result = $"{server.Name}：备份失败，{ex.Message}"; throw; }
        finally
        {
            if (temporary != null)
            {
                try { File.Delete(temporary); }
                catch (IOException) { result += "；临时包未能删除，可在输出目录查看 .partial 文件"; }
                catch (UnauthorizedAccessException) { result += "；临时包未能删除：权限不足"; }
            }
            lock (operationGate) _currentCancellation = null;
            IsRunning = false;
            operationGate.Release();
            ProgressChanged?.Invoke(new(server.Id, false, 100, result));
        }
    }

    public static BackupManifest? ReadManifest(ZipArchive archive)
    {
        var entry = archive.GetEntry(ManifestEntry);
        if (entry == null) return null;
        if (entry.Length > 64 * 1024 * 1024) throw new IOException("备份清单过大，已跳过。");
        using var stream = entry.Open();
        var manifest = JsonSerializer.Deserialize<BackupManifest>(stream, SettingsService.JsonOptions);
        return manifest is { Owner: "DayzServerManager", Version: 1 } && manifest.BackupId != Guid.Empty
            && manifest.ServerId != Guid.Empty && manifest.StartedUtc != default && manifest.Files != null
            ? manifest : null;
    }

    public static BackupRecord? ReadRecord(string path, Guid serverId)
    {
        PathRules.EnsureNoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var manifest = ReadManifest(archive);
        if (manifest == null || manifest.ServerId != serverId) return null;
        return new BackupRecord
        {
            FullPath = path, Manifest = manifest, Length = stream.Length,
            LastWriteUtc = File.GetLastWriteTimeUtc(stream.SafeFileHandle)
        };
    }

    public static async Task VerifyAsync(string path, CancellationToken token = default)
    {
        using var archive = ZipFile.OpenRead(path);
        var manifest = ReadManifest(archive) ?? throw new IOException("压缩包缺少有效的备份清单。");
        if (manifest.Files.Select(f => f.EntryName).Distinct(StringComparer.Ordinal).Count() != manifest.Files.Count)
            throw new IOException("备份清单存在重复条目。");
        foreach (var file in manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            var entry = archive.GetEntry(file.EntryName) ?? throw new IOException($"压缩包缺少文件：{file.EntryName}");
            if (entry.Length != file.Length) throw new IOException($"文件长度校验失败：{file.EntryName}");
            await using var content = entry.Open();
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(content, token));
            if (hash != file.Sha256) throw new IOException($"文件内容校验失败：{file.EntryName}");
        }
    }

    public static (List<BackupRecord> Records, List<string> Warnings) List(ServerProfile server)
    {
        var records = new List<BackupRecord>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(server.BackupDirectory) || !Directory.Exists(server.BackupDirectory)) return (records, warnings);
        PathRules.EnsureNoLinks(server.BackupDirectory);
        foreach (string path in Directory.EnumerateFiles(server.BackupDirectory, "*.zip"))
        {
            try { if (ReadRecord(path, server.Id) is { } record) records.Add(record); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            { warnings.Add($"{Path.GetFileName(path)}：{ex.Message}"); }
        }
        int partials = Directory.EnumerateFiles(server.BackupDirectory, "*.zip.partial").Count();
        if (partials > 0) warnings.Add($"输出目录有 {partials} 个未完成的临时包（可能仍在生成）。");
        return (records.OrderByDescending(r => r.Manifest.StartedUtc).ToList(), warnings);
    }

    public async Task<DeleteResult> DeleteAsync(ServerProfile server, IReadOnlyList<BackupRecord> records)
    {
        if (!await operationGate.WaitAsync(0)) throw new IOException("正在备份或清理，请完成后重试。");
        try
        {
            return await Task.Run(() =>
            {
                var result = new DeleteResult();
                foreach (var record in records)
                {
                    try
                    {
                        SafeFileDeletion.Delete(record.FullPath, server.BackupDirectory, record.Length, record.LastWriteUtc, stream =>
                        {
                            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, true);
                            var manifest = ReadManifest(archive);
                            if (manifest?.ServerId != server.Id || manifest.BackupId != record.Manifest.BackupId)
                                throw new IOException("备份身份校验失败，已跳过。");
                        });
                        result.Deleted++; result.Bytes += record.Length;
                    }
                    catch (Exception ex) { result.Errors.Add($"{record.FileName}：{ex.Message}"); }
                }
                return result;
            });
        }
        finally { operationGate.Release(); }
    }
}
