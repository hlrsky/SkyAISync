using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AlibabaCloud.OSS.V2.Credentials;

namespace SkyAISync;

// 只读取 CLI 当前 OAuth 配置中的临时凭据。长期令牌和续期由官方工具管理。
internal static class AliyunLogin
{
    private sealed record Profile(
        [property: JsonPropertyName("mode")] string? Mode,
        [property: JsonPropertyName("access_key_id")] string? Id,
        [property: JsonPropertyName("access_key_secret")] string? Secret,
        [property: JsonPropertyName("sts_token")] string? Token,
        [property: JsonPropertyName("sts_expiration")] long Expiry);

    private static InvalidDataException Unavailable() => new(UiText.Get("CliError"));

    internal static async Task<StaticCredentialsProvider> GetAsync(CancellationToken stop)
    {
        // 不搜索项目目录或 PATH，避免执行不受信任的同名程序。
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyAISync", "Tools", "aliyun.exe");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            return await ResolveAsync(command => RunAsync(path, command, timeout.Token));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or JsonException or UnauthorizedAccessException)
        {
            // 第三方输出可能带有账号标识，禁止原样显示或记录。
            throw Unavailable();
        }
    }

    internal static async Task<StaticCredentialsProvider> ResolveAsync(Func<string, Task<byte[]>> run)
    {
        async Task<Profile> ReadAsync()
        {
            byte[] bytes = await run("configure get");
            try
            {
                var profile = JsonSerializer.Deserialize<Profile>(bytes);
                return profile?.Mode == "OAuth" ? profile : throw Unavailable();
            }
            finally { Array.Clear(bytes); }
        }

        var profile = await ReadAsync();
        if (profile.Expiry <= DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds())
        {
            // 只读身份请求会触发 CLI 自己的续期流程，响应中的身份信息无需保留。
            Array.Clear(await run("sts GetCallerIdentity"));
            profile = await ReadAsync();
        }
        if (profile.Expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Secret) ||
            string.IsNullOrWhiteSpace(profile.Token)) throw Unavailable();
        return new StaticCredentialsProvider(profile.Id, profile.Secret, profile.Token);
    }

    private static async Task<byte[]> RunAsync(string path, string command, CancellationToken stop)
    {
        var start = new ProcessStartInfo(path, command)
        {
            WorkingDirectory = Path.GetDirectoryName(path)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var key in new[] { "OSS_ACCESS_KEY_ID", "OSS_ACCESS_KEY_SECRET", "OSS_SESSION_TOKEN",
            "SKYAISYNC_GITHUB_TOKEN", "SKYAISYNC_RELAY_TOKEN", "ALIBABA_CLOUD_ACCESS_KEY_ID",
            "ALIBABA_CLOUD_ACCESS_KEY_SECRET", "ALIBABA_CLOUD_SECURITY_TOKEN" })
            start.Environment.Remove(key);

        using var process = Process.Start(start) ?? throw Unavailable();
        process.StandardInput.Close();
        using var buffer = new MemoryStream();
        try
        {
            await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(buffer, stop),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, stop), process.WaitForExitAsync(stop));
            if (process.ExitCode != 0) throw Unavailable();
            return buffer.ToArray();
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            Array.Clear(buffer.GetBuffer());
        }
    }
}
