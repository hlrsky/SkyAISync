using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SkyAISync;

// 反重力使用独立的会话数据库。只传输固定结构的行，绝不执行外部 SQL 或安装远端数据库。
internal sealed record GravityData(JsonElement[][][] Tables)
{
    private sealed record Layout(string Table, string Fields, string Schema);
    private static readonly Layout[] Layouts =
    [
        new("trajectory_meta", "trajectory_id,cascade_id,trajectory_type,source",
            "trajectory_id TEXT PRIMARY KEY,cascade_id TEXT,trajectory_type INTEGER,source INTEGER"),
        new("steps", "idx,step_type,status,has_subtrajectory,metadata,error_details,task_details,render_info,step_payload,step_format",
            "idx INTEGER PRIMARY KEY,step_type INTEGER NOT NULL DEFAULT 0,status INTEGER NOT NULL DEFAULT 0,has_subtrajectory NUMERIC NOT NULL DEFAULT 0,metadata BLOB,error_details BLOB,permissions BLOB,task_details BLOB,render_info BLOB,step_payload BLOB,step_format INTEGER NOT NULL DEFAULT 0"),
        new("gen_metadata", "idx,data,size", "idx INTEGER PRIMARY KEY,data BLOB,size INTEGER NOT NULL DEFAULT 0"),
        new("executor_metadata", "idx,data", "idx INTEGER PRIMARY KEY,data BLOB"),
        new("trajectory_metadata_blob", "id,data", "id TEXT PRIMARY KEY DEFAULT 'main',data BLOB")
    ];

    public void Validate(string id)
    {
        if (Tables is null || Tables.Length != Layouts.Length) throw Conversation.Invalid();
        for (int i = 0; i < Tables.Length; i++)
        {
            int fields = Layouts[i].Fields.Split(',').Length;
            if (Tables[i] is null || Tables[i].Any(row => row is null || row.Length != fields)) throw Conversation.Invalid();
        }
        if (Tables[0].Length != 1 || !Tables[0][0][1].ValueEquals(id) ||
            !Guid.TryParseExact(Tables[0][0][0].GetString(), "D", out _) || Tables[1].Length == 0)
            throw Conversation.Invalid();
        for (int i = 0; i < Tables[1].Length; i++)
        {
            var step = Tables[1][i];
            if (step[0].GetInt32() != i || step[3].GetInt32() != 0 || step[8].ValueKind != JsonValueKind.String)
                throw Conversation.Invalid();
        }
    }

    public int Compare(GravityData local)
    {
        int common = Math.Min(Tables[1].Length, local.Tables[1].Length);
        if (!Tables[0][0][0].ValueEquals(local.Tables[0][0][0].GetString())) throw Conversation.Conflict();
        for (int i = 0; i < common; i++)
        {
            var a = Tables[1][i];
            var b = local.Tables[1][i];
            if (!a.Zip(b).All(pair => JsonElement.DeepEquals(pair.First, pair.Second))) throw Conversation.Conflict();
        }
        return Tables[1].Length <= local.Tables[1].Length ? -1 : common;
    }

    private static string PathFor(NativeClient client, string id) =>
        OfflineImport.SafePath(client.Root, Path.Combine(client.Root, "conversations", id + ".db"));

    public static Conversation Read(NativeClient client, SessionEntry entry)
    {
        using var index = NativeDb.Open(client.Index);
        if (index.Value("""
                SELECT step_count FROM conversation_summaries WHERE conversation_id=@p0 AND not_fully_idle=0
                    AND status='CASCADE_RUN_STATUS_IDLE' AND killed=0 AND battle_id='' AND parent_conversation_id=''
                """, entry.Id) is not long expected) throw new InvalidDataException(UiText.Get("Incomplete"));
        using var db = NativeDb.Open(PathFor(client, entry.Id));
        if (db.Value("SELECT 1 FROM parent_references LIMIT 1") is not null ||
            db.Value("SELECT 1 FROM battle_mode_infos LIMIT 1") is not null) throw Conversation.Invalid();
        var data = Snapshot(db);
        data.Validate(entry.Id);
        // 命令行会话的轨迹元数据包含本机工作区。换机时由目标机重新生成，避免原路径随回复写回索引。
        if (client.IsGravityCli) data.Tables[^1] = [];
        // 原生摘要与步骤分库存放，写入尚未完成时禁止导出截断的轨迹。
        if (data.Tables[1].Length != expected) throw new InvalidDataException(UiText.Get("Incomplete"));
        return new(client.Project.Key, client.Kind, entry.Id, entry.Title, [], Gravity: data,
            Format: client.IsGravityCli ? Conversation.GravityCliFormat : 1);
    }

    private static GravityData Snapshot(SqliteConnection db)
    {
        var tables = new List<JsonElement[][]>();
        foreach (var layout in Layouts)
        {
            using var query = db.Query($"SELECT {layout.Fields} FROM {layout.Table} ORDER BY 1");
            using var reader = query.ExecuteReader();
            var rows = new List<JsonElement[]>();
            while (reader.Read())
            {
                var row = new JsonElement[reader.FieldCount];
                for (int i = 0; i < row.Length; i++)
                    row[i] = JsonSerializer.SerializeToElement(reader.IsDBNull(i) ? null : reader.GetValue(i));
                rows.Add(row);
            }
            tables.Add(rows.ToArray());
        }
        return new(tables.ToArray());
    }

