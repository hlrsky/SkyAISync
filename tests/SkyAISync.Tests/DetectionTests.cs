using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace SkyAISync.Tests;

[TestClass]
public sealed class DetectionTests : IDisposable
{
    // 每个用例独占临时目录，避免访问开发机上的真实会话。
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("SkyAISync-");

    [TestMethod]
    public void Scan_MissingStores_DoesNotCreateDirectories()
    {
        foreach (var kind in Enum.GetValues<ClientKind>())
        {
            var row = LocalScan.Inspect(kind, root.FullName, null);
            Assert.IsNull(row.Count);
        }

        Assert.IsEmpty(root.GetFileSystemInfos());
    }

    [TestMethod]
    public void Scan_DifferentLayouts_OnlyCountsRecognizedFiles()
    {
        CreateFile("sessions/2026/01/01/rollout-demo.jsonl");
        CreateFile("sessions/2026/01/01/other.jsonl");
        CreateFile("conversations/first.db");
        CreateFile("conversations/first.db-wal");
        CreateFile("sessions/project/id/session.jsonl.zstd");
        CreateFile("sessions/project/id/session.v4.jsonl.zstd");
        CreateFile("sessions/project/another/session.v4.jsonl.zstd");

        Assert.AreEqual(1, Inspect(ClientKind.Codex).Count);
        Assert.AreEqual(1, Inspect(ClientKind.Antigravity).Count);
        Assert.AreEqual(2, Inspect(ClientKind.Dsh).Count);
    }

    [TestMethod]
    public void Scan_T3_ExcludesRemovedThreadsAndReleasesTheFile()
    {
        var database = CreateFile("userdata/statev2.sqlite");
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE orchestration_v2_projection_threads (deleted_at TEXT);
                INSERT INTO orchestration_v2_projection_threads VALUES (NULL), ('deleted');
                """;
            command.ExecuteNonQuery();
        }

        var before = File.ReadAllBytes(database);
        Assert.AreEqual(1, Inspect(ClientKind.T3).Count);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(database));
        using var exclusive = File.Open(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [TestMethod]
    public void Scan_T3UnknownFormat_ShowsWarningInsteadOfZero()
    {
        File.WriteAllText(CreateFile("userdata/statev2.sqlite"), "invalid");
        var result = Inspect(ClientKind.T3);
        Assert.IsNull(result.Count);
        Assert.Contains("格式", result.Status);
    }

    [TestMethod]
    [DataRow(@"\\?\C:\work\demo", true)]
    [DataRow("file:///C:/work/demo/", true)]
    [DataRow("file:///c%3A/work/demo", true)]
    [DataRow("C:/Work/Demo", true)]
    [DataRow(@"C:\work\demo-other", false)]
    [DataRow(@"C:\work\demo\sub", false)]
    [DataRow(@"D:\work\demo", false)]
    public void Matches_OnlyExactProjectRootMatches(string path, bool expected)
    {
        Assert.AreEqual(expected, ProjectIndex.Matches(path, @"C:\work\demo"));
    }

    [TestMethod]
    public void Scan_Dsh_UsesCompressedHeaderAndIgnoresBody()
    {
        // 两代日志使用同一个 ID。消息体特意不写成 JSON，确保只解析首行。
        byte[] data = """{"type":"session","id":"one","cwd":"C:/Work/Demo"}"""u8.ToArray();
        var log = data.Concat("\ninvalid-body"u8.ToArray()).ToArray();
        File.WriteAllBytes(CreateFile("sessions/project/id/session.jsonl"), log);
        using var compressor = new ZstdSharp.Compressor();
        File.WriteAllBytes(CreateFile("sessions/project/id/session.v4.jsonl.zstd"), compressor.Wrap(log).ToArray());
        Assert.AreEqual(1, ProjectIndex.Count(ClientKind.Dsh, root.FullName, @"C:\work\demo"));
        Assert.AreEqual(0, ProjectIndex.Count(ClientKind.Dsh, root.FullName, @"C:\work\other"));
    }

    [TestMethod]
    public void Scan_SqliteClients_ExcludesUnrelatedAndAmbiguousRecords()
    {
        Seed("userdata/statev2.sqlite", """
            CREATE TABLE projection_projects (project_id TEXT, workspace_root TEXT, deleted_at TEXT);
            CREATE TABLE orchestration_v2_projection_threads (project_id TEXT, deleted_at TEXT);
            INSERT INTO projection_projects VALUES ('1','C:/work/demo',NULL), ('2','D:/other',NULL);
            INSERT INTO orchestration_v2_projection_threads VALUES ('1',NULL), ('1','removed'), ('2',NULL);
            """);
        Seed("state_5.sqlite", """
            CREATE TABLE threads (cwd TEXT, archived INTEGER);
            INSERT INTO threads VALUES ('\\?\C:\work\demo',0), ('C:/work/demo',1), ('C:/work/demo2',0);
            """);
        Seed("conversation_summaries.db", """
            CREATE TABLE conversation_summaries (workspace_uris TEXT);
            INSERT INTO conversation_summaries VALUES ('["file:///c%3A/work/demo"]'),
                ('["file:///C:/work/demo","file:///D:/other"]'), ('[]');
            """);
        foreach (var kind in new[] { ClientKind.T3, ClientKind.Codex, ClientKind.Antigravity })
            Assert.AreEqual(1, ProjectIndex.Count(kind, root.FullName, @"C:\work\demo"), kind.ToString());
    }

    private void Seed(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={CreateFile(path)};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private ClientRow Inspect(ClientKind kind) => LocalScan.Inspect(kind, root.FullName, "1.2.3");

    private string CreateFile(string relativePath)
    {
        string file = Path.Combine(root.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");
        return file;
    }

    public void Dispose() => root.Delete(recursive: true);
}
