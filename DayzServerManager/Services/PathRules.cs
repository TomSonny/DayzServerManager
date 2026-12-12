using DayzServerManager.Models;

namespace DayzServerManager.Services;

public static class PathRules
{
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new IOException("请选择完整的文件或文件夹路径。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static bool IsWithin(string path, string root)
    {
        path = Normalize(path);
        root = Normalize(root);
        return path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    public static void EnsureNoLinks(string path)
    {
        for (string? current = Normalize(path); current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"不跟随符号链接或目录联接：{current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public static void ValidateBackup(ServerProfile server)
    {
        if (string.IsNullOrWhiteSpace(server.Name)) throw new IOException("请填写服务端名称。");
        if (server.IntervalMinutes is < 1 or > 525600) throw new IOException("备份间隔必须为 1 至 525600 分钟。");
        string output = Normalize(server.BackupDirectory);
        EnsureNoLinks(output);
        if (server.BackupSources.Count == 0) throw new IOException("请至少添加一个备份来源。");
        var sources = server.BackupSources.Select(Normalize).ToArray();
        for (int i = 0; i < sources.Length; i++)
        {
            string source = sources[i];
            EnsureNoLinks(source);
            if (!Directory.Exists(source) && !File.Exists(source)) throw new IOException($"来源不存在：{source}");
            if (IsWithin(output, source) || IsWithin(source, output))
                throw new IOException("备份输出目录与来源不能相同，也不能互相包含。");
            for (int j = 0; j < i; j++)
                if (IsWithin(source, sources[j]) || IsWithin(sources[j], source))
                    throw new IOException($"备份来源重复或存在父子目录重叠：{source}");
        }
    }

}
