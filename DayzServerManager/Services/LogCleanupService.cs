using DayzServerManager.Models;

namespace DayzServerManager.Services;

public sealed class LogCleanupService(SemaphoreSlim operationGate)
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".log", ".rpt", ".mdmp" };

    public static (List<LogFileEntry> Records, List<string> Warnings) Scan(string root, bool recursive, CancellationToken token)
    {
        root = PathRules.Normalize(root);
        PathRules.EnsureNoLinks(root);
        if (!Directory.Exists(root)) throw new IOException("profiles 目录不存在。");
        var records = new List<LogFileEntry>();
        var warnings = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                PathRules.EnsureNoLinks(directory);
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        PathRules.EnsureNoLinks(path);
                        if (Directory.Exists(path)) { if (recursive) pending.Push(path); continue; }
                        if (!Extensions.Contains(Path.GetExtension(path))) continue;
                        var info = new FileInfo(path);
                        records.Add(new() { FullPath = path, RelativePath = Path.GetRelativePath(root, path),
                            Length = info.Length, LastWriteUtc = info.LastWriteTimeUtc });
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { warnings.Add($"{path}：{ex.Message}"); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { warnings.Add($"{directory}：{ex.Message}"); }
        }
        return (records.OrderByDescending(r => r.LastWriteUtc).ToList(), warnings);
    }

    public async Task<DeleteResult> DeleteAsync(string root, IReadOnlyList<LogFileEntry> records)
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
                        if (!Extensions.Contains(Path.GetExtension(record.FullPath))) throw new IOException("文件类型不在清理范围内。");
                        SafeFileDeletion.Delete(record.FullPath, root, record.Length, record.LastWriteUtc);
                        result.Deleted++; result.Bytes += record.Length;
                    }
                    catch (Exception ex) { result.Errors.Add($"{record.RelativePath}：{ex.Message}"); }
                }
                return result;
            });
        }
        finally { operationGate.Release(); }
    }
}