    public static void Write(OfflineImport edit, NativeClient client, Conversation chat, SessionEntry? entry)
    {
        var data = chat.Gravity!;
        // 替换按暂存顺序执行，先落盘轨迹，再让索引指向它。
        string copy = edit.Stage(PathFor(client, chat.Id), entry is not null);
        using var index = NativeDb.Open(edit.Stage(client.Index, true), true);
        var (project, workspace, uri) = LocalWorkspace(index, client);
        using (var db = NativeDb.Open(copy, true))
        {
            // 重建时不接受权限列，续传时保留本机已完成步骤。
            db.Execute("BEGIN IMMEDIATE");
            // 原生客户端按库版本识别轨迹。新库缺少这个标记时能列出标题，却无法按原 ID 续聊。
            if (entry is null) db.Execute("PRAGMA user_version=1");
            else if (db.Value("PRAGMA user_version") is not 1L)
                throw new InvalidDataException(UiText.Get("UnsupportedVersion"));
            db.Execute("CREATE TABLE IF NOT EXISTS parent_references(idx INTEGER PRIMARY KEY,data BLOB)");
            db.Execute("CREATE TABLE IF NOT EXISTS battle_mode_infos(idx INTEGER PRIMARY KEY,data BLOB)");
            for (int i = 0; i < Layouts.Length; i++)
            {
                var layout = Layouts[i];
                db.Execute($"CREATE TABLE IF NOT EXISTS {layout.Table}({layout.Schema})");
                if (client.IsGravityCli && layout.Table == "trajectory_metadata_blob")
                {
                    // 回传时保留本机原有轨迹元数据，首导只生成建立关联所必需的字段。
                    if (entry is null)
                        db.Execute("INSERT INTO trajectory_metadata_blob(id,data) VALUES ('main',@p0)",
                            CliMetadata(chat.Id, uri, project));
                    continue;
                }
                string[] fields = layout.Fields.Split(',');
                string parameters = string.Join(',', fields.Select((_, n) => $"@p{n}"));
                string mode = layout.Table == "steps" ? "IGNORE" : "REPLACE";
                foreach (var row in data.Tables[i])
                {
                    object?[] values = row.Select((cell, n) => Cell(cell, fields[n])).ToArray();
                    db.Execute($"INSERT OR {mode} INTO {layout.Table}({layout.Fields}) VALUES ({parameters})", values);
                }
            }
            db.Execute("COMMIT");
            db.Verify();
            var restored = Snapshot(db);
            if (restored.Tables[1].Length != data.Tables[1].Length || data.Compare(restored) != -1)
                throw Conversation.Invalid();
        }

        string now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.ffffff+00:00");
        int steps = data.Tables[1].Length;
        if (entry is null)
            index.Execute("""
                INSERT INTO conversation_summaries(conversation_id,title,step_count,last_modified_time,workspace_uris,
                    status,project_id,last_user_input_time,app_data_dir)
                VALUES (@p0,@p1,@p2,@p3,@p4,'CASCADE_RUN_STATUS_IDLE',@p5,@p3,@p6)
                """, chat.Id, chat.Title, steps, now, workspace, project, client.GravityApp);
        else
            index.Execute("""
                UPDATE conversation_summaries SET step_count=@p1,last_modified_time=@p2,raw_summary=NULL
                WHERE conversation_id=@p0
                """, chat.Id, steps, now);
        if (index.Value("SELECT step_count FROM conversation_summaries WHERE conversation_id=@p0", chat.Id) is not long n || n != steps)
            throw Conversation.Invalid();
        index.Verify();
    }

    private static (string Project, string Workspace, string Uri) LocalWorkspace(SqliteConnection index, NativeClient client)
    {
        // 只接受本机已经登记的唯一项目，禁止沿用来源电脑的工作区或原始摘要。
        using var query = index.Query("""
            SELECT project_id,workspace_uris,json_extract(workspace_uris,'$[0]') FROM conversation_summaries
            WHERE json_array_length(workspace_uris)=1 AND project_id<>'' AND app_data_dir=@p0
            """, client.GravityApp);
        using var rows = query.ExecuteReader();
        (string Project, string Workspace, string Uri)? target = null;
        while (rows.Read())
        {
            if (!ProjectIndex.Matches(rows.GetString(2), client.Project.Folder)) continue;
            if (target is { } old && old.Project != rows.GetString(0))
                throw new InvalidOperationException(UiText.Get("RegisterProject"));
            target = (rows.GetString(0), rows.GetString(1), rows.GetString(2));
        }
        return target ?? throw new InvalidOperationException(UiText.Get("RegisterProject"));
    }

    private static byte[] CliMetadata(string id, string uri, string project)
    {
        // agy 1.6.4 的 Protobuf 长度前缀字段。BinaryWriter 的字符串使用相同的七位编码字节长度。
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        void Text(int field, string value)
        {
            writer.Write7BitEncodedInt((field << 3) | 2);
            writer.Write(value);
        }

        Text(1, uri);
        Text(3, "");
        byte[] workspace = buffer.ToArray();
        buffer.SetLength(0);
        writer.Write7BitEncodedInt((1 << 3) | 2);
        writer.Write7BitEncodedInt(workspace.Length);
        writer.Write(workspace);
        Text(6, id);
        Text(7, uri);
        Text(18, project);
        return buffer.ToArray();
    }

    private static object? Cell(JsonElement value, string field) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.Number => value.GetInt64(),
        JsonValueKind.String when field is "id" or "trajectory_id" or "cascade_id" => value.GetString(),
        JsonValueKind.String => value.GetBytesFromBase64(),
        _ => throw Conversation.Invalid()
    };
}
