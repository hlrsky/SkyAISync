using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.RegularExpressions;

namespace SkyAISync;

// 只缓存已验证的密文包，不保存传输码或会话元数据。
internal sealed class PendingPackets(string root)
{
    private const long Capacity = 512L * 1024 * 1024;
    private long? used;

    internal static PendingPackets ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyAISync", "Pending"));

    private static string Name(string code) => Path.GetFileName(Packet.ObjectName(code));

    // 禁止沿任一上级目录的联接或符号链接读写，允许稍后按需建立尚不存在的目录。
    private bool SafeFolder()
    {
        if (!Path.IsPathFullyQualified(root)) return false;
        for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
            if (dir.Attributes != (FileAttributes)(-1) && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
        return true;
    }

    private FileInfo? Locate(string code)
    {
        if (!SafeFolder()) return null;
        var file = new FileInfo(Path.Combine(root, Name(code)));
        return file.Attributes != (FileAttributes)(-1) &&
            (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ? null : file;
    }

    // 缓存不可用时仍由上层正常收发。容量未统计成功前不能假定目录为空。
    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException
        or SecurityException or ArgumentException or NotSupportedException or InvalidDataException;

    internal void Prepare(IEnumerable<string> neededCodes)
    {
        used = null;
        try { used = Scan(neededCodes.Select(Name).ToHashSet(StringComparer.Ordinal)); }
        catch (Exception ex) when (Unavailable(ex)) { }
    }

    private long? Scan(HashSet<string>? needed)
    {
        if (!SafeFolder()) return null;
        if (!Directory.Exists(root)) return 0;
        long total = 0;
        foreach (var file in new DirectoryInfo(root).EnumerateFiles())
        {
            // 只认本程序生成的摘要文件名及同目录中断写入留下的临时文件，不递归清理。
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                !Regex.IsMatch(file.Name, @"\A[A-F0-9]{64}\.sky(?:\.[a-f0-9]{32}\.tmp)?\z")) continue;
            long length = file.Length;
            if (needed is not null && !needed.Contains(file.Name))
            {
                try { file.Delete(); continue; }
                catch (Exception ex) when (Unavailable(ex)) { } // 尚被占用的旧包仍计入配额。
            }
            total += length;
        }
        return total;
    }

    internal bool Contains(string code)
    {
        try { return Locate(code) is { Exists: true, Length: > 0 and <= Packet.MaxBytes }; }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    internal byte[]? Read(string code)
    {
        try
        {
            if (Locate(code) is not { Exists: true } file) return null;
            using var input = file.OpenRead();
            // 按实际打开的文件长度限流，禁止异常文件触发超量分配。
            long length = input.Length;
            if (length is <= 0 or > Packet.MaxBytes) return null;
            byte[] bytes = new byte[length];
            input.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal bool Store(string code, byte[] bytes)
    {
        if (bytes.Length is 0 or > Packet.MaxBytes) return false;
        try
        {
            if (Locate(code) is not { } file || (used ??= Scan(null)) is not long size) return false;
            long next = size - (file.Exists ? file.Length : 0) + bytes.Length;
            if (next > Capacity) return false;
            // 先独占写入同目录的新文件，关闭后原子替换，失败时原包仍可用。
            Directory.CreateDirectory(root);
            string temporary = file.FullName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (output) output.Write(bytes);
                File.Move(temporary, file.FullName, overwrite: true);
                used = next;
                return true;
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    internal void Remove(string code)
    {
        try
        {
            if (Locate(code) is not { Exists: true } file) return;
            long length = file.Length;
            file.Delete();
            used -= length;
        }
        catch (Exception ex) when (Unavailable(ex)) { }
    }
}
