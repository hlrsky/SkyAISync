using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkyAISync;

internal sealed class SyncReport
{
    public bool Paired { get; set; }
    public int Shared { get; set; }
    public int Uploaded { get; set; }
    public int Imported { get; set; }
    public int Pending { get; set; }
    // 已下载的密文仍计入等待，必须实际落入原生客户端后才算导入。
    public int Cached { get; set; }
    public int MissingRollouts { get; set; }
    public int Conflicts { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
    public string? ProblemProject { get; set; }
    // 等待数按会话统计，排查提示则按原因和客户端去重。
    public HashSet<ClientKind> BusyClients { get; } = [];
    public HashSet<ClientKind> UnsupportedClients { get; } = [];
    public HashSet<ClientKind> MissingClients { get; } = [];

    // 预检和实际写入都可能受阻。只识别程序明确标记的原因，普通读写异常不等于客户端占用。
    internal void NoteBlock(ClientKind kind, Exception error)
    {
        if (error.Data[typeof(ClientKind)] is ClientKind affected) kind = affected;
        if (error is IOException && error.Message == UiText.Get("ClientBusy")) BusyClients.Add(kind);
        else if (error is InvalidDataException && error.Message == UiText.Get("UnsupportedVersion")) UnsupportedClients.Add(kind);
        else if (error is InvalidOperationException && error.Message == UiText.Get("RegisterProject")) MissingClients.Add(kind);
    }
}

// 每次只跑一轮。远端目录只记录已读回核对的包，发布中断后下一轮重新按内容核对。
internal sealed class AutoSync(Transfer transfer, Func<NativeClient, OfflineImport>? createEdit = null,
    PendingPackets? pending = null, Action<ClientKind>? checkClient = null)
{
    // 对话尚未结束或格式不支持时，同一进程内只重读有变化的日志，不反复解码大文件。
    private readonly Dictionary<ChatKey, string> unreadable = [];

    public async Task<SyncReport> RunAsync(StorageSettings storage, ProjectBinding[] projects, ClientSource[] sources,
        CancellationToken stop)
    {
        var report = new SyncReport();
        if (storage.Pair is not { Enabled: true } pair) return report;
        var active = projects.Where(p => !storage.Excluded.Contains(p.Key)).OrderBy(p => p.Key).ToArray();
        var keys = active.Select(p => p.Key).ToArray();
        var ownKey = pair.CatalogKey(storage, false);
        var mine = await SyncCatalog.ReadAsync(transfer, ownKey, stop);
        if (mine is not null && mine.Device != pair.Device)
            throw new InvalidDataException(UiText.Get("PairUsed"));
        var other = await SyncCatalog.ReadAsync(transfer, pair.CatalogKey(storage, true), stop);
        if (other is null && pair.Secondary)
        {
            // 加入端须先看到第一台发布的加密目录，避免输错存储后误报配对。
            return report;
        }
        report.Paired = other is not null;
        var own = (mine?.Items ?? []).ToDictionary(i => i.Key);
        var peer = (other?.Items ?? []).ToDictionary(i => i.Key);
        bool dirty = mine is null || !mine.Projects.SequenceEqual(keys);
        int changes = 0;
        var common = active.Where(p => other?.Projects.Contains(p.Key) == true).ToArray();
        report.Shared = common.Length;
        var deferred = new List<(NativeClient Client, SyncItem Item)>();
        var batch = new Dictionary<string, OfflineImport.IndexSnapshot>();

        async Task PublishAsync()
        {
            if (!dirty) return;
            var next = new SyncCatalog(pair.Device, keys, own.Values.ToArray());
            await transfer.PutVerifiedAsync(ownKey, next.Encrypt(ownKey), stop, create: mine is null);
            mine = next;
            dirty = false;
            changes = 0;
        }

        // 先登记本机可参与的项目，两边都存在相同根目录映射时才传会话。
        await PublishAsync();
        foreach (var project in common)
        {
            foreach (var source in sources)
            {
                stop.ThrowIfCancellationRequested();
                var client = source.For(project);
                int format = client.IsGravityCli ? Conversation.GravityCliFormat : 1;
                var incoming = peer.Values.Where(i => i.Key.Project == project.Key &&
                    i.Key.Kind == client.Kind && i.Key.Format == format).ToArray();
                if (source.Kind != ClientKind.Dsh && !File.Exists(client.Index))
                {
                    // 未安装的客户端没有待接收记录时，不影响其他客户端正常同步。
                    if (incoming.Length > 0)
                    {
                        report.Pending += incoming.Length;
                        report.ProblemProject = project.Name;
                        report.MissingClients.Add(client.Kind);
                    }
                    continue;
                }
                Dictionary<string, SessionEntry> sessions;
                try { sessions = client.Sessions().ToDictionary(s => s.Id); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    report.Failed++;
                    report.ProblemProject = project.Name;
                    continue;
                }
                bool blocked = false;
                foreach (string id in incoming.Select(i => i.Key.Id).Union(sessions.Keys))
                {
                    stop.ThrowIfCancellationRequested();
                    var key = new ChatKey(project.Key, client.Kind, format, id);
                    sessions.TryGetValue(id, out var entry);
                    own.TryGetValue(key, out var previous);
                    peer.TryGetValue(key, out var remote);
                    try
                    {
                        // 删除、归档和取消项目同步都不传播。也不把本机已移除的会话反复导回来。
                        if (entry is null && previous is not null) continue;
                        string? stamp = Revision(client, entry);
                        // 分页索引有时保留了问答却没有完整日志。只接收对端密文，禁止凭索引重建或覆盖。
                        if (client.Kind == ClientKind.Codex && entry is not null && stamp is null)
                        {
                            if (remote is not null && remote.Digest != previous?.Digest && remote.Code != previous?.Previous)
                            {
                                if (pending is not null) deferred.Add((client, remote));
                                report.Pending++;
                                report.MissingRollouts++;
                                report.ProblemProject = project.Name;
                            }
                            continue;
                        }
                        if (entry is not null && previous is null && remote is null &&
                            !Eligible(entry, pair.Since)) continue;

                        bool unchanged = stamp is not null && previous?.Revision == stamp;
                        if (unchanged && (remote is null || previous!.Digest == remote.Digest ||
                            previous.Previous == remote.Code)) continue;
                        // 客户端未退出时先继续处理本地上传，最后再预取等待导入的密文。
                        if (remote is not null && (entry is null || unchanged) && (createEdit is null || checkClient is not null))
                        {
                            if (!blocked)
                            {
                                try { (checkClient ?? OfflineImport.CheckClient)(client.Kind); }
                                catch (Exception ex) when (ex is IOException or InvalidDataException)
                                {
                                    report.NoteBlock(client.Kind, ex);
                                    blocked = true;
                                }
                            }
                            if (blocked)
                            {
                                if (pending is not null) deferred.Add((client, remote));
                                report.Pending++;
                                report.ProblemProject = project.Name;
                                continue;
                            }
                        }
                        if (stamp is not null && unreadable.GetValueOrDefault(key) == stamp)
                        {
                            report.Skipped++;
                            continue;
                        }
                        Conversation? local;
                        try
                        {
                            local = entry is null ? null : client.ReadEntry(entry);
                            unreadable.Remove(key);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or JsonException)
                        {
                            if (stamp is not null && entry?.File is not null) unreadable[key] = stamp;
                            report.Skipped++;
                            continue;
                        }
                        if (stamp != Revision(client, entry)) throw new IOException();
                        int imported = report.Imported;
                        var next = await ReconcileAsync(client, key, local, previous, remote, report, batch, stop);
                        if (next is not null)
                        {
                            // 只使用本机的变更标记，禁止沿用对端文件时间。刚完成导入时重新定位本机日志。
                            if (report.Imported != imported)
                                stamp = Revision(client, client.Sessions().Single(s => s.Id == id));
                            next = next with { Revision = stamp };
                        }
                        if (next is not null && next != previous)
                        {
                            own[key] = next;
                            dirty = true;
                            changes++;
                        }
                    }
                    // 存储授权影响整轮传输，即使在单个包上传或下载时失效也须交给界面提示重新登录。
                    catch (Exception ex) when (AliyunLogin.IsLoginError(ex)) { throw; }
                    catch (InvalidDataException ex) when (ex.Message == UiText.Get("HistoryConflict"))
                    {
                        // 分歧时保留本机原件和对方的独立密文，不按时间戳覆盖任何一边。
                        report.Conflicts++;
                        report.ProblemProject = project.Name;
                    }
                    catch (Exception ex) when (ex is IOException || ex.Message == UiText.Get("Incomplete") ||
                        ex.Message == UiText.Get("RegisterProject") || ex.Message == UiText.Get("UnsupportedVersion"))
                    {
                        report.NoteBlock(client.Kind, ex);
                        // 预检后客户端也可能重新打开，仍需保留已经下载的包。
                        if (pending is not null && remote is not null &&
                            (ex.Message == UiText.Get("ClientBusy") || ex.Message == UiText.Get("UnsupportedVersion")))
                            deferred.Add((client, remote));
                        report.Pending++;
                        report.ProblemProject = project.Name;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 单条记录不兼容不影响其余会话，不显示第三方错误中的正文和签名地址。
                        report.Failed++;
                        report.ProblemProject = project.Name;
                    }
                    // 初次同步可能有几百条历史记录，分批发布以便中断后从已验证的进度继续。
                    if (changes >= 10) await PublishAsync();
                }
                await PublishAsync();
            }
        }
        if (pending is not null) await PrefetchAsync(deferred, report, stop);
        return report;
    }

    // 等待退出期间只把验证过的原始密文落盘，不修改客户端索引，也不向对端确认导入。
    private async Task PrefetchAsync(List<(NativeClient Client, SyncItem Item)> deferred, SyncReport report,
        CancellationToken stop)
    {
        pending!.Prepare(deferred.Select(p => p.Item.Code));
        bool full = false;
        foreach (var (client, item) in deferred)
        {
            stop.ThrowIfCancellationRequested();
            if (pending.Contains(item.Code))
            {
                report.Cached++;
                continue;
            }
            if (full) continue;
            try
            {
                var bytes = await transfer.FindAsync(item.Code, stop) ?? throw Conversation.Invalid();
                VerifyPacket(client, item, bytes);
                if (pending.Store(item.Code, bytes)) report.Cached++;
                else full = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !AliyunLogin.IsLoginError(ex))
            {
                // 单个远端包缺失或损坏时保留等待状态，下轮继续尝试。
                report.Failed++;
                report.ProblemProject = client.Project.Name;
            }
        }
    }

    private static string? Revision(NativeClient client, SessionEntry? entry)
    {
        if (entry is null) return null;
        if (entry.File is null) return entry.Updated;
        string path = client.Kind == ClientKind.Codex ? CodexLog.FileFor(client, entry) : entry.File;
        var file = new FileInfo(path);
        return file.Exists ? $"{file.LastWriteTimeUtc.Ticks}-{file.Length}" : null;
    }

    private static bool Eligible(SessionEntry entry, DateTimeOffset since)
    {
        if (since == DateTimeOffset.MinValue) return true;
        if (entry.File is not null) return File.GetLastWriteTimeUtc(entry.File) >= since.UtcDateTime;
        return DateTimeOffset.TryParse(entry.Updated, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
            out var changed) && changed >= since;
    }

    private async Task<SyncItem?> ReconcileAsync(NativeClient client, ChatKey key, Conversation? local,
        SyncItem? previous, SyncItem? remote, SyncReport report, Dictionary<string, OfflineImport.IndexSnapshot> batch,
        CancellationToken stop)
    {
        string? digest = local is null ? null : Fingerprint(local);
        if (remote is not null && remote.Digest == digest)
            return previous?.Digest == digest ? previous : remote;
        if (previous is not null && previous.Digest == digest &&
            (remote is null || previous.Previous == remote.Code)) return previous;

        // 先比较共同前缀，再决定写入方向。不同的传输码、标题或本地路径不构成新会话。
        if (remote is not null && previous?.Previous != remote.Code && previous?.Code != remote.Code)
        {
            var incoming = await FetchAsync(client, remote, stop);
            if (incoming.MissingFrom(local) >= 0)
            {
                stop.ThrowIfCancellationRequested();
                var edit = (createEdit ?? OfflineImport.Create)(client);
                // 只有自动新增会话会连续改同一大索引，续写已有历史仍逐条保留完整备份。
                if (local is null && client.Kind is ClientKind.T3 or ClientKind.Codex) edit.Batch = batch;
                stop.ThrowIfCancellationRequested();
                if (edit.Apply(incoming)) report.Imported++;
                return remote;
            }
        }

        if (local is null) return null;
        if (previous is not null)
        {
            if (previous.Digest == digest) return previous with { Previous = remote?.Code };
            var baseline = await FetchAsync(client, previous, stop);
            if (local.MissingFrom(baseline) < 0) throw Conversation.Conflict();
        }
        string code = await transfer.SendAsync(local, stop);
        report.Uploaded++;
        return new(key, digest!, code, remote?.Code);
    }

    private async Task<Conversation> FetchAsync(NativeClient client, SyncItem item, CancellationToken stop)
    {
        // 只使用本轮授权目录指定的对象。磁盘缓存即使被替换也不能跳过认证或阻断重新下载。
        if (pending?.Read(item.Code) is { } cached)
        {
            try { return VerifyPacket(client, item, cached); }
            catch (Exception ex) when (ex is InvalidDataException or CryptographicException or JsonException)
            {
                pending.Remove(item.Code);
            }
        }
        byte[] bytes = await transfer.FindAsync(item.Code, stop) ?? throw Conversation.Invalid();
        return VerifyPacket(client, item, bytes);
    }

    // 从云端下载与从本地预取目录读取共用相同的项目、客户端、会话及内容校验。
    private static Conversation VerifyPacket(NativeClient client, SyncItem item, byte[] bytes)
    {
        var chat = new Packet(item.Code, bytes).Decode(client.Project.Key, client.Kind);
        client.CheckTarget(chat);
        if (chat.Id != item.Key.Id || chat.Format != item.Key.Format || Fingerprint(chat) != item.Digest)
            throw Conversation.Invalid();
        return chat;
    }

    private static string Fingerprint(Conversation chat)
    {
        // 只按实际问答或原生步骤去重，避免两台机器来回修改标题造成无限回传。
        byte[] bytes = chat.Gravity is null ? JsonSerializer.SerializeToUtf8Bytes(chat.Lines)
            : JsonSerializer.SerializeToUtf8Bytes(chat.Gravity.Tables[1]);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
