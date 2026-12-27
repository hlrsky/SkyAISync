using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace SkyAISync;

// 先在独立副本中写入并复读。发布前再次锁住原文件并比对摘要，拒绝覆盖并发变化。
internal sealed class OfflineImport
{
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
        linked = codexProvider();
        CheckSidecars(linked.Index);
        ensureIdle += () =>
        {
            if (codexProvider() != linked) throw Busy();
            CheckSidecars(linked.Index);
        };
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

    // Nightly 可能随构建更改存储结构，只放行双机往返实验已核对的具体版本。
    internal static bool SupportsVersion(ClientKind kind, string? version) => kind switch
    {
        ClientKind.T3 => version is "0.1.18" or "0.1.19-nightly.20261227.6859" or "0.1.19-nightly.20261227.6872",
        ClientKind.Codex => version == "26.1218.6710.0",
        ClientKind.Dsh => version == "0.3.0-rc.5",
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
        if (existing)
        {
            original = Path.Combine(Backup, "original", relative);
            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            using var input = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None);
            using (var output = File.Open(original, FileMode.CreateNew, FileAccess.Write)) input.CopyTo(output);
            hash = Digest(original);
            input.Position = 0;
            if (!hash.SequenceEqual(SHA256.HashData(input))) throw Busy();
            File.Copy(original, staged);
        }
        changes.Add(new(root, target, staged, original, hash));
        return staged;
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
        if (client.Kind != ClientKind.Dsh) CheckSidecars(client.Index);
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
            return true;
        }
        finally
        {
            foreach (var change in changes) File.Delete(change.Copy);
        }
    }

    public void Undo() => Replace(undo: true);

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
