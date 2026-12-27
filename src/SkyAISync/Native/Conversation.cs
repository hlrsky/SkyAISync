using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace SkyAISync;

internal sealed record SessionEntry(string Id, string Title, string? File = null, string? Updated = null)
{
    // 命令行创建的会话可能没有标题，仍可通过完整 ID 定位。
    public string Display => string.IsNullOrWhiteSpace(Title) ? Id : $"{Title}  ·  {Id}";
}

internal sealed record ChatLine(string Role, string Text);

// 传输格式不接收文件名、命令、权限或 SQL。目标路径始终从本机绑定重新计算。
internal sealed record Conversation(
    Guid Project, ClientKind Kind, string Id, string Title, ChatLine[] Lines,
    string Provider = "", string Model = "", GravityData? Gravity = null, int Format = 1)
{
    // 旧版本只有桌面索引。命令行会话使用单独的格式号，让旧版也能明确拒绝误导入。
    internal const int GravityCliFormat = 2;

    public void Validate(Guid project, ClientKind client)
    {
        bool supported = Format == 1 || (Format == GravityCliFormat && Kind == ClientKind.Antigravity);
        if (!supported || Project != project || project == Guid.Empty || client != Kind || !Enum.IsDefined(client))
            throw new InvalidDataException(UiText.Get("WrongTarget"));
        if (!ValidId(Kind, Id) || Title is null || Title.Length > 4096 || Lines is null ||
            Lines.Length > 100_000 || Lines.Any(x => x is null || x.Role is not ("user" or "assistant") || string.IsNullOrEmpty(x.Text)) ||
            Provider is null || Model is null || Provider.Length > 150 || Model.Length > 200 ||
            Provider.Any(char.IsControl) || Model.Any(char.IsControl))
            throw Invalid();
        if (Kind == ClientKind.Antigravity)
        {
            if (Gravity is null || Lines.Length != 0) throw Invalid();
            Gravity.Validate(Id);
        }
        else if (Gravity is not null || Lines.Length < 2 || Lines[0].Role != "user" || Lines[^1].Role != "assistant")
            throw new InvalidDataException(UiText.Get("Incomplete"));
    }

    public static bool ValidId(ClientKind kind, string id) => id is { Length: > 0 and <= 256 } && kind switch
    {
        ClientKind.T3 => Regex.IsMatch(id, @"\A[a-zA-Z0-9][a-zA-Z0-9_:.%-]*\z") && id != "new",
        ClientKind.Dsh => ValidGuid(id.StartsWith("session-", StringComparison.Ordinal) ? id[8..] : id),
        _ => ValidGuid(id)
    };

    private static bool ValidGuid(string id) => id.Length == 36 &&
        Guid.TryParseExact(id, "D", out var guid) && guid != Guid.Empty;

    // 仅从共同前缀继续。旧包和重试不重写文件，真正分歧不自动合并。
    public int MissingFrom(Conversation? local)
    {
        if (local is null) return 0;
        if (local.Project != Project || local.Kind != Kind || local.Id != Id || local.Format != Format) throw Conflict();
        if (Gravity is not null) return Gravity.Compare(local.Gravity!);
        int common = Math.Min(local.Lines.Length, Lines.Length);
        if (!Lines.Take(common).SequenceEqual(local.Lines.Take(common))) throw Conflict();
        return Lines.Length <= local.Lines.Length ? -1 : common;
    }

    public static InvalidDataException Invalid() => new(UiText.Get("InvalidChat"));
    public static InvalidDataException Conflict() => new(UiText.Get("HistoryConflict"));
}

internal static class NativeDb
{
    public static SqliteConnection Open(string path, bool writable = false)
    {
        // 已关闭的 WAL 库只读查询也可能生成共享内存文件，导致误报占用。
        // 有日志时必须通过常规只读连接读取最新提交，写操作只针对独立副本。
        bool offline = !writable && !File.Exists(path + "-wal") &&
            !File.Exists(path + "-shm") && !File.Exists(path + "-journal");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = offline ? new Uri(Path.GetFullPath(path)).AbsoluteUri + "?immutable=1" : path,
            Mode = writable ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // SQL 语句由各适配器固定，来自会话的数据只通过参数传递。
    public static SqliteCommand Query(this SqliteConnection db, string sql, params object?[] values)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"@p{i}", values[i] ?? DBNull.Value);
        return command;
    }

    public static void Execute(this SqliteConnection db, string sql, params object?[] values)
    {
        using var command = db.Query(sql, values);
        command.ExecuteNonQuery();
    }

    public static object? Value(this SqliteConnection db, string sql, params object?[] values)
    {
        using var command = db.Query(sql, values);
        return command.ExecuteScalar();
    }

    public static void Verify(this SqliteConnection db)
    {
        if (db.Value("PRAGMA quick_check") is not "ok") throw Conversation.Invalid();
    }
}

