using System;
using System.Linq;
using System.IO;

namespace SkyAISync;

internal static class ProjectIndex
{
    // 部分旧记录的工作区字段为空或损坏。CASE 先验格式，避免单行错误中止整份索引。
    internal const string OneWorkspace = """
        CASE WHEN json_valid(workspace_uris) THEN
            json_array_length(workspace_uris)=1 AND json_type(workspace_uris,'$[0]')='text'
        ELSE 0 END
        """;

    // 只投影路径字段。多工作区对话不自动归入任何一个项目，避免跨项目混入记录。
    public static int Count(ClientKind kind, string root, string? project)
    {
        if (kind == ClientKind.Dsh && project is not null) return CountDsh(root, project);
        var (database, sql) = kind switch
        {
            ClientKind.T3 when project is null => (@"userdata\statev2.sqlite",
                "SELECT count(*) FROM orchestration_v2_projection_threads WHERE deleted_at IS NULL"),
            ClientKind.T3 => (@"userdata\statev2.sqlite", """
                SELECT p.workspace_root FROM orchestration_v2_projection_threads t
                JOIN projection_projects p ON p.project_id = t.project_id
                WHERE t.deleted_at IS NULL AND p.deleted_at IS NULL
                """),
            ClientKind.Codex => ("state_5.sqlite", "SELECT cwd FROM threads WHERE archived = 0"),
            ClientKind.Antigravity => ("conversation_summaries.db", $"""
                SELECT json_extract(workspace_uris, '$[0]') FROM conversation_summaries
                WHERE {OneWorkspace}
                """),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        // 只读短连接，忙时尽快退出，检查后不保留占用数据库的连接池。
        string path = Path.Combine(root, database);
        if (!File.Exists(path)) throw new FileNotFoundException();
        using var connection = NativeDb.Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (project is null) return Convert.ToInt32(command.ExecuteScalar());

        int count = 0;
        using var rows = command.ExecuteReader();
        while (rows.Read())
            if (!rows.IsDBNull(0) && Matches(rows.GetString(0), project)) count++;
        return count;
    }

    internal static string? Folder(string cwd)
    {
        // Antigravity 使用文件 URI，Codex 在 Windows 上可能带扩展路径前缀。
        if (cwd.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(cwd, UriKind.Absolute, out var uri) || !uri.IsFile) return null;
            cwd = uri.LocalPath;
            if (cwd.Length > 3 && cwd[0] is '/' or '\\' && cwd[2] == ':') cwd = cwd[1..];
        }
        return Path.TrimEndingDirectorySeparator(WindowsPath(cwd).Replace('/', '\\'));
    }

    internal static bool Matches(string cwd, string project) => string.Equals(Folder(cwd),
        Path.TrimEndingDirectorySeparator(project), StringComparison.OrdinalIgnoreCase);

    // Codex 原生进程续聊后会把目录和日志路径都改成带扩展前缀的形式。
    internal static string WindowsPath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static int CountDsh(string root, string project)
    {
        // DSH 目录名会截断或转义，必须用会话头内的原始路径和 ID 核对。
        return DshLog.Headers(root, project).Select(x => x.Id).Distinct(StringComparer.Ordinal).Count();
    }
}
