using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SkyAISync;

internal sealed record ClientSource(ClientKind Kind, string Root)
{
    public NativeClient For(ProjectBinding project) => new(Kind, Root, project);

    public static ClientSource[] Local()
    {
        var sources = LocalScan.Run().Select(row => new ClientSource(row.Kind, row.Root)).ToList();
        string cli = sources.Single(s => s.Kind == ClientKind.Antigravity).Root + "-cli";
        if (File.Exists(Path.Combine(cli, "conversation_summaries.db")))
            sources.Add(new(ClientKind.Antigravity, cli));
        return sources.ToArray();
    }
}

internal static class ProjectDiscovery
{
    // 只查看原生客户端已经登记的根目录，绝不在整块磁盘上查找项目。
    public static async Task<ProjectBinding[]> FindAsync(IEnumerable<ClientSource> sources,
        ProjectBinding[] manual, CancellationToken stop)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            stop.ThrowIfCancellationRequested();
            try { Collect(source, folders); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 一个客户端未安装、索引占用或格式不兼容时，继续发现其他客户端的项目。
            }
        }

        var found = new List<ProjectBinding>();
        foreach (string folder in folders)
        {
            stop.ThrowIfCancellationRequested();
            if (manual.Any(p => ProjectIndex.Matches(folder, p.Folder))) continue;
            try
            {
                if (!LocalCheckout(folder)) continue;
                if (await ProjectBinding.DetectAsync(folder) is Guid key && manual.All(p => p.Key != key))
                    found.Add(new(key, folder, true));
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { }
        }

        // 同一远端有多份检出时不猜测，交给用户明确指定其中一份。
        return found.GroupBy(p => p.Key).Where(g => g.Count() == 1).Select(g => g.Single())
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool LocalCheckout(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || !Path.IsPathRooted(folder) || folder.Length < 3 ||
            !char.IsAsciiLetter(folder[0]) || folder[1] != ':' || Path.GetFullPath(folder) != folder ||
            new DriveInfo(folder[..3]).DriveType != DriveType.Fixed) return false;

        // 不跟随目录联接、工作树指针或链接到其他位置的 Git 配置。
        for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        string git = Path.Combine(folder, ".git");
        string config = Path.Combine(git, "config");
        return Directory.Exists(git) && !File.GetAttributes(git).HasFlag(FileAttributes.ReparsePoint) &&
            File.Exists(config) && !File.GetAttributes(config).HasFlag(FileAttributes.ReparsePoint);
    }

    private static void Collect(ClientSource source, HashSet<string> folders)
    {
        void Add(string value)
        {
            if (ProjectIndex.Folder(value) is { Length: > 0 } path) folders.Add(path);
        }

        if (source.Kind == ClientKind.Dsh)
        {
            foreach (var _ in DshLog.Headers(source.Root, null, Add)) { }
            return;
        }
        var client = source.For(new(Guid.Empty, source.Root, false));
        if (!File.Exists(client.Index)) return;
        using var db = NativeDb.Open(client.Index);
        using var query = source.Kind switch
        {
            ClientKind.T3 => db.Query("SELECT DISTINCT workspace_root FROM projection_projects WHERE deleted_at IS NULL"),
            ClientKind.Codex => db.Query("SELECT DISTINCT cwd FROM threads WHERE archived=0"),
            ClientKind.Antigravity => db.Query($"""
                SELECT DISTINCT json_extract(workspace_uris,'$[0]') FROM conversation_summaries
                WHERE {ProjectIndex.OneWorkspace} AND app_data_dir=@p0 AND parent_conversation_id=''
                """, client.GravityApp),
            _ => throw Conversation.Invalid()
        };
        using var reader = query.ExecuteReader();
        while (reader.Read())
            if (!reader.IsDBNull(0)) Add(reader.GetString(0));
    }
}
