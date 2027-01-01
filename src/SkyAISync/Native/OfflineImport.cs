using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace SkyAISync;

// 先在独立副本中写入并复读。发布前再次锁住原文件并比对摘要，拒绝覆盖并发变化。
internal sealed class OfflineImport
{
    // 每轮自动导入独立持有索引快照记录；手动导入保留逐次撤销能力。
    internal sealed record IndexSnapshot(string File, byte[] Original, byte[] Latest);
    internal Dictionary<string, IndexSnapshot>? Batch { get; set; }
    private sealed record Change(string Root, string Target, string Copy, string? Original, byte[]? Before)
    {
        public byte[]? After { get; set; }
    }

    private readonly List<Change> changes = [];
    private readonly NativeClient client;
    private Action ensureIdle;
    private readonly Func<NativeClient>? codexProvider;
    private NativeClient? linked;
    public string Backup { get; }
    public NativeClient Target => client;

    internal OfflineImport(NativeClient client, string backupRoot, Action ensureIdle, Func<NativeClient>? codexProvider = null)
    {
        this.client = client;
        this.ensureIdle = ensureIdle;
        this.codexProvider = codexProvider;
        Backup = Path.Combine(backupRoot, $"{client.Kind}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
    }

    public static OfflineImport Create(NativeClient client)
    {
        // 命令行程序单独更新，桌面应用的版本不能证明它的存储格式兼容。
        if (client.IsGravityCli)
        {
            CheckClient(client.Kind);
            using var agy = Process.Start(new ProcessStartInfo(NativeClient.AgyPath, "--version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            });
            if (agy is null || !agy.WaitForExit(5000) || agy.ExitCode != 0 || agy.StandardOutput.ReadToEnd().Trim() != "1.6.4")
                throw new InvalidDataException(UiText.Get("UnsupportedVersion"));
        }
        return new(client,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyAISync", "Backups"),
            () => CheckClient(client.Kind), () =>
            {
                CheckClient(ClientKind.Codex);
                return new NativeClient(ClientKind.Codex, LocalScan.CodexHome, client.Project);
            });
    }

    // 已经过模型续答的 T3 线程还需更新它在本机持有的原生上下文，不能只更新侧栏。
    public NativeClient RequireCodex()
    {
        if (client.Kind != ClientKind.T3 || codexProvider is null)
            throw new InvalidDataException(UiText.Get("ProviderUnavailable"));
        // 关联索引的占用与版本错误属于 Codex，沿用原异常类型供手动导入处理。
        NativeClient CheckCodex()
        {
            try
            {
                var provider = codexProvider();
                if (linked is not null && provider != linked) throw Busy();
                if (linked is null) PrepareIndex(provider);
                else CheckSidecars(provider.Index);
                return provider;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                ex.Data[typeof(ClientKind)] = ClientKind.Codex;
                throw;
            }
        }
        linked = CheckCodex();
        ensureIdle += () => CheckCodex();
        return linked;
    }

    internal static void CheckClient(ClientKind kind)
    {
        string[] names = kind switch
        {
            // 多个发行通道可能共用同一数据目录，任何一个正在运行都必须阻止导入。
            ClientKind.T3 => ["T3 Code (Beta)", "T3 Code (Nightly)", "T3 Code", "t3"],
            ClientKind.Codex => ["Codex", "codex-app-server", "ChatGPT"],
            ClientKind.Dsh => ["DeepSeek Harness", "dsh"],
            ClientKind.Antigravity => ["Antigravity", "agy", "language_server", "language_server_windows_x64", "language_server_windows_arm64"],
            _ => throw Conversation.Invalid()
        };
        foreach (var name in names)
        {
            var running = Process.GetProcessesByName(name);
            foreach (var process in running) process.Dispose();
            if (running.Length > 0) throw Busy();
        }
        if (!SupportsVersion(kind, LocalScan.InstalledVersion(kind)))
            throw new InvalidDataException(UiText.Get("UnsupportedVersion"));
    }

    // Nightly 可能随构建更改存储结构，只放行已通过原生读写验证的具体版本。
    internal static bool SupportsVersion(ClientKind kind, string? version) => kind switch
    {
        ClientKind.T3 => version is "0.1.18" or "0.1.19-nightly.20261227.6859" or "0.1.19-nightly.20261227.6872"
            or "0.1.19-nightly.20270101.7111",
        // 仅增加已用随包原生服务或存储模块验证过读写往返的版本。
        ClientKind.Codex => version is "26.1218.6710.0" or "26.1218.14179.0",
        ClientKind.Dsh => version is "0.3.0-rc.5" or "0.4.0-rc.2",
        ClientKind.Antigravity => version == "2.43.1",
        _ => false
    };

    private static IOException Busy() => new(UiText.Get("ClientBusy"));

    internal static string SafePath(string root, string path)
    {
        string full = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(root, full);
        if (Path.IsPathRooted(relative) || relative is "." or ".." ||
            relative.StartsWith(@"..\", StringComparison.Ordinal) || relative.Contains(':'))
            throw Conversation.Invalid();

        // 不能沿目录联接或符号链接将客户端数据写进工作区。
        string current = Path.GetFullPath(root);
        foreach (string part in relative.Split(Path.DirectorySeparatorChar).Prepend(""))
        {
            current = Path.Combine(current, part);
            if ((Directory.Exists(current) || File.Exists(current)) &&
                File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) throw Conversation.Invalid();
        }
        return full;
    }

    private static void CheckSidecars(string path)
    {
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
            if (File.Exists(path + suffix)) throw Busy();
    }

    // Codex 正常退出后可能只把最新提交留在 WAL。进程检查通过后，先确认三个文件均无人持有，
    // 再让 SQLite 自己合并日志。禁止删除旁文件、创建缺失的索引或在发布期间重新整理数据库。
    private static void PrepareIndex(NativeClient target)
    {
        string path = target.Index;
        if (target.Kind == ClientKind.Codex && File.Exists(path + "-wal") && File.Exists(path + "-shm")
            && !File.Exists(path + "-journal"))
        {
            try
            {
                using (var main = File.Open(SafePath(target.Root, path), FileMode.Open, FileAccess.Read, FileShare.None))
                using (var wal = File.Open(SafePath(target.Root, path + "-wal"), FileMode.Open, FileAccess.Read, FileShare.None))
                using (File.Open(SafePath(target.Root, path + "-shm"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Span<byte> magic = stackalloc byte[4];
                    if (wal.Length > 0 && (wal.Length < 32 || wal.Read(magic) != 4 ||
                        magic is not [0x37, 0x7f, 0x06, 0x82 or 0x83])) throw Busy();
                }
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1
                }.ToString());
                db.Open();
                db.Verify();
            }
            catch (IOException) { throw Busy(); }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) { throw Busy(); }
        }
        CheckSidecars(path);
    }

    public string Stage(string target, bool existing, NativeClient? provider = null)
    {
        if (provider is not null && provider != linked) throw Conversation.Invalid();
        string root = (provider ?? client).Root;
        target = SafePath(root, target);
        CheckSidecars(target);
        if (File.Exists(target) != existing) throw Conversation.Conflict();
        string relative = Path.GetRelativePath(root, target);
        if (provider is not null) relative = Path.Combine("linked-codex", relative);
        string staged = Path.Combine(Backup, "staged", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
        string? original = null;
        byte[]? hash = null;
        if (!existing)
        {
            changes.Add(new(root, target, staged, null, null));
            return staged;
        }
        using var input = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None);
        var output = File.Open(staged, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (output) input.CopyTo(output);
            hash = Digest(staged);
            input.Position = 0;
            if (!hash.SequenceEqual(SHA256.HashData(input))) throw Busy();
            // 只复用本轮连续写入的共享索引。每次仍核对首份备份和上一次成功发布的摘要；
            // 客户端重启写过文件、备份缺失或内容改变时，先为当前状态重新建备份。
            if (Batch is null || target != client.Index || !Batch.TryGetValue(target, out var snapshot) ||
                !snapshot.Latest.SequenceEqual(hash) || !File.Exists(snapshot.File) ||
                !snapshot.Original.SequenceEqual(Digest(snapshot.File)))
            {
                original = Path.Combine(Backup, "original", relative);
                Directory.CreateDirectory(Path.GetDirectoryName(original)!);
                File.Copy(staged, original);
                if (!hash.SequenceEqual(Digest(original))) throw Busy();
            }
            changes.Add(new(root, target, staged, original, hash));
            return staged;
        }
        catch
        {
            // 尚未登记到本轮替换清单，失败时也要清理刚创建的工作副本。
            File.Delete(staged);
            throw;
        }
    }

    private static byte[] Digest(string path)
    {
        using var file = File.OpenRead(path);
        return SHA256.HashData(file);
    }

    public bool Apply(Conversation incoming)
    {
        incoming.Validate(client.Project.Key, client.Kind);
        client.CheckTarget(incoming);
        if (!Directory.Exists(client.Project.Folder)) throw new InvalidDataException(UiText.Get("MissingFolder"));
        ensureIdle();
        if (client.Kind != ClientKind.Dsh) PrepareIndex(client);
        var entry = client.Sessions().SingleOrDefault(s => s.Id == incoming.Id);
        var current = entry is null ? null : client.Read(incoming.Id);
        int first = incoming.MissingFrom(current);
        if (first < 0) return false;

        try
        {
            switch (client.Kind)
            {
                case ClientKind.T3: T3History.Write(this, client, incoming, first); break;
                case ClientKind.Codex: CodexLog.Write(this, client, incoming, entry, first); break;
                case ClientKind.Dsh: DshLog.Write(this, client, incoming, entry, first); break;
                case ClientKind.Antigravity: GravityData.Write(this, client, incoming, entry); break;
                default: throw Conversation.Invalid();
            }
            ensureIdle();
            // 备份期间产生的新增消息也必须参与前缀检查。
            if (current is not null && incoming.MissingFrom(client.Read(incoming.Id)) != first) throw Busy();
            foreach (var change in changes)
            {
                // 只安装已完整落盘的独立文件，不丢弃尚未合并的事务。
                CheckSidecars(change.Copy);
                change.After = Digest(change.Copy);
            }
            Replace(undo: false);
            if (Batch is not null)
            {
                foreach (var change in changes.Where(c => c.Target == client.Index && c.Before is not null))
                    Batch[change.Target] = change.Original is not null
                        ? new(change.Original, change.Before!, change.After!)
                        : Batch[change.Target] with { Latest = change.After! };
            }
            return true;
        }
        finally
        {
            foreach (var change in changes) File.Delete(change.Copy);
        }
    }

    public void Undo()
    {
        // 整轮快照只供手动恢复，不能把它当作单条会话之前的状态。
        if (Batch is not null) throw new InvalidOperationException();
        Replace(undo: true);
    }

    private void Replace(bool undo)
    {
        ensureIdle();
        using var lease = client.Kind == ClientKind.Dsh ? DshLog.Acquire(changes.Single().Target) : null;
        var locks = new List<FileStream>();
        var committed = new Stack<(string Target, string? Previous)>();
        var temporary = new List<string>();
        try
        {
            foreach (var item in changes)
            {
                SafePath(item.Root, item.Target);
                CheckSidecars(item.Target);
                byte[]? expected = undo ? item.After : item.Before;
                if (expected is null)
                {
                    if (File.Exists(item.Target)) throw Busy();
                    continue;
                }
                var handle = new FileStream(item.Target, FileMode.Open, FileAccess.Read, FileShare.Delete);
                locks.Add(handle);
                if (!expected.SequenceEqual(SHA256.HashData(handle))) throw Busy();
            }
            ensureIdle();
            foreach (var item in changes)
            {
                string? source = undo ? item.Original : item.Copy;
                string? previous = null;
                string sibling = item.Target + ".sky-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                if (source is not null)
                {
                    File.Copy(source, sibling);
                    temporary.Add(sibling);
                    if (!Digest(sibling).SequenceEqual((undo ? item.Before : item.After)!)) throw Busy();
                }
                ensureIdle();
                CheckSidecars(item.Target);
                if (undo || item.Before is not null)
                {
                    previous = sibling + ".old";
                    if (source is null) File.Move(item.Target, previous);
                    else File.Replace(sibling, item.Target, previous);
                }
                else File.Move(sibling, item.Target);
                committed.Push((item.Target, previous));
            }
        }
        catch
        {
            foreach (var (target, old) in committed)
            {
                if (old is null) File.Delete(target);
                else File.Move(old, target, true);
            }
            throw;
        }
        finally
        {
            foreach (var file in locks) file.Dispose();
            foreach (var file in temporary) File.Delete(file);
        }
        foreach (var (_, old) in committed)
            if (old is not null) File.Delete(old);
    }
}
