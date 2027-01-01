using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SkyAISync.Tests;

[TestClass]
public sealed class AutoSyncTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("SkyAuto-");
    private readonly StorageSettings first = new(StorageKind.Https, "https://sync.example.test");
    private readonly StorageSettings second;
    private readonly NativeClient a;
    private readonly NativeClient b;
    private readonly Relay relay = new();
    private readonly HttpClient transport;
    private readonly Conversation chat;
    private bool busy;
    // 两端共用的虚构密码，首尾空格用于验证连接流程不会静默裁剪。
    private const string Password = "  test-only password  ";

    // 用同项目不同本机目录及旧格式随机密钥模拟两台电脑，常规同步测试无需重复派生密码。
    public AutoSyncTests()
    {
        transport = new HttpClient(relay);
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        first = first with { Pair = SyncPair.Protect(first, secret, Guid.NewGuid(), false, true) };
        second = first with { Pair = SyncPair.Protect(first, secret, Guid.NewGuid(), true, true) };
        CryptographicOperations.ZeroMemory(secret);
        var key = Guid.NewGuid();
        NativeClient Client(string side) => new(ClientKind.Dsh, temp.CreateSubdirectory("data-" + side).FullName,
            new(key, temp.CreateSubdirectory("repo-" + side).FullName, true));
        a = Client("A");
        b = Client("B");
        chat = new(key, a.Kind, Guid.NewGuid().ToString(), "test case",
            [new("user", "private prompt"), new("assistant", "12")], "demo", "model");
    }

    private OfflineImport Edit(NativeClient client) => new(client, Path.Combine(temp.FullName, "backup"),
        () => { if (busy) throw new IOException(); });

    private static Conversation Next(Conversation source, string text) =>
        source with { Lines = [.. source.Lines, new("user", "more"), new("assistant", text)] };

    private Task<SyncReport> Run(NativeClient client, StorageSettings? settings = null)
    {
        settings ??= client == a ? first : second;
        return new AutoSync(new Transfer(settings, transport), Edit).RunAsync(settings,
            [client.Project], [new ClientSource(client.Kind, client.Root)], default);
    }

    // 客户端占用时允许预取密文，实际导入前必须按新目录重新核对范围和包内容。
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AutoSync_PrefetchDoesNotAcknowledgeUntilImported(bool tamper)
    {
        Edit(a).Apply(chat);
        await Run(a);
        await Run(b);
        await Run(a);
        var root = temp.CreateSubdirectory("pending");
        Task<SyncReport> Receive() => new AutoSync(new Transfer(second, transport), Edit,
            new PendingPackets(root.FullName), _ => { if (busy) throw new IOException(UiText.Get("ClientBusy")); })
            .RunAsync(second, [b.Project], [new(b.Kind, b.Root)], default);
        busy = true;
        int writes = relay.Writes;
        var report = await Receive();
        Assert.AreEqual(1, report.Pending);
        Assert.AreEqual(1, report.Cached);
        Assert.AreEqual(0, report.Imported);
        Assert.IsEmpty(b.Sessions());
        Assert.AreEqual(writes, relay.Writes);
        string file = Assert.ContainsSingle(Directory.GetFiles(root.FullName));
        string path = "/skyaisync/v1/" + Path.GetFileName(file);
        CollectionAssert.AreEqual(relay.Objects[path], File.ReadAllBytes(file));
        relay.StaleReads.Add(path);
        Assert.AreEqual(1, (await Receive()).Cached);
        Assert.IsTrue(relay.StaleReads.Contains(path));
        if (tamper)
        {
            var bytes = File.ReadAllBytes(file);
            bytes[^1] ^= 1;
            File.WriteAllBytes(file, bytes);
            relay.StaleReads.Clear();
        }
        busy = false;
        Assert.AreEqual(1, (await Receive()).Imported);
        Assert.IsEmpty(Directory.GetFiles(root.FullName));
        CollectionAssert.AreEqual(chat.Lines, b.Read(chat.Id).Lines);
    }

    // 缓存不能代替当前授权。对端取消勾选后，即使本机空闲也不能导入之前下载的包。
    [TestMethod]
    public async Task AutoSync_RemoteExclusionDiscardsPrefetchWithoutImport()
    {
        Edit(a).Apply(chat);
        await Run(a);
        await Run(b);
        await Run(a);
        var root = temp.CreateSubdirectory("scope");
        var engine = new AutoSync(new Transfer(second, transport), Edit, new PendingPackets(root.FullName),
            _ => { if (busy) throw new IOException(UiText.Get("ClientBusy")); });
        Task<SyncReport> Receive() => engine.RunAsync(second, [b.Project], [new(b.Kind, b.Root)], default);
        busy = true;
        Assert.AreEqual(1, (await Receive()).Cached);
        await Run(a, first with { Excluded = [a.Project.Key] });
        busy = false;
        var result = await Receive();
        Assert.AreEqual(0, result.Imported);
        Assert.AreEqual(0, result.Cached);
        Assert.IsEmpty(Directory.GetFiles(root.FullName));
        Assert.IsEmpty(b.Sessions());
    }

    // 旧配对先由第一台登记，第二台必须看到第一台的加密索引才可双向传输。
    [TestMethod]
    public async Task AutoSync_PairsOnce_ResumesBothWaysAndSkipsDuplicates()
    {
        Edit(a).Apply(chat);
        Assert.IsFalse((await Run(a)).Paired);
        Assert.AreEqual(1, relay.Objects.Count);
        await VerifyRoundTrip(first, second);
    }

    // 对两套本机配置执行相同的离线导入、双向续写和重复同步检查，目录与会话包均不得含明文。
    private async Task VerifyRoundTrip(StorageSettings left, StorageSettings right)
    {
        Assert.AreEqual(1, (await Run(b, right)).Shared);
        Assert.AreEqual(1, (await Run(a, left)).Uploaded);
        busy = true;
        Assert.AreEqual(1, (await Run(b, right)).Pending);
        Assert.IsEmpty(b.Sessions());
        busy = false;
        Assert.AreEqual(1, (await Run(b, right)).Imported);
        var next = Next(chat, "13");
        Edit(b).Apply(next);
        Assert.AreEqual(1, (await Run(b, right)).Uploaded);
        Assert.AreEqual(1, (await Run(a, left)).Imported);
        CollectionAssert.AreEqual(next.Lines, a.Read(chat.Id).Lines);
        var last = Next(next, "14");
        Edit(a).Apply(last);
        Assert.AreEqual(1, (await Run(a, left)).Uploaded);
        Assert.AreEqual(1, (await Run(b, right)).Imported);
        CollectionAssert.AreEqual(last.Lines, b.Read(chat.Id).Lines);
        int writes = relay.Writes;
        await Run(a, left);
        await Run(b, right);
        Assert.AreEqual(writes, relay.Writes);
        Assert.HasCount(1, a.Sessions());
        Assert.HasCount(1, b.Sessions());
        Assert.IsEmpty(Directory.GetFileSystemEntries(a.Project.Folder));
        foreach (var packet in relay.Objects.Values)
        {
            var text = Encoding.UTF8.GetString(packet);
            Assert.DoesNotContain(Password.Trim(), text);
            Assert.DoesNotContain(chat.Id, text);
            Assert.DoesNotContain("private prompt", text);
        }
    }

    // Codex 可能只有同号分页索引，既不能把它当成空会话，也不能清掉已接收的对端包。
    [TestMethod]
    public async Task AutoSync_IndexWithoutRolloutKeepsRemotePacketWithoutAcknowledging()
    {
        var client = b with { Kind = ClientKind.Codex };
        string file = Path.Combine(b.Root, "sessions", $"rollout-test-{chat.Id}.jsonl");
        using (var db = NativeDb.Open(client.Index, true))
        {
            db.Execute("""
                CREATE TABLE threads(id TEXT, name TEXT, title TEXT, cwd TEXT, rollout_path TEXT, archived INTEGER, updated_at INTEGER);
                INSERT INTO threads VALUES(@p0, NULL, 'local', @p1, @p2, 0, 1)
                """, chat.Id, b.Project.Folder, file);
        }
        var packet = Packet.Seal(chat with { Kind = client.Kind });
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(chat.Lines)));
        var item = new SyncItem(new(a.Project.Key, client.Kind, 1, chat.Id), digest, packet.Code, null);
        var key = first.Pair!.CatalogKey(first, false);
        var catalog = new SyncCatalog(first.Pair.Device, [a.Project.Key], [item]);
        var sender = new Transfer(first, transport);
        await sender.PutVerifiedAsync(packet.Code, packet.Bytes, default);
        await sender.PutVerifiedAsync(key, catalog.Encrypt(key), default);
        var cache = new PendingPackets(temp.CreateSubdirectory("partial").FullName);
        var receiver = new Transfer(second, transport);
        var engine = new AutoSync(receiver, Edit, cache);
        var result = await engine.RunAsync(second, [b.Project], [new(client.Kind, b.Root)], default);
        Assert.AreEqual(1, result.Pending);
        Assert.AreEqual(1, result.MissingRollouts);
        Assert.AreEqual(1, result.Cached);
        Assert.AreEqual(0, result.Imported);
        Assert.IsFalse(File.Exists(file));
        CollectionAssert.AreEqual(packet.Bytes, cache.Read(packet.Code));
        var mine = await SyncCatalog.ReadAsync(receiver, second.Pair!.CatalogKey(second, false), default);
        Assert.IsEmpty(mine!.Items);
    }

    // 本机仍持有原生写锁时不能提前确认已导入。释放后应能在下一轮正常接收。
    [TestMethod]
    public async Task AutoSync_BusyClientIsReportedUntilItsWriteLeaseIsReleased()
    {
        Edit(a).Apply(chat);
        await Run(a);
        await Run(b);
        await Run(a);
        await Run(b);
        Edit(a).Apply(Next(chat, "13"));
        await Run(a);
        using (DshLog.Acquire(b.Sessions().Single().File!))
        {
            var blocked = await Run(b);
            Assert.AreEqual(1, blocked.Pending);
            Assert.AreEqual(ClientKind.Dsh, Assert.ContainsSingle(blocked.BusyClients));
            Assert.IsEmpty(blocked.UnsupportedClients);
            Assert.IsEmpty(blocked.MissingClients);
            CollectionAssert.AreEqual(chat.Lines, b.Read(chat.Id).Lines);
        }
        var resumed = await Run(b);
        Assert.AreEqual(1, resumed.Imported);
        Assert.AreEqual(0, resumed.Pending);
        Assert.IsEmpty(resumed.BusyClients);
    }

    // 写入前的二次检查也可能阻止导入，普通磁盘异常不能提示用户退出客户端。
    [TestMethod]
    public async Task AutoSync_SeparatesVersionProjectAndUnrelatedIoErrors()
    {
        Edit(a).Apply(chat);
        await Run(a);
        await Run(b);
        await Run(a);
        Task<SyncReport> Blocked(Exception error) =>
            new AutoSync(new Transfer(second, transport), client =>
                new OfflineImport(client, temp.FullName, () => throw error))
                .RunAsync(second, [b.Project], [new ClientSource(b.Kind, b.Root)], default);

        var version = await Blocked(new InvalidDataException(UiText.Get("UnsupportedVersion")));
        Assert.AreEqual(1, version.Pending);
        Assert.AreEqual(ClientKind.Dsh, Assert.ContainsSingle(version.UnsupportedClients));
        Assert.IsEmpty(version.BusyClients);
        Assert.IsEmpty(version.MissingClients);
        var project = await Blocked(new InvalidOperationException(UiText.Get("RegisterProject")));
        Assert.AreEqual(1, project.Pending);
        Assert.AreEqual(ClientKind.Dsh, Assert.ContainsSingle(project.MissingClients));
        Assert.IsEmpty(project.BusyClients);
        Assert.IsEmpty(project.UnsupportedClients);
        var disk = await Blocked(new IOException());
        Assert.AreEqual(1, disk.Pending);
        Assert.IsEmpty(disk.BusyClients);
        Assert.IsEmpty(disk.UnsupportedClients);
        Assert.IsEmpty(disk.MissingClients);
        Assert.IsEmpty(b.Sessions());
    }

    // 缺少索引时只报告确有待接收会话的客户端，其他未安装的客户端不应触发提示。
    [TestMethod]
    public async Task AutoSync_MissingIndexRequiresAnIncomingSession()
    {
        string key = first.Pair!.CatalogKey(first, false);
        var remote = new SyncItem(new(a.Project.Key, ClientKind.Codex, 1, chat.Id),
            new string('A', 64), Packet.Seal(chat with { Kind = ClientKind.Codex }).Code, null);
        var catalog = new SyncCatalog(first.Pair.Device, [a.Project.Key], [remote]);
        await new Transfer(first, transport).PutVerifiedAsync(key, catalog.Encrypt(key), default);
        var result = await new AutoSync(new Transfer(second, transport), Edit).RunAsync(second, [b.Project],
            [new(ClientKind.Codex, b.Root), new(ClientKind.T3, b.Root)], default);
        Assert.AreEqual(1, result.Pending);
        Assert.AreEqual(b.Project.Name, result.ProblemProject);
        Assert.AreEqual(ClientKind.Codex, Assert.ContainsSingle(result.MissingClients));
        Assert.IsEmpty(result.BusyClients);
        Assert.IsEmpty(result.UnsupportedClients);
    }

    // T3 续写时关联的 Codex 索引仍在使用，应提示关闭真正占用索引的客户端。
    [TestMethod]
    public void AutoSync_IdentifiesLinkedCodexAsBlockedInsteadOfT3()
    {
        var provider = b with { Kind = ClientKind.Codex };
        File.WriteAllBytes(provider.Index + "-wal", []);
        var edit = new OfflineImport(b with { Kind = ClientKind.T3 }, temp.FullName, () => { }, () => provider);
        var error = Assert.Throws<IOException>(() => edit.RequireCodex());
        var report = new SyncReport();
        report.NoteBlock(ClientKind.T3, error);
        Assert.AreEqual(ClientKind.Codex, Assert.ContainsSingle(report.BusyClients));
    }

    // 上传单条会话时若存储授权已失效，不能吞掉错误或把会话标为已上传。
    [TestMethod]
    public async Task AutoSync_LoginFailureDuringUploadStopsTheCycleAndAllowsRetry()
    {
        await Run(a);
        await Run(b);
        Edit(a).Apply(chat);
        relay.UploadError = new InvalidDataException(UiText.Get("CliError"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Run(a));
        Assert.AreSame(relay.UploadError, error);
        relay.UploadError = null;
        Assert.AreEqual(1, (await Run(a)).Uploaded);
    }

    [TestMethod]
    public async Task AutoSync_SelectionAndTimeWindowPreventUnexpectedUploads()
    {
        Edit(a).Apply(chat);
        var file = a.Sessions().Single().File!;
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        await Run(a);
        await Run(b, second with { Excluded = [b.Project.Key] });
        Assert.AreEqual(0, (await Run(a)).Shared);
        await Run(b);
        var recent = first with { Pair = first.Pair! with { Since = DateTimeOffset.UtcNow.AddHours(-1) } };
        Assert.AreEqual(0, (await Run(a, recent)).Uploaded);
        int writes = relay.Writes;
        await Run(a, first with { Pair = first.Pair! with { Enabled = false } });
        Assert.AreEqual(writes, relay.Writes);
        Assert.AreEqual(1, (await Run(a)).Uploaded);
        Assert.AreEqual(0, (await Run(b, second with { Excluded = [b.Project.Key] })).Imported);
        Assert.IsEmpty(b.Sessions());
    }

    [TestMethod]
    public async Task AutoSync_ForkDoesNotOverwriteEitherSide()
    {
        Edit(a).Apply(chat);
        await Run(a);
        await Run(b);
        await Run(a);
        await Run(b);
        Edit(a).Apply(Next(chat, "from A"));
        Edit(b).Apply(Next(chat, "from B"));
        await Run(a);
        Assert.AreEqual(1, (await Run(b)).Conflicts);
        Assert.AreEqual("from A", a.Read(chat.Id).Lines.Last().Text);
        Assert.AreEqual("from B", b.Read(chat.Id).Lines.Last().Text);
    }

    [TestMethod]
    public async Task AutoSync_MissingPermissionOrCorruptIndexNeverPublishesEmptyState()
    {
        await Run(a);
        var data = relay.Objects.Values.Single();
        relay.Forbidden = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Run(a));
        relay.Forbidden = false;
        data[^1] ^= 1;
        await Assert.ThrowsAsync<CryptographicException>(() => Run(a));
        Assert.AreEqual(1, relay.Writes);
    }

    // 在没有本机配对的同一模拟地址，按设备标识和用户选择探测、创建或加入密码同步。
    private Task<SyncPair?> Connect(Guid device, bool create = false, string password = Password)
    {
        var storage = first with { Pair = null };
        return PasswordSync.ConnectAsync(storage, new Transfer(storage, transport), device, password, true, create, default);
    }

    // 首次探测不写入，用户确认后才保留设备位置。双向往返后重连不重置索引，第三台也不能替换现有设备。
    [TestMethod]
    public async Task PasswordSync_ConnectsTwoDevicesAndReconnectsWithoutOverwriting()
    {
        var device = Guid.NewGuid();
        Assert.IsNull(await Connect(device));
        Assert.AreEqual(0, relay.PutAttempts);
        var primary = await Connect(device, create: true);
        Assert.IsNotNull(primary);
        Assert.IsTrue(primary.UsesPassword);
        Assert.IsFalse(primary.Secondary);
        Assert.AreEqual(device, primary.Device);
        Assert.HasCount(2, relay.Objects);
        Assert.AreEqual(2, relay.CreateAttempts);
        var left = first with { Pair = primary };
        Edit(a).Apply(chat);
        Assert.IsFalse((await Run(a, left)).Paired);
        var secondary = await Connect(Guid.NewGuid());
        Assert.IsNotNull(secondary);
        Assert.IsTrue(secondary.UsesPassword);
        Assert.IsTrue(secondary.Secondary);
        Assert.HasCount(3, relay.Objects);
        Assert.AreEqual(3, relay.CreateAttempts);
        var right = second with { Pair = secondary };
        await VerifyRoundTrip(left, right);

        int writes = relay.PutAttempts;
        var reconnect = await Connect(secondary.Device);
        Assert.IsNotNull(reconnect);
        Assert.AreEqual(secondary.CatalogKey(right, false), reconnect.CatalogKey(right, false));
        await Assert.ThrowsAsync<InvalidDataException>(() => Connect(Guid.NewGuid(), create: true));
        Assert.AreEqual(writes, relay.PutAttempts);

        string file = Path.Combine(temp.FullName, "storage.json");
        var store = new SettingsStore(file);
        store.Save(right);
        Assert.DoesNotContain(Password.Trim(), File.ReadAllText(file));
        var saved = store.Load()!.Pair!;
        Assert.IsTrue(saved.UsesPassword);
        Assert.AreEqual(primary.CatalogKey(left, false), saved.CatalogKey(right, true));
    }

    // 允许长度的两端都能创建并加入同一个目录，两台设备使用相同的同步密钥。
    [TestMethod]
    [DataRow(8)]
    [DataRow(128)]
    public async Task PasswordSync_AcceptsBothLengthLimitsForCreationAndJoin(int length)
    {
        var password = new string('8', length);
        var owner = await Connect(Guid.NewGuid(), true, password);
        var peer = await Connect(Guid.NewGuid(), false, password);
        Assert.IsNotNull(owner);
        Assert.IsNotNull(peer);
        Assert.IsFalse(owner.Secondary);
        Assert.IsTrue(peer.Secondary);
        Assert.AreEqual(owner.CatalogKey(first, false), peer.CatalogKey(first, true));
    }

    // 7 位和 129 位均超出范围，校验失败或读取被拒绝时不得发起写入。
    [TestMethod]
    public async Task PasswordSync_InvalidLengthAndForbiddenReadNeverAttemptWrites()
    {
        foreach (int length in new[] { 7, 129 })
            await Assert.ThrowsAsync<ArgumentException>(() => Connect(Guid.NewGuid(), true, new string('x', length)));
        relay.Forbidden = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Connect(Guid.NewGuid(), create: true));
        Assert.AreEqual(0, relay.PutAttempts);
    }

    // 已有同步密码时，错误密码和损坏的元数据都必须阻止创建，不能清空原有的设备目录。
    [TestMethod]
    public async Task PasswordSync_WrongPasswordAndDamagedMetadataNeverReinitialize()
    {
        var pair = await Connect(Guid.NewGuid(), create: true);
        Assert.IsNotNull(pair);
        int writes = relay.PutAttempts;
        string catalog = "/" + Packet.ObjectName(pair.CatalogKey(first, false));
        var metadata = relay.Objects.Single(item => item.Key != catalog).Value;
        await Assert.ThrowsAsync<CryptographicException>(() => Connect(Guid.NewGuid(), true, Password.Trim()));
        metadata[^1] ^= 1;
        await Assert.ThrowsAsync<CryptographicException>(() => Connect(Guid.NewGuid(), create: true));
        metadata[0] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => Connect(Guid.NewGuid(), create: true));
        Assert.AreEqual(writes, relay.PutAttempts);
    }

    // 模拟两端首次登记时都曾读到空目录，另一端抢先完成创建。失败方必须重新认证并占用另一方向。
    [TestMethod]
    public async Task PasswordSync_ConcurrentCreationKeepsTheFirstKeyAndCatalog()
    {
        var owner = await Connect(Guid.NewGuid(), create: true);
        Assert.IsNotNull(owner);
        var initial = relay.Objects.ToDictionary(item => item.Key, item => item.Value.ToArray());
        relay.StaleReads.UnionWith(initial.Keys);
        var peer = await Connect(Guid.NewGuid(), create: true);
        Assert.IsNotNull(peer);
        Assert.IsTrue(peer.Secondary);
        Assert.AreEqual(owner.CatalogKey(first, false), peer.CatalogKey(first, true));
        Assert.AreEqual(3, relay.Writes);
        Assert.AreEqual(5, relay.CreateAttempts);
        foreach (var (name, data) in initial) CollectionAssert.AreEqual(data, relay.Objects[name]);
    }

    // 切换旧配对时使用独立的密码组，旧索引及原有本地密钥仍可读取，取消不改变旧组。
    [TestMethod]
    public async Task PasswordSync_LegacyCatalogRemainsIntactDuringMigration()
    {
        await Run(a);
        var old = relay.Objects.Single();
        var next = await PasswordSync.ConnectAsync(first, new Transfer(first, transport), Guid.NewGuid(),
            Password, false, true, default);
        Assert.IsNotNull(next);
        Assert.AreNotEqual(DateTimeOffset.MinValue, next.Since);
        Assert.AreNotEqual(first.Pair!.CatalogKey(first, false), next.CatalogKey(first, false));
        CollectionAssert.AreEqual(old.Value, relay.Objects[old.Key]);
        Assert.IsTrue((await Run(b)).Paired);
    }

    // 旧版未标记密码的 DPAPI 密钥重启后仍可定位原索引，换存储或冒用第三个设备标识应被拒绝。
    [TestMethod]
    public async Task AutoSync_LegacyPairKeepsDeviceAndStorageProtection()
    {
        await Run(a);
        await Run(b);
        var another = second with { Pair = second.Pair! with { Device = Guid.NewGuid() } };
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(b, another));
        string file = Path.Combine(temp.FullName, "storage.json");
        var legacy = JsonSerializer.SerializeToNode(first)!;
        legacy["Pair"]!.AsObject().Remove("UsesPassword");
        File.WriteAllText(file, legacy.ToJsonString());
        var loaded = new SettingsStore(file).Load()!;
        var pair = loaded.Pair!;
        Assert.IsFalse(pair.UsesPassword);
        Assert.AreEqual(first.Pair!.CatalogKey(first, false), pair.CatalogKey(loaded, false));
        var changed = loaded with { Endpoint = "https://other.example.test" };
        Assert.Throws<CryptographicException>(() => pair.CatalogKey(changed, false));
        Assert.IsTrue((await Run(a, loaded)).Paired);
    }

    [TestMethod]
    public async Task Discovery_UsesGitRootsOnlyAndSkipsAmbiguousOrExcludedMappings()
    {
        // 使用本机 Git 解析配置，模拟 DSH 头与 Codex 索引指向同一项目的两种路径格式。
        var repo = a.Project.Folder;
        void CreateRepo(string folder)
        {
            string git = Directory.CreateDirectory(Path.Combine(folder, ".git")).FullName;
            Directory.CreateDirectory(Path.Combine(git, "objects"));
            Directory.CreateDirectory(Path.Combine(git, "refs"));
            File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
            File.WriteAllText(Path.Combine(git, "config"), "[remote \"origin\"]\n url = git@example.test:team/app.git\n");
        }
        CreateRepo(repo);
        Edit(a).Apply(chat);
        var source = new ClientSource(ClientKind.Codex, b.Root);
        var dsh = new ClientSource(a.Kind, a.Root);
        string index = source.For(b.Project).Index;
        using (var db = NativeDb.Open(index, true))
            db.Execute("CREATE TABLE threads(cwd TEXT, archived INTEGER); INSERT INTO threads VALUES(@p0,0),(@p1,1)",
                @"\\?\" + repo, b.Project.Folder);
        var discovered = await ProjectDiscovery.FindAsync([source, dsh], [], default);
        var result = Assert.ContainsSingle(discovered);
        Assert.AreEqual(ProjectBinding.KeyFromRemote("https://example.test/team/app"), result.Key);
        Assert.AreEqual(repo, result.Folder);
        Assert.IsEmpty(await ProjectDiscovery.FindAsync([source, dsh], [result], default));
        CreateRepo(b.Project.Folder);
        using (var db = NativeDb.Open(index, true)) db.Execute("UPDATE threads SET archived=0");
        Assert.IsEmpty(await ProjectDiscovery.FindAsync([source, dsh], [], default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => ProjectDiscovery.FindAsync([source], [], cancelled.Token));
    }

    private sealed class Relay : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Objects = [];
        public int Writes;
        // 记录请求尝试数，连被模拟服务拒绝的 PUT 也计入，避免误判为未写入。
        public int PutAttempts;
        // 只有带条件的首次写入能阻止并发登记时覆盖他人密钥或设备位置。
        public int CreateAttempts;
        // 指定路径的首次读取模拟登记前的 404，随后条件写入仍检查真实占用情况。
        public readonly HashSet<string> StaleReads = [];
        public bool Forbidden;
        // 单独模拟目录已读成功、后续上传才失败的情况。
        public Exception? UploadError;

        // 按请求路径模拟 HTTPS 对象存储，分别记录尝试和成功写入，用状态码区分未找到与禁止访问。
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put) PutAttempts++;
            if (Forbidden) return new(HttpStatusCode.Forbidden);
            if (request.Method == HttpMethod.Put)
            {
                if (UploadError is not null) throw UploadError;
                if (request.Headers.IfNoneMatch.Any())
                {
                    CreateAttempts++;
                    if (Objects.ContainsKey(path)) return new(HttpStatusCode.PreconditionFailed);
                }
                Objects[path] = await request.Content!.ReadAsByteArrayAsync(token);
                Writes++;
                return new(HttpStatusCode.Created);
            }
            if (StaleReads.Remove(path)) return new(HttpStatusCode.NotFound);
            return Objects.TryGetValue(path, out var body)
                ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) } : new(HttpStatusCode.NotFound);
        }
    }

    public void Dispose()
    {
        transport.Dispose();
        temp.Delete(recursive: true);
    }
}
