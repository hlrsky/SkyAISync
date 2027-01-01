using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SkyAISync.Tests;

[TestClass]
public sealed class NativeTests : IDisposable
{
    // 只在独立临时用户目录操作虚构会话，不依赖真实客户端进程或存储授权。
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("SkyNative-");
    private const string Id = "019be001-a123-7438-b457-123456789abc";
    private readonly Guid project = Guid.NewGuid();

    private NativeClient Client(ClientKind kind, string side = "B")
    {
        string home = root.CreateSubdirectory(side).FullName;
        string folder = root.CreateSubdirectory($"项目-{side}").FullName;
        return new(kind, home, new(project, folder, false));
    }

    private OfflineImport Edit(NativeClient client, Action? check = null) =>
        new(client, Path.Combine(root.FullName, "backups"), check ?? (() => { }));

    private Conversation Sample(ClientKind kind) => new(project, kind, Id, "Example",
        [new("user", "turn 12"), new("assistant", "reply 12")], "codex", "demo");

    [TestMethod]
    [DataRow("0.1.18", true)]
    [DataRow("0.1.19-nightly.20261227.6859", true)]
    [DataRow("0.1.19-nightly.20261227.6860", false)]
    [DataRow("0.1.19-nightly.20261227.6872", true)]
    [DataRow("0.1.19-nightly.20261227.6873", false)]
    // 已在 RedmiG 的实际表结构副本及随包投影读取模块中验证。
    [DataRow("0.1.19-nightly.20270101.7111", true)]
    [DataRow("0.1.19-nightly.20270101.7112", false)]
    [DataRow("0.1.19", false)]
    [DataRow(null, false)]
    public void T3_OnlyTestedBuildsMayImport(string? version, bool allowed)
    {
        // 版本号不做范围比较，避免一次 Nightly 验证意外放开所有后续构建。
        Assert.AreEqual(allowed, OfflineImport.SupportsVersion(ClientKind.T3, version));
        Assert.IsFalse(OfflineImport.SupportsVersion(ClientKind.Codex, version));
    }

    // 按本次隔离往返实测的桌面版本开放，邻近的未测版本仍需拒绝写入。
    [TestMethod]
    [DataRow("26.1218.14179.0", true, false)]
    [DataRow("26.1218.14180.0", false, false)]
    [DataRow("0.4.0-rc.2", false, true)]
    [DataRow("0.4.0-rc.3", false, false)]
    public void OnlyVerifiedCodexAndDshVersionsMayImport(string version, bool codex, bool dsh)
    {
        Assert.AreEqual(codex, OfflineImport.SupportsVersion(ClientKind.Codex, version));
        Assert.AreEqual(dsh, OfflineImport.SupportsVersion(ClientKind.Dsh, version));
    }

    // 进度消息可以先于整轮完成，运行期间不能发布截断的问答。
    [TestMethod]
    public void T3_ActiveRunBlocksExportUntilCompletion()
    {
        var client = Client(ClientKind.T3);
        Seed(client);
        var chat = Sample(client.Kind);
        Edit(client).Apply(chat);
        using (var db = NativeDb.Open(client.Index, true))
            db.Execute("INSERT INTO orchestration_v2_projection_runs VALUES(@p0,NULL)", Id);
        Assert.Throws<InvalidDataException>(() => client.Read(Id));
        using (var db = NativeDb.Open(client.Index, true))
            db.Execute("UPDATE orchestration_v2_projection_runs SET completed_at='done'");
        CollectionAssert.AreEqual(chat.Lines, client.Read(Id).Lines);
    }

    // 历史轮次被打断的进度消息不应阻塞后续完整问答；中断的正式答复仍然不可用。
    [TestMethod]
    public void T3_OnlyInterruptedProgressCanBeSkippedBeforeCompletedAnswer()
    {
        var client = Client(ClientKind.T3);
        Seed(client);
        var chat = Sample(client.Kind);
        Edit(client).Apply(chat);
        using (var db = NativeDb.Open(client.Index, true))
        {
            db.Execute("""
                UPDATE orchestration_v2_projection_turn_items SET ordinal=3 WHERE type='assistant_message';
                INSERT INTO orchestration_v2_projection_turn_items VALUES
                    ('progress',@p0,2,'assistant_message','interrupted','now','{"phase":"commentary","text":"partial"}')
                """, Id);
        }
        CollectionAssert.AreEqual(chat.Lines, client.Read(Id).Lines);
        using (var db = NativeDb.Open(client.Index, true))
            db.Execute("UPDATE orchestration_v2_projection_turn_items SET payload_json='{}' WHERE turn_item_id='progress'");
        Assert.Throws<InvalidDataException>(() => client.Read(Id));
    }

