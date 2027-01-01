using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SkyAISync.Tests;

[TestClass]
public sealed class PendingPacketsTests : IDisposable
{
    // 只使用临时目录和虚构会话，测试不访问本机配置、云端或用户会话。
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("SkyPending-");
    private string FileFor(string code) => Path.Combine(root.FullName, Path.GetFileName(Packet.ObjectName(code)));
    private static string Code(int index) => index.ToString("X64");

    [TestMethod]
    public void Store_RestartAndRemoveKeepOnlyCiphertextUnderDigestName()
    {
        var packet = Packet.Seal(new(Guid.NewGuid(), ClientKind.Codex, Guid.NewGuid().ToString(), "sample",
            [new("user", "private"), new("assistant", "reply")]));
        var cache = new PendingPackets(root.FullName);
        cache.Prepare([packet.Code]);
        Assert.IsTrue(cache.Store(packet.Code, packet.Bytes));
        Assert.AreEqual(FileFor(packet.Code), Assert.ContainsSingle(Directory.GetFiles(root.FullName)));
        CollectionAssert.AreEqual(packet.Bytes, File.ReadAllBytes(FileFor(packet.Code)));
        var restarted = new PendingPackets(root.FullName);
        restarted.Prepare([packet.Code]);
        Assert.IsTrue(restarted.Contains(packet.Code));
        CollectionAssert.AreEqual(packet.Bytes, restarted.Read(packet.Code));
        restarted.Remove(packet.Code);
        Assert.IsFalse(restarted.Contains(packet.Code));
        Assert.IsNull(restarted.Read(packet.Code));
    }

    [TestMethod]
    public void Prepare_OnlyDeletesObsoletePackets()
    {
        // 名称近似的用户文件、其他扩展名和下层目录都不属于缓存。
        var cache = new PendingPackets(root.FullName);
        File.WriteAllBytes(FileFor(Code(1)), [1]);
        File.WriteAllBytes(FileFor(Code(2)), [2]);
        string interrupted = FileFor(Code(1)) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(interrupted, [4]);
        string nested = root.CreateSubdirectory("sub").FullName;
        var others = new[] { Path.Combine(root.FullName, "notes.sky"), FileFor(Code(2)) + ".bak", FileFor(Code(2)) + ".tmp",
            Path.Combine(nested, Path.GetFileName(FileFor(Code(3)))) };
        foreach (string path in others) File.WriteAllBytes(path, [3]);
        cache.Prepare([Code(1)]);
        Assert.IsTrue(cache.Contains(Code(1)));
        Assert.IsFalse(File.Exists(FileFor(Code(2))));
        Assert.IsFalse(File.Exists(interrupted));
        foreach (string path in others) CollectionAssert.AreEqual(new byte[] { 3 }, File.ReadAllBytes(path));
    }

    [TestMethod]
    public void Store_AccountsForPriorRoundsReplacementsAndRemovals()
    {
        // 用文件长度模拟已有的 512 MiB，避免在测试中真正写入大量数据。
        var codes = Enumerable.Range(1, 8).Select(Code).ToArray();
        foreach (string code in codes)
            using (var file = File.Create(FileFor(code))) file.SetLength(Packet.MaxBytes);
        var cache = new PendingPackets(root.FullName);
        cache.Prepare(codes);
        Assert.IsTrue(cache.Contains(codes[0]));
        Assert.IsFalse(cache.Store(Code(9), [1]));
        cache.Remove(codes[1]);
        Assert.IsTrue(cache.Store(Code(9), new byte[Packet.MaxBytes]));
        Assert.IsFalse(cache.Store(Code(10), [3]));
        Assert.IsTrue(cache.Store(codes[0], [2]));
        Assert.IsTrue(cache.Store(Code(10), [4]));
        Assert.IsFalse(cache.Store(Code(11), new byte[Packet.MaxBytes + 1]));
        using (var oversized = File.Create(FileFor(Code(12)))) oversized.SetLength(Packet.MaxBytes + 1);
        Assert.IsFalse(cache.Contains(Code(12)));
        Assert.IsNull(cache.Read(Code(12)));
    }

    [TestMethod]
    public void LockedFilesAndUnavailableDirectory_CannotBreakSyncOrLeavePartialFiles()
    {
        var cache = new PendingPackets(root.FullName);
        string file = FileFor(Code(1));
        File.WriteAllBytes(file, [7]);
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            cache.Prepare([Code(1)]);
            Assert.IsNull(cache.Read(Code(1)));
            Assert.IsFalse(cache.Store(Code(1), [8]));
            cache.Remove(Code(1));
        }
        Assert.AreEqual(file, Assert.ContainsSingle(Directory.GetFiles(root.FullName)));
        CollectionAssert.AreEqual(new byte[] { 7 }, File.ReadAllBytes(file));
        var unavailable = new PendingPackets(file);
        unavailable.Prepare([]);
        Assert.IsFalse(unavailable.Store(Code(1), [9]));
        Assert.IsNull(unavailable.Read(Code(1)));
    }

    [TestMethod]
    public void Links_CannotRedirectReadsWritesOrCleanup()
    {
        // 开发者模式关闭时普通用户可能没有创建符号链接的权限。
        string elsewhere = root.CreateSubdirectory("elsewhere").FullName;
        string target = Path.Combine(elsewhere, Path.GetFileName(FileFor(Code(1))));
        File.WriteAllBytes(target, [1]);
        string link = Path.Combine(root.FullName, "link");
        try
        {
            Directory.CreateSymbolicLink(link, elsewhere);
            File.CreateSymbolicLink(FileFor(Code(1)), target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070522))
        {
            Assert.Inconclusive("当前帐户不能创建符号链接。");
        }
        foreach (string folder in new[] { root.FullName, link, Path.Combine(link, "new") })
        {
            var cache = new PendingPackets(folder);
            cache.Prepare([]);
            Assert.IsFalse(cache.Contains(Code(1)));
            Assert.IsNull(cache.Read(Code(1)));
            Assert.IsFalse(cache.Store(Code(1), [9]));
            cache.Remove(Code(1));
        }
        Assert.IsTrue(File.Exists(FileFor(Code(1))));
        Assert.IsFalse(Directory.Exists(Path.Combine(elsewhere, "new")));
        CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(target));
    }

    public void Dispose() => root.Delete(recursive: true);
}
