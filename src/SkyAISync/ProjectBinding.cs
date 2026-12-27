using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace SkyAISync;

// 项目标识只用于配对会话。目录只在本机使用，不向项目写入标记文件。
internal sealed record ProjectBinding(Guid Key, string Folder, bool FromGit)
{
    // 列表只展示项目名，配对来源和标识在悬停时查看。
    [System.Text.Json.Serialization.JsonIgnore]
    public string Name => new DirectoryInfo(Folder).Name;
    [System.Text.Json.Serialization.JsonIgnore]
    public string Summary => $"{Name}   ·   {(FromGit ? UiText.Get("GitOrigin") : UiText.Get("Manual"))}   ·   {Key.ToString("N")[..8]}";

    public static async Task<Guid?> DetectAsync(string folder)
    {
        string marker = Path.Combine(folder, ".git");
        if (!Directory.Exists(marker) && !File.Exists(marker)) return null;

        // 仅查询所选根目录的 origin，不跟随配置中的 include，也不访问远端。
        string? gitPath = FindGit();
        if (gitPath is null) return null;
        var start = new ProcessStartInfo(gitPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-C", folder, "config", "--local", "--no-includes", "--get", "remote.origin.url" }
        };
        start.Environment.Remove("GIT_DIR");
        start.Environment.Remove("GIT_WORK_TREE");
        start.Environment.Remove("GIT_CONFIG");
        // 查询 Git 远端无需继承更新或会话存储的授权。
        foreach (var variable in new[] { "SKYAISYNC_GITHUB_TOKEN", "SKYAISYNC_RELAY_TOKEN",
            "OSS_ACCESS_KEY_ID", "OSS_ACCESS_KEY_SECRET", "OSS_SESSION_TOKEN" })
            start.Environment.Remove(variable);
        try
        {
            using var git = Process.Start(start)!;
            var output = git.StandardOutput.ReadToEndAsync();
            var errors = git.StandardError.ReadToEndAsync();
            try
            {
                await git.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
            }
            catch (TimeoutException)
            {
                git.Kill();
                return null;
            }
            await errors;
            return git.ExitCode == 0 ? KeyFromRemote((await output).Trim()) : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? FindGit()
    {
        // 只在 PATH 的绝对目录中定位 Git，避免误启动当前工作目录的同名文件。
        foreach (string path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = path.Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            string candidate = Path.Combine(directory, "git.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    internal static Guid? KeyFromRemote(string remote)
    {
        // 将 git@host:group/name 与 HTTPS 地址归一，忽略凭据，保留仓库路径大小写与非标准端口。
        if (!remote.Contains("://"))
        {
            int colon = remote.IndexOf(':');
            if (colon <= 1 || remote[..colon].IndexOfAny(['/', '\\']) >= 0) return null;
            remote = $"ssh://{remote[..colon]}/{remote[(colon + 1)..]}";
        }
        if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http" or "ssh" or "git") || uri.Host.Length == 0 || uri.Query != "")
            return null;

        string path = uri.AbsolutePath.Trim('/');
        if (path.EndsWith(".git", StringComparison.Ordinal)) path = path[..^4];
        if (path.Length == 0) return null;
        string port = uri.IsDefaultPort || (uri.Scheme, uri.Port) is ("ssh", 22) or ("git", 9418) ? "" : $":{uri.Port}";
        string identity = $"{uri.IdnHost.ToLowerInvariant()}{port}/{path}";
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
    }
}