    // 原生服务正常退出后可能仍有已提交的 WAL。只允许 SQLite 在独占检查通过后自行收尾。
    [TestMethod]
    public void Codex_IdleWalPreservesCommittedRowsAndRejectsActiveConnections()
    {
        var client = Client(ClientKind.Codex);
        Seed(client);
        var chat = Sample(client.Kind);
        string copy = root.CreateSubdirectory("wal").FullName;
        var files = new[] { client.Index, client.Index + "-wal", client.Index + "-shm" };
        using (var db = NativeDb.Open(client.Index, true))
        {
            db.Execute("PRAGMA journal_mode=WAL; CREATE TABLE retained(id INTEGER); INSERT INTO retained VALUES(7);");
            foreach (var file in files) File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
            Assert.Throws<IOException>(() => Edit(client).Apply(chat));
            Assert.AreEqual(7L, db.Value("SELECT id FROM retained"));
        }
        foreach (var file in files) File.Copy(Path.Combine(copy, Path.GetFileName(file)), file, true);
        Assert.Throws<IOException>(() => Edit(client, () => throw new IOException()).Apply(chat));
        Assert.IsTrue(File.Exists(client.Index + "-wal"));
        var edit = Edit(client);
        Assert.IsTrue(edit.Apply(chat));
        Assert.IsFalse(File.Exists(client.Index + "-wal"));
        CollectionAssert.AreEqual(chat.Lines, client.Read(Id).Lines);
        edit.Undo();
        using var restored = NativeDb.Open(client.Index);
        Assert.AreEqual(7L, restored.Value("SELECT id FROM retained"));
        Assert.AreEqual(0L, restored.Value("SELECT count(*) FROM threads"));
    }

    // 同一轮导入数百条会话不应重复保留整库；用户自行改动数据库后必须重新备份。
    [TestMethod]
    public void AutomaticImport_ReusesOnlyContinuousVerifiedIndexSnapshots()
    {
        var client = Client(ClientKind.T3);
        Seed(client);
        var original = File.ReadAllBytes(client.Index);
        var batch = new Dictionary<string, OfflineImport.IndexSnapshot>();
        void Add()
        {
            var edit = Edit(client);
            edit.Batch = batch;
            Assert.IsTrue(edit.Apply(Sample(client.Kind) with { Id = Guid.NewGuid().ToString() }));
        }
        string[] Copies() => Directory.GetFiles(root.FullName, "statev2.sqlite", SearchOption.AllDirectories)
            .Where(p => p != client.Index).ToArray();
        Add();
        Add();
        var first = Assert.ContainsSingle(Copies());
        CollectionAssert.AreEqual(original, File.ReadAllBytes(first));
        using (var db = NativeDb.Open(client.Index, true)) db.Execute("PRAGMA user_version=41");
        var modified = File.ReadAllBytes(client.Index);
        Add();
        Assert.HasCount(2, Copies());
        CollectionAssert.AreEqual(modified, File.ReadAllBytes(Copies().Single(p => p != first)));
        Assert.HasCount(3, client.Sessions());
    }

    [TestMethod]
    public void Packet_AuthenticatesDataAndDestination()
    {
        var chat = Sample(ClientKind.T3);
        var packet = Packet.Seal(chat);
        Assert.DoesNotContain("reply 12", Encoding.UTF8.GetString(packet.Bytes));
        Assert.DoesNotContain(packet.Code, Packet.ObjectName(packet.Code));
        Assert.AreNotEqual(packet.Code, Packet.Seal(chat).Code);
        CollectionAssert.AreEqual(chat.Lines, packet.Decode(project, chat.Kind).Lines);
        Assert.Throws<CryptographicException>(() => packet.Decode(Guid.NewGuid(), chat.Kind));
        Assert.Throws<InvalidDataException>(() => packet.Decode(project, ClientKind.Codex));
        packet.Bytes[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => packet.Decode(project, chat.Kind));
    }

    [TestMethod]
    public async Task Relay_OnlySendsCiphertextAndRetrievesSameChat()
    {
        using var http = new HttpClient(new RelayStub());
        var transport = new Transfer(new(StorageKind.Https, "https://relay.test/space"), http);
        var client = Client(ClientKind.Dsh);
        var original = Sample(client.Kind);
        string code = await transport.SendAsync(original, CancellationToken.None);
        var received = await transport.ReceiveAsync(code, client, CancellationToken.None);
        CollectionAssert.AreEqual(original.Lines, received.Lines);
        Assert.AreEqual(Id, received.Id);
    }

