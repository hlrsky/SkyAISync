using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SkyAISync;

internal static class CodexLog
{
    internal static string FileFor(NativeClient client, SessionEntry entry)
    {
        string local = ProjectIndex.WindowsPath(entry.File ?? "");
        if (!Path.IsPathFullyQualified(local)) throw Conversation.Invalid();
        string path = OfflineImport.SafePath(Path.Combine(client.Root, "sessions"), local);
        string name = Path.GetFileName(path);
        if (!name.EndsWith($"-{entry.Id}.jsonl", StringComparison.OrdinalIgnoreCase))
        {
            // 部分分页日志使用「会话 ID_日志 ID」。后者只能是完整 GUID，不能替代会话 ID。
            string stem = Path.GetFileNameWithoutExtension(name);
            int separator = stem.LastIndexOf('_');
            if (!name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) || separator < 0 ||
                !stem[..separator].EndsWith($"-{entry.Id}", StringComparison.OrdinalIgnoreCase) ||
                !Conversation.ValidId(ClientKind.Codex, stem[(separator + 1)..])) throw Conversation.Invalid();
        }
        return path;
    }

    public static Conversation Read(NativeClient client, SessionEntry entry) =>
        Parse(client, entry, FileFor(client, entry), out _);

    private static Conversation Parse(NativeClient client, SessionEntry entry, string path, out long? nextOrdinal)
    {
        // 只提取可见问答，忽略系统提示、命令输出、附件和工具调用。
        var lines = new List<ChatLine>();
        var desktop = new List<ChatLine>();
        int start = 0;
        string? provider = null;
        bool pending = false;
        nextOrdinal = null;
        foreach (var row in File.ReadLines(path))
        {
            using var json = JsonDocument.Parse(row);
            var record = json.RootElement;
            string? type = record.GetProperty("type").GetString();
            if (type == "session_meta")
            {
                var meta = record.GetProperty("payload");
                if (meta.GetProperty("id").GetString() != entry.Id ||
                    !ProjectIndex.Matches(meta.GetProperty("cwd").GetString()!, client.Project.Folder)) throw Conversation.Invalid();
                provider = meta.GetProperty("model_provider").GetString();
                if (meta.TryGetProperty("history_mode", out var mode) && mode.ValueEquals("paginated"))
                    nextOrdinal = 0;
            }
            // 分页日志按物理记录编号，工具事件等未同步的行也占用序号。缺号时不能猜测写入位置。
            if (nextOrdinal.HasValue)
            {
                if (!record.TryGetProperty("ordinal", out var ordinal) || ordinal.GetInt64() != nextOrdinal.Value)
                    throw Conversation.Invalid();
                nextOrdinal++;
            }
            if (type != "event_msg") continue;
            var data = record.GetProperty("payload");
            switch (data.GetProperty("type").GetString())
            {
                case "task_started":
                    if (pending) throw Conversation.Invalid();
                    pending = true;
                    start = lines.Count;
                    break;
                case "task_complete":
                    // app-server 的新版事件和 CLI 旧事件可能描述同一轮，只取一份。
                    if (lines.Count == start) lines.AddRange(desktop);
                    desktop.Clear();
                    pending = false;
                    break;
                case "item_completed" when pending:
                    var item = data.GetProperty("item");
                    string? kind = item.GetProperty("type").GetString();
                    if (kind is not ("UserMessage" or "AgentMessage")) break;
                    var text = string.Concat(item.GetProperty("content").EnumerateArray()
                        .Where(c => c.GetProperty("type").GetString() is "text" or "Text")
                        .Select(c => c.GetProperty("text").GetString()));
                    if (text.Length > 0) desktop.Add(new(kind == "UserMessage" ? "user" : "assistant", text));
                    break;
                case "turn_aborted" or "thread_rolled_back": throw Conversation.Invalid();
                case "user_message": lines.Add(new("user", data.GetProperty("message").GetString()!)); break;
                case "agent_message": lines.Add(new("assistant", data.GetProperty("message").GetString()!)); break;
            }
        }
        if (string.IsNullOrEmpty(provider) || pending) throw Conversation.Invalid();
        return new(client.Project.Key, client.Kind, entry.Id, entry.Title, lines.ToArray(), provider);
    }

    public static void Write(OfflineImport edit, NativeClient client, Conversation chat, SessionEntry? entry, int first)
    {
        if (string.IsNullOrWhiteSpace(chat.Provider)) throw Conversation.Invalid();
        // 索引可能尚未重建。两种命名下只要已有同 ID 日志，都不能另建一份。
        if (entry is null && Directory.Exists(Path.Combine(client.Root, "sessions")) &&
            LocalScan.Files(client.Root, "sessions", $"rollout-*-{chat.Id}*.jsonl", 3).Any())
            throw Conversation.Conflict();
        var now = DateTimeOffset.UtcNow;
        string path = entry is null ? Path.Combine(client.Root, "sessions", $"{now:yyyy}", $"{now:MM}", $"{now:dd}",
            $"rollout-{now:yyyy-MM-ddTHH-mm-ss}-{chat.Id}.jsonl") : FileFor(client, entry);
        string copy = edit.Stage(path, entry is not null);
        long? nextOrdinal = null;
        if (entry is not null && Parse(client, entry, copy, out nextOrdinal).Provider != chat.Provider)
            throw Conversation.Conflict();
        Append(client, chat, first, copy, now, nextOrdinal);
        using var db = NativeDb.Open(edit.Stage(client.Index, true), true);
        long ms = now.ToUnixTimeMilliseconds();
        if (entry is null)
        {
            if (db.Value("SELECT 1 FROM threads WHERE id=@p0", chat.Id) is not null) throw Conversation.Conflict();
            db.Execute("""
                INSERT INTO threads(id,rollout_path,created_at,updated_at,source,model_provider,cwd,title,
                    sandbox_policy,approval_mode,has_user_event,cli_version,first_user_message,created_at_ms,
                    updated_at_ms,recency_at,recency_at_ms,preview,history_mode)
                VALUES (@p0,@p1,@p2,@p2,'vscode',@p3,@p4,@p5,'{"type":"read-only"}','on-request',1,
                    '0.180.0',@p6,@p7,@p7,@p2,@p7,@p5,'legacy')
                """, chat.Id, path, ms / 1000, chat.Provider, client.Project.Folder, chat.Title, chat.Lines[0].Text, ms);
        }
        else
            db.Execute("UPDATE threads SET updated_at=@p1,updated_at_ms=@p2,recency_at=@p1,recency_at_ms=@p2 WHERE id=@p0",
                chat.Id, ms / 1000, ms);
        if (db.Value("SELECT rollout_path FROM threads WHERE id=@p0", chat.Id) is not string stored ||
            !string.Equals(Path.GetFullPath(ProjectIndex.WindowsPath(stored)), path, StringComparison.OrdinalIgnoreCase))
            throw Conversation.Invalid();
        db.Verify();
    }

    internal static void ExtendProvider(OfflineImport edit, string id, Conversation chat, int first)
    {
        // 仅跟随本机 T3 索引的强引用。远端既不能指定日志文件，也不能选择另一条提供方会话。
        var provider = edit.RequireCodex();
        var entry = provider.Sessions().SingleOrDefault(s => s.Id == id) ?? throw Conversation.Conflict();
        string copy = edit.Stage(FileFor(provider, entry), true, provider);
        var local = Parse(provider, entry, copy, out var nextOrdinal);
        var lastUser = local.Lines.LastOrDefault(l => l.Role == "user");
        string expected = chat.Lines.Take(first).Last(l => l.Role == "user").Text;
        if (local.Lines.LastOrDefault() != chat.Lines[first - 1] || lastUser is null ||
            !(lastUser.Text == expected || (lastUser.Text.StartsWith("[T3 Code:", StringComparison.Ordinal) &&
                lastUser.Text.EndsWith("\n\n" + expected, StringComparison.Ordinal)))) throw Conversation.Conflict();
        var next = local with { Lines = [.. local.Lines, .. chat.Lines.Skip(first)] };
        Append(provider, next, local.Lines.Length, copy, DateTimeOffset.UtcNow, nextOrdinal);
    }

    private static void Append(NativeClient client, Conversation chat, int first, string copy, DateTimeOffset now, long? nextOrdinal)
    {
        if (chat.Lines[first].Role != "user") throw Conversation.Conflict();
        string stamp = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        using (var writer = new StreamWriter(copy, append: true))
        {
            // 新建的兼容日志仍用旧格式，已有分页日志必须延续本机序号。
            void Emit(string type, object payload) => writer.WriteLine(nextOrdinal.HasValue
                ? JsonSerializer.Serialize(new { timestamp = stamp, ordinal = nextOrdinal++, type, payload })
                : JsonSerializer.Serialize(new { timestamp = stamp, type, payload }));
            if (first == 0)
                Emit("session_meta", new
                {
                    id = chat.Id,
                    timestamp = stamp,
                    cwd = client.Project.Folder,
                    originator = "SkyAISync",
                    cli_version = "0.180.0",
                    source = "vscode",
                    model_provider = chat.Provider
                });

            // 同时写入侧栏事件和模型可见的问答。两者属于同一轮，不触发模型请求。
            string? turn = null;
            foreach (var line in chat.Lines.Skip(first))
            {
                bool user = line.Role == "user";
                if (user)
                {
                    if (turn is not null) Emit("event_msg", new { type = "task_complete", turn_id = turn });
                    turn = Guid.NewGuid().ToString();
                    Emit("event_msg", new { type = "task_started", turn_id = turn });
                }
                // 分页时间线只从完成事件恢复消息。每条消息只写一种界面事件，避免与旧格式重复。
                if (nextOrdinal.HasValue)
                {
                    string id = Guid.NewGuid().ToString();
                    object item = user
                        ? new { type = "UserMessage", id, content = new[] { new { type = "text", text = line.Text, text_elements = Array.Empty<object>() } } }
                        : new { type = "AgentMessage", id, content = new[] { new { type = "Text", text = line.Text } }, phase = "final_answer" };
                    Emit("event_msg", new { type = "item_completed", thread_id = chat.Id, turn_id = turn, item });
                }
                else if (user) Emit("event_msg", new { type = "user_message", message = line.Text, images = Array.Empty<string>() });
                else Emit("event_msg", new { type = "agent_message", message = line.Text });
                Emit("response_item", new
                {
                    type = "message",
                    role = line.Role,
                    content = new[] { new { type = user ? "input_text" : "output_text", text = line.Text } }
                });
            }
            if (turn is not null) Emit("event_msg", new { type = "task_complete", turn_id = turn, last_agent_message = chat.Lines[^1].Text });
        }

        var check = Parse(client, new(chat.Id, chat.Title), copy, out _);
        if (!check.Lines.SequenceEqual(chat.Lines)) throw Conversation.Invalid();
    }
}
