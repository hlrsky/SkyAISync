using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using ZstdSharp;

namespace SkyAISync;

internal static class DshLog
{
    // 与 DSH 的 Windows 持久化模块共用会话写锁，覆盖由其他宿主启动的后台服务。
    private sealed class Lease(Semaphore gate) : IDisposable
    {
        public void Dispose()
        {
            gate.Release();
            gate.Dispose();
        }
    }

    internal static IDisposable Acquire(string log)
    {
        string path = Path.Combine(Path.GetDirectoryName(log)!, "session.lock").ToLowerInvariant();
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        var gate = new Semaphore(1, 1, @"Local\dsh-session-lock-" + hash);
        if (gate.WaitOne(0)) return new Lease(gate);
        gate.Dispose();
        throw new IOException(UiText.Get("ClientBusy"));
    }

    private static Stream Open(string file)
    {
        var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return file.EndsWith(".zstd", StringComparison.Ordinal) ? new DecompressionStream(input, leaveOpen: false) : input;
    }

    // 列表阶段仅解析文件头。同一 ID 的历史版本优先选当前客户端使用的 v4。
    internal static IEnumerable<SessionEntry> Headers(string root, string? project, Action<string>? visitFolder = null)
    {
        var buffer = new byte[16 * 1024];
        if (!Directory.Exists(Path.Combine(root, "sessions"))) yield break;
        foreach (string file in LocalScan.DshLogs(root))
        {
            using var input = Open(file);
            int length = 0, value;
            while ((value = input.ReadByte()) >= 0 && value != '\n')
            {
                if (length == buffer.Length) throw Conversation.Invalid();
                buffer[length++] = (byte)value;
            }
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, length));
            var header = doc.RootElement;
            if (!header.TryGetProperty("type", out var type) || !type.ValueEquals("session") ||
                !header.TryGetProperty("id", out var valueId) || valueId.GetString() is not { Length: > 0 } id)
                throw Conversation.Invalid();
            // 发现项目只需读取会话头，目录名本身可能已经过截断或转义。
            var folder = header.TryGetProperty("cwd", out var cwd) && cwd.ValueKind == JsonValueKind.String
                ? cwd.GetString() : null;
            if (folder is not null) visitFolder?.Invoke(folder);
            if (project is not null && (folder is null || !ProjectIndex.Matches(folder, project))) continue;
            yield return new(id, File.GetLastWriteTime(file).ToString("yyyy-MM-dd HH:mm"), file);
        }
    }

    public static List<SessionEntry> List(NativeClient client) =>
        Headers(client.Root, client.Project.Folder).Where(x => Conversation.ValidId(ClientKind.Dsh, x.Id))
            .OrderByDescending(x => Path.GetFileName(x.File) == "session.v4.jsonl.zstd")
            .DistinctBy(x => x.Id).OrderByDescending(x => x.Title).ToList();

    public static Conversation Read(NativeClient client, SessionEntry entry) =>
        Parse(client, entry, out _, out _);

    private static Conversation Parse(NativeClient client, SessionEntry entry, out int seq, out int turn)
    {
        var lines = new List<ChatLine>();
        using var stream = Open(entry.File!);
        using var reader = new StreamReader(stream);
        using var header = JsonDocument.Parse(reader.ReadLine() ?? throw Conversation.Invalid());
        var meta = header.RootElement;
        if (meta.GetProperty("version").GetInt32() != 4 || meta.GetProperty("id").GetString() != entry.Id ||
            !ProjectIndex.Matches(meta.GetProperty("cwd").GetString()!, client.Project.Folder)) throw Conversation.Invalid();
        seq = turn = 0;
        bool running = false;
        string provider = "deepseek", model = "deepseek-chat";
        while (reader.ReadLine() is { } row)
        {
            using var doc = JsonDocument.Parse(row);
            var evt = doc.RootElement;
            if (evt.GetProperty("seq").GetInt32() != seq++) throw Conversation.Invalid();
            string? type = evt.GetProperty("type").GetString();
            var data = evt.GetProperty("data");
            if (type == "turn/start") running = true;
            if (type == "turn/end") { running = false; turn = data.GetProperty("turn").GetInt32(); }
            if (type is not ("user/message" or "assistant/message")) continue;
            bool user = type == "user/message";
            var message = user ? data : data.GetProperty("message");
            var source = message.GetProperty("source");
            if (user && !source.GetProperty("kind").ValueEquals("user")) continue;
            if (!user)
            {
                // 与客户端冷启动校验保持一致，缺少结算记录的历史无法安全续答。
                if (data.GetProperty("stream").ValueKind != JsonValueKind.Array) throw Conversation.Invalid();
                provider = source.GetProperty("provider").GetString()!;
                model = source.GetProperty("model").GetString()!;
            }
            string text = string.Concat(message.GetProperty("content").EnumerateArray()
                .Where(b => b.GetProperty("type").ValueEquals("text")).Select(b => b.GetProperty("text").GetString()));
            if (text.Length > 0) lines.Add(new(user ? "user" : "assistant", text));
        }
        if (running) throw new InvalidDataException(UiText.Get("Incomplete"));
        return new(client.Project.Key, client.Kind, entry.Id, entry.Title, lines.ToArray(), provider, model);
    }

    public static void Write(OfflineImport edit, NativeClient client, Conversation chat, SessionEntry? entry, int first)
    {
        if (Headers(client.Root, null).Any(e => e.Id == chat.Id && Path.GetDirectoryName(e.File) != Path.GetDirectoryName(entry?.File)))
            throw Conversation.Conflict();

        string path = entry?.File ?? Path.Combine(client.Index, ProjectName(client.Project.Folder), chat.Id, "session.v4.jsonl.zstd");
        if (Path.GetFileName(path) != "session.v4.jsonl.zstd") throw Conversation.Invalid();
        string copy = edit.Stage(path, entry is not null);
        var check = new SessionEntry(chat.Id, chat.Title, copy);
        int seq = 0, turn = 0;
        if (entry is not null) Parse(client, check, out seq, out turn);
        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var output = File.Open(copy, FileMode.Append, FileAccess.Write))
        using (var compressor = new Compressor())
        {
            void Frame(string text) => output.Write(compressor.Wrap(Encoding.UTF8.GetBytes(text)));
            if (entry is null)
                Frame(JsonSerializer.Serialize(new
                {
                    type = "session",
                    version = 4,
                    id = chat.Id,
                    createdAt = time,
                    cwd = client.Project.Folder,
                    isSeeded = false,
                    delegationDepth = 0
                }) + "\n");

            // 只追加闭合的对话事件，使用本地序号，绝不重放工具执行或权限事件。
            var batch = new StringBuilder();
            void Emit(string type, object data, bool visible = false)
            {
                object row = visible ? new { seq, time, type, surfaceOp = "append", data } : new { seq, time, type, data };
                batch.Append(JsonSerializer.Serialize(row)).Append('\n');
                seq++;
            }
            foreach (var line in chat.Lines.Skip(first))
            {
                string id = Guid.NewGuid().ToString();
                var content = new[] { new { type = "text", text = line.Text } };
                if (line.Role == "user")
                    Emit("user/message", new { id, role = "user", source = new { kind = "user" }, content }, true);
                else
                {
                    turn++;
                    const int step = 1;
                    Emit("turn/start", new { turn });
                    Emit("step/start", new { turn, step });
                    var source = new { kind = "model", provider = chat.Provider, model = chat.Model };
                    // 原生恢复校验要求该数组存在。只保留最终文本，不重放流式事件。
                    Emit("assistant/message", new
                    {
                        turn,
                        step,
                        stream = Array.Empty<object>(),
                        message = new { id, role = "assistant", source, content }
                    }, true);
                    Emit("step/end", new { turn, step });
                    Emit("turn/end", new { turn });
                }
            }
            Frame(batch.ToString());
        }
        if (!Read(client, check).Lines.SequenceEqual(chat.Lines)) throw Conversation.Invalid();
    }

    private static string ProjectName(string folder)
    {
        // 与 DSH 的目录编码保持一致，包括按 UTF-16 单元转义中文路径。
        var result = new StringBuilder();
        bool separator = false;
        foreach (char ch in folder)
        {
            if (ch is '/' or '\\' or ':')
            {
                if (!separator) result.Append('-');
                separator = true;
                continue;
            }
            separator = false;
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_') result.Append(ch);
            else result.Append($"~{(int)ch:X4}");
        }
        string key = result.ToString().TrimStart('-');
        return $"--{key[..Math.Min(251, key.Length)]}--";
    }
}
