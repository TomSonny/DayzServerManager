using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DayzServerManager.Services;

public static class SafeFileDeletion
{
    // Delete through the exclusively opened handle: a writer cannot reopen between inspection and deletion.
    public static void Delete(string path, string root, long expectedLength, DateTime expectedWriteUtc,
        Action<FileStream>? validate = null)
    {
        path = PathRules.Normalize(path);
        if (!PathRules.IsWithin(path, root) || path.Equals(PathRules.Normalize(root), StringComparison.OrdinalIgnoreCase))
            throw new IOException("文件超出允许删除的目录。");
        PathRules.EnsureNoLinks(path);
        using var handle = CreateFileW(path, 0x80010000, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "文件正被占用或没有删除权限");
        var actual = new StringBuilder(32768);
        uint count = GetFinalPathNameByHandleW(handle, actual, (uint)actual.Capacity, 0);
        if (count == 0 || count >= actual.Capacity) throw new IOException("无法核对实际文件路径。");
        string resolved = actual.ToString();
        if (resolved.StartsWith(@"\\?\UNC\")) resolved = @"\\" + resolved[8..];
        else if (resolved.StartsWith(@"\\?\")) resolved = resolved[4..];
        if (!PathRules.Normalize(resolved).Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("实际文件路径发生变化，已跳过。");
        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length != expectedLength || File.GetLastWriteTimeUtc(handle) != expectedWriteUtc)
            throw new IOException("文件在扫描后发生变化，请刷新后重试。");
        validate?.Invoke(stream);
        PathRules.EnsureNoLinks(path);
        var disposition = new FileDisposition { DeleteFile = true };
        if (!SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<FileDisposition>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDisposition { [MarshalAs(UnmanagedType.Bool)] public bool DeleteFile; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint sharing, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        ref FileDisposition information, uint size);
}