internal sealed record NativeClient(ClientKind Kind, string Root, ProjectBinding Project)
{
    // 同一电脑上的桌面版和 agy 各自维护索引。只在用户明确选择的目录中读写。
    internal bool IsGravityCli => Kind == ClientKind.Antigravity && string.Equals(
        Path.GetFileName(Path.TrimEndingDirectorySeparator(Root)), "antigravity-cli", StringComparison.OrdinalIgnoreCase);
    internal string GravityApp => IsGravityCli ? "antigravity-cli" : "antigravity";
    internal static string AgyPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "agy", "bin", "agy.exe");

    internal void CheckTarget(Conversation chat)
    {
        if (IsGravityCli != (chat.Format == Conversation.GravityCliFormat))
            throw new InvalidDataException(UiText.Get("WrongTarget"));
    }

    public string Index => Path.Combine(Root, Kind switch
    {
        ClientKind.T3 => @"userdata\statev2.sqlite",
        ClientKind.Codex => "state_5.sqlite",
        ClientKind.Antigravity => "conversation_summaries.db",
        _ => "sessions"
    });

    public List<SessionEntry> Sessions()
    {
        if (Kind == ClientKind.Dsh) return DshLog.List(this);
        string sql = Kind switch
        {
            ClientKind.T3 => """
                SELECT t.thread_id,t.title,p.workspace_root,NULL,t.updated_at FROM orchestration_v2_projection_threads t
                JOIN projection_projects p ON p.project_id=t.project_id
                WHERE t.deleted_at IS NULL AND p.deleted_at IS NULL AND t.archived_at IS NULL
                  AND json_extract(t.payload_json,'$.worktreePath') IS NULL ORDER BY t.updated_at DESC
                """,
            ClientKind.Codex => "SELECT id,coalesce(nullif(name,''),title),cwd,rollout_path FROM threads WHERE archived=0 ORDER BY updated_at DESC",
            ClientKind.Antigravity => $"""
                SELECT conversation_id,title,json_extract(workspace_uris,'$[0]'),NULL,last_modified_time FROM conversation_summaries
                WHERE {ProjectIndex.OneWorkspace} AND app_data_dir=@p0 AND parent_conversation_id=''
                ORDER BY last_modified_time DESC
                """,
            _ => throw Conversation.Invalid()
        };
        var entries = new List<SessionEntry>();
        using var db = NativeDb.Open(Index);
        using var command = Kind == ClientKind.Antigravity ? db.Query(sql, GravityApp) : db.Query(sql);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (rows.IsDBNull(2) || !ProjectIndex.Matches(rows.GetString(2), Project.Folder)) continue;
            string id = rows.GetString(0);
            if (!Conversation.ValidId(Kind, id)) continue;
            string title = rows.GetString(1).ReplaceLineEndings(" ").Trim();
            entries.Add(new(id, title[..Math.Min(title.Length, 240)], rows.IsDBNull(3) ? null : rows.GetString(3),
                rows.FieldCount > 4 && !rows.IsDBNull(4) ? rows.GetString(4) : null));
        }
        return entries;
    }

    public Conversation Read(string id)
    {
        // 点击时重新按项目核对，避免列表刷新前会话已移动或被删除。
        var entry = Sessions().SingleOrDefault(x => x.Id == id) ?? throw Conversation.Invalid();
        return ReadEntry(entry);
    }

    // 同一轮扫描复用已经按项目过滤的索引行。真正导入时仍会重新核对。
    internal Conversation ReadEntry(SessionEntry entry)
    {
        var chat = Kind switch
        {
            ClientKind.Codex => CodexLog.Read(this, entry),
            ClientKind.Dsh => DshLog.Read(this, entry),
            ClientKind.T3 => T3History.Read(this, entry),
            ClientKind.Antigravity => GravityData.Read(this, entry),
            _ => throw Conversation.Invalid()
        };
        chat.Validate(Project.Key, Kind);
        return chat;
    }

    public string OpenTarget(string id)
    {
        if (!Conversation.ValidId(Kind, id)) throw Conversation.Invalid();
        if (Kind == ClientKind.T3)
        {
            string environment = File.ReadAllText(Path.Combine(Root, "userdata", "environment-id")).Trim();
            if (!Guid.TryParseExact(environment, "D", out _)) throw Conversation.Invalid();
            return $"t3code://threads/{environment}/{Uri.EscapeDataString(id)}";
        }
        return Kind switch
        {
            ClientKind.Codex => $"codex://threads/{id}",
            ClientKind.Dsh => "dsh://open",
            ClientKind.Antigravity => "antigravity://open",
            _ => throw Conversation.Invalid()
        };
    }

    public void Open(string id)
    {
        if (!Sessions().Any(s => s.Id == id)) throw Conversation.Invalid();
        if (IsGravityCli)
        {
            // 固定使用本机安装路径和已校验的会话 ID，不经过命令解释器或附带消息。
            Process.Start(new ProcessStartInfo(AgyPath)
            {
                UseShellExecute = true,
                WorkingDirectory = Project.Folder,
                ArgumentList = { "--conversation", id }
            });
            return;
        }
        // 只唤起原客户端，不带提示词，未提供线程链接的版本由用户在侧栏选择。
        Process.Start(new ProcessStartInfo(OpenTarget(id)) { UseShellExecute = true });
    }
}
