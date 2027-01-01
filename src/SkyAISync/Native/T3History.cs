using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SkyAISync;

internal static class T3History
{
    public static Conversation Read(NativeClient client, SessionEntry entry)
    {
        using var db = NativeDb.Open(client.Index);
        return Read(db, client, entry);
    }

    private static Conversation Read(SqliteConnection db, NativeClient client, SessionEntry entry)
    {
        // 一轮中的进度消息可以早于最终答复完成。用同一查询快照排除仍在运行的线程，
        // 不能把临时进度当成完整问答上传，也不能把旧的未完成正文拼进后续会话。
        using var query = db.Query("""
            SELECT type, json_extract(payload_json,'$.text'), status, json_extract(payload_json,'$.phase')
            FROM orchestration_v2_projection_turn_items
            WHERE thread_id=@p0 AND type IN ('user_message','assistant_message')
              AND NOT EXISTS (SELECT 1 FROM orchestration_v2_projection_runs WHERE thread_id=@p0 AND completed_at IS NULL)
            ORDER BY ordinal
            """, entry.Id);
        var lines = new List<ChatLine>();
        bool waitingForReply = false;
        using (var rows = query.ExecuteReader())
        {
            while (rows.Read())
            {
                // 仅忽略已中断的过程提示，并要求后面确有一条已完成的答复。
                if (rows.GetString(2) == "interrupted" && rows.GetString(0) == "assistant_message" &&
                    rows[3] is "commentary")
                {
                    waitingForReply = true;
                    continue;
                }
                if (rows.GetString(2) != "completed") throw Conversation.Invalid();
                if (!rows.IsDBNull(1) && rows.GetString(1).Length > 0)
                {
                    if (rows.GetString(0) == "assistant_message" && rows[3] is not "commentary") waitingForReply = false;
                    lines.Add(new(rows.GetString(0) == "user_message" ? "user" : "assistant", rows.GetString(1)));
                }
            }
        }
        if (waitingForReply) throw Conversation.Invalid();
        var provider = db.Value("SELECT provider_instance_id FROM orchestration_v2_projection_threads WHERE thread_id=@p0", entry.Id);
        var model = db.Value("SELECT json_extract(payload_json,'$.modelSelection.model') FROM orchestration_v2_projection_threads WHERE thread_id=@p0", entry.Id);
        return new(client.Project.Key, client.Kind, entry.Id, entry.Title, lines.ToArray(), (string)provider!, (string)model!);
    }

    public static void Write(OfflineImport edit, NativeClient client, Conversation chat, int first)
    {
        using var db = NativeDb.Open(edit.Stage(client.Index, true), true);
        if (db.Value("SELECT schema_version FROM orchestration_v2_projection_metadata WHERE projection_name='thread-projections'") is not 2L)
            throw Conversation.Invalid();
        string? project = null;
        using (var query = db.Query("SELECT project_id,workspace_root FROM projection_projects WHERE deleted_at IS NULL"))
        using (var rows = query.ExecuteReader())
        {
            while (rows.Read())
            {
                if (!ProjectIndex.Matches(rows.GetString(1), client.Project.Folder)) continue;
                if (project is not null) throw Conversation.Conflict();
                project = rows.GetString(0);
            }
        }
        if (project is null) throw new InvalidOperationException(UiText.Get("RegisterProject"));
        if (string.IsNullOrWhiteSpace(chat.Provider) || string.IsNullOrWhiteSpace(chat.Model)) throw Conversation.Invalid();

        db.Execute("BEGIN IMMEDIATE");
        // 仅写离线临时副本，不在真实库执行命令。新记录沿用导入历史结构，默认要求确认执行。
        string stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        string id = chat.Id;
        if (first == 0)
        {
            if (db.Value("SELECT 1 FROM orchestration_v2_projection_threads WHERE thread_id=@p0", id) is not null)
                throw Conversation.Conflict();
            var thread = new
            {
                createdBy = "agent",
                creationSource = "mcp",
                id,
                projectId = project,
                title = chat.Title,
                providerInstanceId = chat.Provider,
                modelSelection = new { instanceId = chat.Provider, model = chat.Model },
                runtimeMode = "approval-required",
                interactionMode = "default",
                branch = (string?)null,
                worktreePath = (string?)null,
                linkedPullRequest = (string?)null,
                branchPullRequest = (string?)null,
                activeProviderThreadId = (string?)null,
                historyOrigin = "v1_import",
                lineage = new { parentThreadId = (string?)null, relationshipToParent = (string?)null, rootThreadId = id },
                forkedFrom = (string?)null,
                createdAt = stamp,
                updatedAt = stamp,
                archivedAt = (string?)null,
                settledOverride = (string?)null,
                settledAt = (string?)null,
                unsettledAt = (string?)null,
                snoozedUntil = (string?)null,
                snoozedAt = (string?)null,
                pinnedAt = (string?)null,
                pinOrderKey = (string?)null,
                activeOrderKey = (string?)null,
                lastVisitedAt = (string?)null,
                deletedAt = (string?)null
            };
            db.Execute("""
                INSERT INTO orchestration_v2_projection_threads(thread_id,project_id,title,default_provider,runtime_mode,
                    interaction_mode,created_at,updated_at,payload_json,provider_instance_id,fork_run_ids_json)
                VALUES (@p0,@p1,@p2,@p3,'approval-required','default',@p4,@p4,@p5,@p3,'[]')
                """, id, project, chat.Title, chat.Provider, stamp, JsonSerializer.Serialize(thread));
        }
        else
        {
            // T3 仅在首次执行时会自动从导入历史建立上下文。已有运行记录时保留本机绑定。
            if (db.Value("SELECT 1 FROM orchestration_v2_projection_runs WHERE thread_id=@p0 AND completed_at IS NULL", id) is not null)
                throw Conversation.Conflict();
            if (db.Value("SELECT 1 FROM orchestration_v2_projection_runs WHERE thread_id=@p0", id) is not null)
            {
                var nativeId = db.Value("""
                    SELECT json_extract(p.payload_json,'$.nativeThreadRef.nativeId')
                    FROM orchestration_v2_projection_threads t JOIN orchestration_v2_projection_provider_threads p
                      ON t.active_provider_thread_id=p.provider_thread_id AND t.thread_id=p.thread_id
                    WHERE t.thread_id=@p0 AND t.project_id=@p1 AND p.owner_node_id IS NULL AND p.status='idle'
                      AND p.driver='codex' AND json_extract(p.payload_json,'$.nativeThreadRef.driver')='codex'
                      AND json_extract(p.payload_json,'$.nativeThreadRef.strength')='strong'
                    """, id, project);
                if (nativeId is not string native || !Conversation.ValidId(ClientKind.Codex, native))
                    throw new System.IO.InvalidDataException(UiText.Get("ProviderUnavailable"));
                CodexLog.ExtendProvider(edit, native, chat, first);
            }
            db.Execute("""
                UPDATE orchestration_v2_projection_threads SET updated_at=@p1,
                    payload_json=json_set(payload_json,'$.historyOrigin','v1_import','$.updatedAt',@p1)
                WHERE thread_id=@p0 AND project_id=@p2
                """, id, stamp, project);
        }

        long ordinal = (long)db.Value("SELECT coalesce(max(ordinal),0) FROM orchestration_v2_projection_turn_items WHERE thread_id=@p0", id)!;
        foreach (var line in chat.Lines.Skip(first)) Append(db, id, line, ++ordinal, stamp);
        var check = Read(db, client, new(id, chat.Title));
        if (!check.Lines.SequenceEqual(chat.Lines)) throw Conversation.Invalid();
        db.Execute("COMMIT");
        db.Verify();
    }