    [TestMethod]
    public async Task Relay_SuccessPageWithoutStoredPacket_CannotConfirmUpload()
    {
        // 普通网站可能对任意路径返回成功状态，不能据此判断换机数据已送达。
        using var http = new HttpClient(new RelayStub(returnHtml: true));
        var transport = new Transfer(new(StorageKind.Https, "https://relay.test/space"), http);
        await Assert.ThrowsAsync<InvalidDataException>(() => transport.SendAsync(Sample(ClientKind.T3), CancellationToken.None));
    }

    private sealed class RelayStub(bool returnHtml = false) : HttpMessageHandler
    {
        private byte[]? packet;
        private Uri? location;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Put)
            {
                location = request.RequestUri;
                Assert.StartsWith("https://relay.test/space/skyaisync/v1/", location!.AbsoluteUri);
                packet = await request.Content!.ReadAsByteArrayAsync(token);
                Assert.DoesNotContain("turn 12", Encoding.UTF8.GetString(packet));
                return new(HttpStatusCode.Created);
            }
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual(location, request.RequestUri);
            if (returnHtml) return new(HttpStatusCode.OK) { Content = new StringContent("<html></html>") };
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(packet!) };
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(3)]
    public void Import_RoundTripAndUndo_PreserveIdentityAndLocalState(int number)
    {
        var kind = (ClientKind)number;
        var a = Client(kind, "A");
        var b = Client(kind);
        Seed(a);
        Seed(b);
        var original = Sample(kind);
        Assert.IsTrue(Edit(a).Apply(original));
        Assert.IsTrue(Edit(b).Apply(Packet.Seal(a.Read(Id)).Decode(project, kind)));
        Assert.IsFalse(Edit(b).Apply(original));

        if (kind == ClientKind.Codex)
        {
            // 模拟原生 CLI 使用扩展路径重写索引后再回传。
            using var db = NativeDb.Open(a.Index, true);
            db.Execute("UPDATE threads SET rollout_path=@p0 || rollout_path, cwd=@p0 || cwd", @"\\?\");
        }
        var next = original with { Lines = [.. original.Lines, new("user", "turn 13"), new("assistant", "reply 13")] };
        Assert.IsTrue(Edit(b).Apply(next));
        var returning = Edit(a);
        Assert.IsTrue(returning.Apply(b.Read(Id)));
        Assert.IsFalse(Edit(a).Apply(original));
        Assert.HasCount(1, a.Sessions());
        CollectionAssert.AreEqual(next.Lines, a.Read(Id).Lines);
        returning.Undo();
        CollectionAssert.AreEqual(original.Lines, a.Read(Id).Lines);
    }

    [TestMethod]
    public void T3_ReturningSession_RequiresMatchingProviderAndRestoresBothFiles()
    {
        var t3 = Client(ClientKind.T3);
        var codex = Client(ClientKind.Codex, "local-codex") with { Project = t3.Project };
        var chat = Sample(ClientKind.T3);
        var provider = Sample(ClientKind.Codex) with { Id = Guid.NewGuid().ToString() };
        Seed(t3);
        Seed(codex);
        Assert.IsTrue(Edit(t3).Apply(chat));
        Assert.IsTrue(Edit(codex).Apply(provider));
        using (var db = NativeDb.Open(t3.Index, true))
        {
            // 已完成的运行必须保留，回传只延长与之关联的本机上下文。
            db.Execute("""
                INSERT INTO orchestration_v2_projection_runs VALUES(@p0,'done');
                UPDATE orchestration_v2_projection_threads SET active_provider_thread_id='on-this-pc';
                CREATE TABLE orchestration_v2_projection_provider_threads(provider_thread_id TEXT,thread_id TEXT,
                    owner_node_id TEXT,status TEXT,driver TEXT,payload_json TEXT);
                INSERT INTO orchestration_v2_projection_provider_threads VALUES('on-this-pc',@p0,NULL,'idle','codex',@p1);
                """, Id, JsonSerializer.Serialize(new { nativeThreadRef = new { nativeId = provider.Id, driver = "codex", strength = "strong" } }));
        }
        var next = chat with { Lines = [.. chat.Lines, new("user", "turn 13"), new("assistant", "reply 13")] };
        Assert.Throws<InvalidDataException>(() => Edit(t3).Apply(next));
        var edit = new OfflineImport(t3, Path.Combine(root.FullName, "backups"), () => { }, () => codex);
        Assert.IsTrue(edit.Apply(next));
        CollectionAssert.AreEqual(next.Lines, codex.Read(provider.Id).Lines);
        CollectionAssert.AreEqual(next.Lines, t3.Read(Id).Lines);
        edit.Undo();
        CollectionAssert.AreEqual(provider.Lines, codex.Read(provider.Id).Lines);
        CollectionAssert.AreEqual(chat.Lines, t3.Read(Id).Lines);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Codex_PaginatedHistory_ContinuesPhysicalOrdinalsAndRejectsGaps(bool extraId)
    {
        var client = Client(ClientKind.Codex);
        Seed(client);
        var chat = Sample(client.Kind);
        Assert.IsTrue(Edit(client).Apply(chat));
        string path = client.Sessions().Single().File!;
        if (extraId)
        {
            // 同一会话在新版索引里还可以带一个独立的日志标识。导入必须沿用该文件。
            string original = path;
            path = Path.ChangeExtension(original, null) + $"_{Guid.NewGuid():D}.jsonl";
            File.Move(original, path);
            using var db = NativeDb.Open(client.Index, true);
            db.Execute("UPDATE threads SET rollout_path=@p0 WHERE id=@p1", path, Id);
        }
        // 模拟分页日志，末尾包含不会被同步的统计事件，序号仍须覆盖这条记录。
        var rows = File.ReadAllLines(path).Select(line => JsonNode.Parse(line)!).ToList();
        rows[0]["payload"]!["history_mode"] = "paginated";
        rows.Add(JsonNode.Parse("""{"type":"token_usage_record","payload":{}}""")!);
        for (int i = 0; i < rows.Count; i++) rows[i]["ordinal"] = i;
        File.WriteAllLines(path, rows.Select(row => row.ToJsonString()));
        var next = chat with { Lines = [.. chat.Lines, new("user", "turn 13"), new("assistant", "reply 13")] };
        Assert.IsTrue(Edit(client).Apply(next));
        Assert.IsFalse(Edit(client).Apply(next));
        Assert.AreEqual(path, client.Sessions().Single().File);
        var written = File.ReadAllLines(path);
        Assert.IsTrue(written.Length > rows.Count);
        for (int i = 0; i < written.Length; i++)
            Assert.AreEqual(i, JsonNode.Parse(written[i])!["ordinal"]!.GetValue<int>());
        // 分页模式的原生界面从完成事件建立列表，只有模型上下文记录会导致侧栏中空白。
        var items = written.Skip(rows.Count).Select(line => JsonNode.Parse(line)!["payload"]!)
            .Where(p => p["type"]?.GetValue<string>() == "item_completed").ToArray();
        Assert.HasCount(2, items);
        Assert.AreEqual(Id, items[0]["thread_id"]!.GetValue<string>());
        Assert.AreEqual(items[0]["turn_id"]!.GetValue<string>(), items[1]["turn_id"]!.GetValue<string>());
        Assert.AreEqual("UserMessage", items[0]["item"]!["type"]!.GetValue<string>());
        Assert.AreEqual("AgentMessage", items[1]["item"]!["type"]!.GetValue<string>());
        Assert.AreEqual("reply 13", items[1]["item"]!["content"]![0]!["text"]!.GetValue<string>());
        CollectionAssert.AreEqual(next.Lines, client.Read(Id).Lines);
        rows[1]["ordinal"] = 3;
        written[1] = rows[1].ToJsonString();
        File.WriteAllLines(path, written);
        Assert.Throws<InvalidDataException>(() => client.Read(Id));
    }

    [TestMethod]
    public void Codex_ExtraIdMustBeValidAndCannotReplaceSessionId()
    {
        var client = Client(ClientKind.Codex);
        string rootPath = Path.Combine(client.Root, "sessions");
        string other = Guid.NewGuid().ToString();
        // 拒绝只在末尾匹配会话号、后缀不完整或日志头实际属于另一会话的记录。
        foreach (string ids in new[] { $"{other}_{Id}", $"{Id}_bad", $"{Id}_{Guid.Empty}", $"{Id}_{other}_more" })
        {
            var entry = new SessionEntry(Id, "", Path.Combine(rootPath, $"rollout-test-{ids}.jsonl"));
            Assert.Throws<InvalidDataException>(() => CodexLog.FileFor(client, entry));
        }
        Directory.CreateDirectory(rootPath);
        var path = Path.Combine(rootPath, $"rollout-test-{Id}_{other}.jsonl");
        var meta = new { id = other, cwd = client.Project.Folder, model_provider = "codex" };
        File.WriteAllText(path, JsonSerializer.Serialize(new { type = "session_meta", payload = meta }));
        Assert.Throws<InvalidDataException>(() => CodexLog.Read(client, new(Id, "", path)));
        File.Delete(path);
        Assert.Throws<FileNotFoundException>(() => CodexLog.Read(client, new(Id, "", path)));
    }

    [TestMethod]
    public void Codex_DesktopAndLegacyEvents_AreReadOncePerTurn()
    {
        var client = Client(ClientKind.Codex);
        Seed(client);
        Assert.IsTrue(Edit(client).Apply(Sample(client.Kind)));
        string path = client.Sessions().Single().File!;
        // 桌面版使用完成事件，不能把环境上下文或工具输出误作用户输入。
        File.AppendAllText(path, """
            {"type":"event_msg","payload":{"type":"task_started"}}
            {"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"context"}]}}
            {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","content":[{"type":"text","text":"hello"}]}}}
            {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"AgentMessage","content":[{"type":"Text","text":"world"}]}}}
            {"type":"event_msg","payload":{"type":"task_complete"}}
            """);
        var lines = client.Read(Id).Lines;
        Assert.HasCount(4, lines);
        Assert.AreEqual(new ChatLine("user", "hello"), lines[2]);
        Assert.AreEqual(new ChatLine("assistant", "world"), lines[3]);
    }

    [TestMethod]
    public void Dsh_NativeWriteLease_PreventsImportEvenWithoutOpenLogHandle()
    {
        var client = Client(ClientKind.Dsh);
        var chat = Sample(ClientKind.Dsh);
        Assert.IsTrue(Edit(client).Apply(chat));
        using var lease = DshLog.Acquire(client.Sessions().Single().File!);
        var next = chat with { Lines = [.. chat.Lines, new("user", "13"), new("assistant", "ok")] };
        Assert.Throws<IOException>(() => Edit(client).Apply(next));
        CollectionAssert.AreEqual(chat.Lines, client.Read(Id).Lines);
    }

    [TestMethod]
    public void T3_ClosedWalDatabase_StaysInWalModeAndAllowsUndo()
    {
        // 索引扫描不应创建阻碍离线写入的旁路文件，也不能更改用户的日志模式。
        var client = Client(ClientKind.T3);
        Seed(client);
        using (var db = NativeDb.Open(client.Index, true))
            Assert.AreEqual("wal", db.Value("PRAGMA journal_mode=WAL"));
        var before = File.ReadAllBytes(client.Index);
        Assert.AreEqual(0, ProjectIndex.Count(client.Kind, client.Root, client.Project.Folder));
        Assert.IsFalse(File.Exists(client.Index + "-shm"));
        var edit = Edit(client);
        Assert.IsTrue(edit.Apply(Sample(client.Kind)));
        Assert.AreEqual((byte)2, File.ReadAllBytes(client.Index)[18]);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(Path.Combine(edit.Backup, "original", "userdata", "statev2.sqlite")));
        edit.Undo();
        CollectionAssert.AreEqual(before, File.ReadAllBytes(client.Index));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Codex_OrphanAndLockedFiles_AreNeverOverwritten(bool extraId)
    {
        var client = Client(ClientKind.Codex);
        Seed(client);
        var chat = Sample(client.Kind);
        string sessions = Directory.CreateDirectory(Path.Combine(client.Root, "sessions")).FullName;
        // 新旧两种文件名都要阻止在索引缺失时重复创建同一会话。
        string suffix = extraId ? $"_{Guid.NewGuid():D}" : "";
        string orphan = Path.Combine(sessions, $"rollout-test-{Id}{suffix}.jsonl");
        File.WriteAllText(orphan, "keep");
        Assert.Throws<InvalidDataException>(() => Edit(client).Apply(chat));
        Assert.AreEqual("keep", File.ReadAllText(orphan));
        File.Delete(orphan);
        using (File.Open(client.Index, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => Edit(client).Apply(chat));
        Assert.IsEmpty(client.Sessions());
        Assert.IsEmpty(Directory.GetFiles(sessions, "*", SearchOption.AllDirectories));
    }

    [TestMethod]
    public void Codex_ClientStartsDuringPublish_RestoresEarlierFiles()
    {
        // 第一个文件落地后模拟用户启动客户端，已完成的替换也必须撤回。
        var client = Client(ClientKind.Codex);
        Seed(client);
        var before = File.ReadAllBytes(client.Index);
        var work = Edit(client, () =>
        {
            var dir = Path.Combine(client.Root, "sessions");
            if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.AllDirectories).Any())
                throw new IOException();
        });
        Assert.Throws<IOException>(() => work.Apply(Sample(client.Kind)));
        CollectionAssert.AreEqual(before, File.ReadAllBytes(client.Index));
        Assert.IsEmpty(Directory.EnumerateFiles(client.Root, "*.jsonl", SearchOption.AllDirectories));
    }

    [TestMethod]
    public void Dsh_ConflictAndBusy_NeverOverwrite()
    {
        var client = Client(ClientKind.Dsh);
        var chat = Sample(ClientKind.Dsh);
        Assert.IsTrue(Edit(client).Apply(chat));
        var path = client.Sessions().Single().File!;
        var original = File.ReadAllBytes(path);
        var other = chat with { Lines = [chat.Lines[0], new("assistant", "diverged")] };
        Assert.Throws<InvalidDataException>(() => Edit(client).Apply(other));
        Assert.Throws<IOException>(() => Edit(client, () => throw new IOException()).Apply(chat));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
    }

    [TestMethod]
    public void Codex_RunningOrChangedBetweenChecks_CannotCommit()
    {
        var client = Client(ClientKind.Codex);
        Seed(client);
        var chat = Sample(client.Kind);
        int calls = 0;
        var work = Edit(client, () =>
        {
            if (++calls == 2) File.AppendAllText(client.Index + "-wal", "busy");
        });
        Assert.Throws<IOException>(() => work.Apply(chat));
        Assert.IsFalse(Directory.Exists(Path.Combine(client.Root, "sessions")));
        File.Delete(client.Index + "-wal");
        Assert.IsTrue(Edit(client).Apply(chat));
        var newer = chat with { Lines = [.. chat.Lines, new("user", "13"), new("assistant", "ok")] };
        var changed = Edit(client);
        Assert.IsTrue(changed.Apply(newer));
        File.AppendAllText(client.Sessions().Single().File!, "\n");
        Assert.Throws<IOException>(changed.Undo);
    }

    [TestMethod]
    public void Antigravity_Cli_RequiresItsOwnProjectAndANativeDatabaseVersion()
    {
        var client = Client(ClientKind.Antigravity, "antigravity-cli");
        Seed(client);
        Conversation Cli(int steps) => Gravity(steps) with { Format = Conversation.GravityCliFormat };
        // 桌面索引不能代替命令行应用的本机项目登记。
        Assert.Throws<InvalidOperationException>(() => Edit(client).Apply(Cli(1)));
        using (var db = NativeDb.Open(client.Index, true))
            db.Execute("UPDATE conversation_summaries SET app_data_dir='antigravity-cli'");
        Assert.Throws<InvalidDataException>(() => Edit(client).Apply(Gravity(1)));
        Assert.IsTrue(Edit(client).Apply(Cli(1)));
        Assert.IsTrue(Edit(client).Apply(Cli(2)));
        var received = Packet.Seal(client.Read(Id)).Decode(project, client.Kind);
        Assert.IsFalse(Edit(client).Apply(received));
        Assert.Throws<InvalidDataException>(() => Edit(Client(ClientKind.Antigravity)).Apply(received));
        Assert.HasCount(1, client.Sessions());
        string path = Path.Combine(client.Root, "conversations", Id + ".db");
        using (var db = NativeDb.Open(path, true))
        {
            Assert.AreEqual(1L, db.Value("PRAGMA user_version"));
            // 若只改会话索引，原生回复会把来源路径写回来。轨迹也必须指向本机项目。
            var metadata = (byte[])db.Value("SELECT data FROM trajectory_metadata_blob WHERE id='main'")!;
            Assert.Contains(new Uri(client.Project.Folder).AbsoluteUri, Encoding.UTF8.GetString(metadata));
            Assert.Contains(Id, Encoding.UTF8.GetString(metadata));
            Assert.IsEmpty(received.Gravity!.Tables[^1]);
            db.Execute("PRAGMA user_version=2");
        }
        Assert.Throws<InvalidDataException>(() => Edit(client).Apply(Cli(3)));
    }

    [TestMethod]
    public void Antigravity_ReturnToOriginalProject_UsesLocalMappingAndSupportsUndo()
    {
        var a = Client(ClientKind.Antigravity, "A");
        var b = Client(ClientKind.Antigravity);
        Seed(a);
        Seed(b);
        // 两台机器只有项目码相同，工作区路径与原生项目 ID 均不同。
        using (var db = NativeDb.Open(b.Index, true))
            db.Execute("UPDATE conversation_summaries SET project_id='other'");
        Assert.IsTrue(Edit(a).Apply(Gravity(1)));
        Assert.IsTrue(Edit(b).Apply(Packet.Seal(a.Read(Id)).Decode(project, b.Kind)));
        using (var index = NativeDb.Open(b.Index))
        {
            Assert.AreEqual("other", index.Value("SELECT project_id FROM conversation_summaries WHERE conversation_id=@p0", Id));
            Assert.AreEqual(new Uri(b.Project.Folder).AbsoluteUri, index.Value(
                "SELECT json_extract(workspace_uris,'$[0]') FROM conversation_summaries WHERE conversation_id=@p0", Id));
        }
        Assert.IsTrue(Edit(b).Apply(Gravity(2)));
        var edit = Edit(a);
        Assert.IsTrue(edit.Apply(Packet.Seal(b.Read(Id)).Decode(project, a.Kind)));
        Assert.AreEqual(2, a.Read(Id).Gravity!.Tables[1].Length);
        Assert.IsFalse(Edit(a).Apply(b.Read(Id)));
        edit.Undo();
        Assert.AreEqual(1, a.Read(Id).Gravity!.Tables[1].Length);
        Assert.AreEqual(2, b.Read(Id).Gravity!.Tables[1].Length);
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(a.Project.Folder));
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(b.Project.Folder));
    }

    [TestMethod]
    public void Antigravity_MissingSteps_BlockBothExportAndOverwrite()
    {
        var client = Client(ClientKind.Antigravity);
        Seed(client);
        Assert.IsTrue(Edit(client).Apply(Gravity(1)));
        using (var db = NativeDb.Open(client.Index, true))
            db.Execute("UPDATE conversation_summaries SET step_count=3 WHERE conversation_id=@p0", Id);
        var before = File.ReadAllBytes(client.Index);
        Assert.Throws<InvalidDataException>(() => client.Read(Id));
        Assert.Throws<InvalidDataException>(() => Edit(client).Apply(Gravity(2)));
        CollectionAssert.AreEqual(before, File.ReadAllBytes(client.Index));
    }

    [TestMethod]
    public void Antigravity_BrokenWorkspaceDoesNotBlockOtherChats()
    {
        var client = Client(ClientKind.Antigravity);
        Seed(client);
        // 同一索引混有无法解析的工作区时，只跳过这条记录，仍能定位本机已登记的正常项目。
        using (var db = NativeDb.Open(client.Index, true))
            db.Execute("""
                INSERT INTO conversation_summaries(conversation_id,workspace_uris,project_id,app_data_dir)
                    VALUES(@p0,'invalid','unknown','antigravity')
                """, Guid.NewGuid().ToString());
        Assert.IsTrue(Edit(client).Apply(Gravity(1)));
        Assert.AreEqual(Id, Assert.ContainsSingle(client.Sessions()).Id);
        Assert.AreEqual(2, ProjectIndex.Count(client.Kind, client.Root, client.Project.Folder));
    }

    [TestMethod]
    public void Antigravity_SingleProject_RoundTripAndDivergence()
    {
        var client = Client(ClientKind.Antigravity);
        Seed(client);
        var chat = Gravity(1);
        Assert.IsTrue(Edit(client).Apply(chat));
        Assert.IsFalse(Edit(client).Apply(client.Read(Id)));
        Assert.IsTrue(Edit(client).Apply(Gravity(2)));
        Assert.Throws<InvalidDataException>(() => Edit(client).Apply(Gravity(2, "AQ==")));
        Assert.AreEqual(2, client.Read(Id).Gravity!.Tables[1].Length);
    }

    private Conversation Gravity(int count, string payload = "AA==")
    {
        JsonElement[] Cells(params object?[] items) => items.Select(x => JsonSerializer.SerializeToElement(x)).ToArray();
        var steps = Enumerable.Range(0, count).Select(i => Cells(i, 1, 1, 0, null, null, null, null, payload, 0)).ToArray();
        var gravity = new GravityData([[Cells("c142ed39-c13d-45e1-8270-aea8920c74ce", Id, 1, 0)], steps, [], [], []]);
        return new(project, ClientKind.Antigravity, Id, "Example", [], Gravity: gravity);
    }

    [TestMethod]
    [DataRow("../bad")]
    [DataRow("new")]
    [DataRow("x?prompt=send")]
    [DataRow("x#path")]
    public void NativeLinks_RejectNavigationAndCommandInjection(string id)
    {
        foreach (var kind in Enum.GetValues<ClientKind>())
            Assert.Throws<InvalidDataException>(() => Client(kind).OpenTarget(id));
    }

    [TestMethod]
    public void OpenTargets_UseOnlyTheLocalEnvironmentAndOriginalId()
    {
        var t3 = Client(ClientKind.T3);
        Directory.CreateDirectory(Path.GetDirectoryName(t3.Index)!);
        File.WriteAllText(Path.Combine(t3.Root, "userdata", "environment-id"), project.ToString());
        Assert.AreEqual($"t3code://threads/{project}/thread%3Aimport%3Aabc", t3.OpenTarget("thread:import:abc"));
        Assert.AreEqual($"codex://threads/{Id}", Client(ClientKind.Codex).OpenTarget(Id));
        Assert.AreEqual("dsh://open", Client(ClientKind.Dsh).OpenTarget(Id));
        Assert.AreEqual("antigravity://open", Client(ClientKind.Antigravity).OpenTarget(Id));
    }

    private static void Seed(NativeClient client)
    {
        if (client.Kind == ClientKind.Dsh) return;
        Directory.CreateDirectory(Path.GetDirectoryName(client.Index)!);
        using var db = NativeDb.Open(client.Index, true);
        switch (client.Kind)
        {
            case ClientKind.Codex:
                db.Execute("""
                    CREATE TABLE threads(id TEXT PRIMARY KEY,rollout_path TEXT,created_at INTEGER,updated_at INTEGER,
                        source TEXT,model_provider TEXT,cwd TEXT,title TEXT,sandbox_policy TEXT,approval_mode TEXT,
                        has_user_event INTEGER,cli_version TEXT,first_user_message TEXT,created_at_ms INTEGER,updated_at_ms INTEGER,
                        recency_at INTEGER,recency_at_ms INTEGER,preview TEXT,history_mode TEXT,name TEXT,archived INTEGER DEFAULT 0);
                    """);
                break;
            case ClientKind.T3:
                db.Execute("""
                    CREATE TABLE projection_projects(project_id TEXT,workspace_root TEXT,deleted_at TEXT);
                    INSERT INTO projection_projects VALUES('local',@p0,NULL);
                    CREATE TABLE orchestration_v2_projection_metadata(projection_name TEXT,schema_version INTEGER);
                    INSERT INTO orchestration_v2_projection_metadata VALUES('thread-projections',2);
                    CREATE TABLE orchestration_v2_projection_threads(thread_id TEXT PRIMARY KEY,project_id TEXT,title TEXT,
                        default_provider TEXT,runtime_mode TEXT,interaction_mode TEXT,created_at TEXT,updated_at TEXT,payload_json TEXT,
                        provider_instance_id TEXT,fork_run_ids_json TEXT,deleted_at TEXT, archived_at TEXT,active_provider_thread_id TEXT);
                    CREATE TABLE orchestration_v2_projection_messages(message_id TEXT PRIMARY KEY,thread_id TEXT,role TEXT,
                        streaming INTEGER,created_at TEXT,updated_at TEXT,payload_json TEXT,search_text TEXT);
                    CREATE TABLE orchestration_v2_projection_turn_items(turn_item_id TEXT PRIMARY KEY,thread_id TEXT,
                        ordinal INTEGER,type TEXT,status TEXT,updated_at TEXT,payload_json TEXT);
                    CREATE TABLE orchestration_v2_turn_item_positions(thread_id TEXT,turn_item_id TEXT,ordinal INTEGER);
                    CREATE TABLE orchestration_v2_projection_runs(thread_id TEXT,completed_at TEXT);
                    """, client.Project.Folder);
                break;
            case ClientKind.Antigravity:
                // 原生列表也会读取预览、来源和分组字段，缺列时只能列出 ID，标题会丢失。
                db.Execute("""
                    CREATE TABLE conversation_summaries(conversation_id TEXT PRIMARY KEY,title TEXT NOT NULL DEFAULT '',step_count INTEGER,
                        last_modified_time TEXT,workspace_uris TEXT,status TEXT,project_id TEXT,last_user_input_time TEXT,
                        app_data_dir TEXT,raw_summary BLOB,not_fully_idle INTEGER DEFAULT 0,killed INTEGER DEFAULT 0,
                        battle_id TEXT DEFAULT '',parent_conversation_id TEXT DEFAULT '',preview TEXT DEFAULT '',
                        source TEXT DEFAULT '',agent_name TEXT DEFAULT '',nesting_depth INTEGER DEFAULT 0,
                        winning_conversation_id TEXT DEFAULT '',last_user_input_step_index INTEGER DEFAULT -1,group_id TEXT DEFAULT '');
                    INSERT INTO conversation_summaries(conversation_id,workspace_uris,project_id,app_data_dir)
                        VALUES('local',@p0,'project','antigravity');
                    """, JsonSerializer.Serialize(new[] { new Uri(client.Project.Folder).AbsoluteUri }));
                break;
        }
    }

    public void Dispose() => root.Delete(recursive: true);
}
