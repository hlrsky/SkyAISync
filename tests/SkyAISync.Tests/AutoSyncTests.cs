using System.Net;
using System.Security.Cryptography;
using System.Text;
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

    public AutoSyncTests()
    {
        // 用同一个项目码和不同本机目录模拟双机，测试不接触真实客户端和存储。
        transport = new HttpClient(relay);
        first = first with { Pair = SyncPair.Create(first, null, true) };
        second = first with { Pair = SyncPair.Create(first, first.Pair!.Invitation(first), true) };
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

    [TestMethod]
    public async Task AutoSync_PairsOnce_ResumesBothWaysAndSkipsDuplicates()
    {
        Edit(a).Apply(chat);
        Assert.IsFalse((await Run(a)).Paired);
        Assert.AreEqual(1, relay.Objects.Count);
        Assert.AreEqual(1, (await Run(b)).Shared);
        Assert.AreEqual(1, (await Run(a)).Uploaded);
        busy = true;
        Assert.AreEqual(1, (await Run(b)).Pending);
        Assert.IsEmpty(b.Sessions());
        busy = false;
        Assert.AreEqual(1, (await Run(b)).Imported);
        var next = Next(chat, "13");
        Edit(b).Apply(next);
        Assert.AreEqual(1, (await Run(b)).Uploaded);
        Assert.AreEqual(1, (await Run(a)).Imported);
        CollectionAssert.AreEqual(next.Lines, a.Read(chat.Id).Lines);
        var last = Next(next, "14");
        Edit(a).Apply(last);
        Assert.AreEqual(1, (await Run(a)).Uploaded);
        Assert.AreEqual(1, (await Run(b)).Imported);
        CollectionAssert.AreEqual(last.Lines, b.Read(chat.Id).Lines);
        int writes = relay.Writes;
        await Run(a);
        await Run(b);
        Assert.AreEqual(writes, relay.Writes);
        Assert.HasCount(1, a.Sessions());
        Assert.HasCount(1, b.Sessions());
        Assert.IsEmpty(Directory.GetFileSystemEntries(a.Project.Folder));
        foreach (var packet in relay.Objects.Values)
        {
            var text = Encoding.UTF8.GetString(packet);
            Assert.DoesNotContain(chat.Id, text);
            Assert.DoesNotContain("private prompt", text);
        }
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

    [TestMethod]
    public async Task AutoSync_ThirdWriterAndInvalidCodesAreRejected()
    {
        await Run(a);
        await Run(b);
        var invitation = first.Pair!.Invitation(first);
        var another = second with { Pair = SyncPair.Create(first, invitation, true) };
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(b, another));
        Assert.Throws<FormatException>(() => SyncPair.Create(first, invitation[..^1], true));
        Assert.Throws<CryptographicException>(() => first.Pair.Invitation(first with { Endpoint = "https://other.example.test" }));
        var store = new SettingsStore(Path.Combine(temp.FullName, "storage.json"));
        store.Save(first);
        Assert.AreEqual(invitation, store.Load()!.Pair!.Invitation(first));
        Assert.DoesNotContain(invitation[5..69], File.ReadAllText(Path.Combine(temp.FullName, "storage.json")));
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
        public bool Forbidden;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (Forbidden) return new(HttpStatusCode.Forbidden);
            if (request.Method == HttpMethod.Put)
            {
                if (request.Headers.IfNoneMatch.Any() && Objects.ContainsKey(path)) return new(HttpStatusCode.PreconditionFailed);
                Objects[path] = await request.Content!.ReadAsByteArrayAsync(token);
                Writes++;
                return new(HttpStatusCode.Created);
            }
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