    private static void Append(SqliteConnection db, string thread, ChatLine line, long ordinal, string stamp)
    {
        string message = $"sky:{Guid.NewGuid():N}";
        string item = $"sky:item:{message}";
        bool user = line.Role == "user";
        string type = user ? "user_message" : "assistant_message";
        var fields = new Dictionary<string, object?>
        {
            ["id"] = message,
            ["threadId"] = thread,
            ["runId"] = null,
            ["nodeId"] = null,
            ["role"] = line.Role,
            ["createdBy"] = user ? "user" : "agent",
            ["creationSource"] = "server",
            ["text"] = line.Text,
            ["attachments"] = Array.Empty<object>(),
            ["streaming"] = false,
            ["createdAt"] = stamp,
            ["updatedAt"] = stamp
        };
        db.Execute("""
            INSERT INTO orchestration_v2_projection_messages(message_id,thread_id,role,streaming,created_at,updated_at,payload_json,search_text)
            VALUES (@p0,@p1,@p2,0,@p3,@p3,@p4,@p5)
            """, message, thread, line.Role, stamp, JsonSerializer.Serialize(fields), line.Text);
        var timeline = new Dictionary<string, object?>
        {
            ["id"] = item,
            ["threadId"] = thread,
            ["runId"] = null,
            ["nodeId"] = null,
            ["providerThreadId"] = null,
            ["providerTurnId"] = null,
            ["nativeItemRef"] = null,
            ["parentItemId"] = null,
            ["ordinal"] = ordinal,
            ["status"] = "completed",
            ["title"] = null,
            ["startedAt"] = stamp,
            ["completedAt"] = stamp,
            ["updatedAt"] = stamp,
            ["type"] = type,
            ["messageId"] = message,
            ["text"] = line.Text
        };
        if (user)
        {
            timeline["createdBy"] = "user";
            timeline["creationSource"] = "server";
            timeline["inputIntent"] = "turn_start";
            timeline["attachments"] = Array.Empty<object>();
        }
        else timeline["streaming"] = false;
        db.Execute("INSERT INTO orchestration_v2_turn_item_positions(thread_id,turn_item_id,ordinal) VALUES (@p0,@p1,@p2)", thread, item, ordinal);
        db.Execute("""
            INSERT INTO orchestration_v2_projection_turn_items(turn_item_id,thread_id,ordinal,type,status,updated_at,payload_json)
            VALUES (@p0,@p1,@p2,@p3,'completed',@p4,@p5)
            """, item, thread, ordinal, type, stamp, JsonSerializer.Serialize(timeline));
    }
}
