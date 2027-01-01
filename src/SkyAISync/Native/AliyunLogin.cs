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

// 只读取用户明确选中的 OAuth 配置。长期令牌和续期由官方工具管理。
internal static class AliyunLogin
{
    // name 与 mode 用于校验来源；其余字段是 OSS 签名所需的临时凭据及过期时间，不写入存储设置。
    private sealed record Profile(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("mode")] string? Mode,
        [property: JsonPropertyName("access_key_id")] string? Id,
        [property: JsonPropertyName("access_key_secret")] string? Secret,
        [property: JsonPropertyName("sts_token")] string? Token,
        [property: JsonPropertyName("sts_expiration")] long Expiry);

    private static InvalidDataException Unavailable() => new(UiText.Get("CliError"));

    // 只传递已知的本地化提示，不让命令行中的账号、请求地址或令牌进入同步报告。
    internal static bool IsLoginError(Exception error) => error is InvalidDataException &&
        (error.Message == UiText.Get("CliMissing") || error.Message == UiText.Get("CliError") ||
         error.Message == UiText.Get("CliSignInRequired"));

    // 命令失败时由这里统一选择安全的错误提示。
    internal static InvalidDataException CommandFailed(ReadOnlySpan<byte> error) =>
        error.IndexOf("invalid_grant"u8) >= 0 ? new(UiText.Get("CliSignInRequired")) : Unavailable();

    // 在调用方的取消期限内取得所选配置的临时凭据。来源消失时禁止改读当前账号。
    internal static async Task<StaticCredentialsProvider> GetAsync(AliyunProfile? selected, CancellationToken stop)
    {
        if (selected is null || !selected.IsAvailable()) throw new InvalidDataException(UiText.Get("CliMissing"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            return await ResolveAsync(selected, start => RunAsync(start, timeout.Token));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or JsonException or UnauthorizedAccessException)
        {
            // 第三方输出可能带有账号标识，禁止原样显示或记录。
            throw Unavailable();
        }
    }

    // 读取和续期共用同一个配置选择。调用器返回 CLI 输出，处理完立即擦除原始字节。
    internal static async Task<StaticCredentialsProvider> ResolveAsync(AliyunProfile selected,
        Func<ProcessStartInfo, Task<byte[]>> run)
    {
        if (!AliyunProfile.ValidName(selected.Name)) throw Unavailable();

        // 首读与续期后复读都必须返回指定名称的 OAuth 配置，防止 CLI 忽略参数或回退。
        async Task<Profile> ReadAsync()
        {
            byte[] bytes = await run(Command(selected, "configure", "get"));
            try
            {
                var profile = JsonSerializer.Deserialize<Profile>(bytes);
                return profile?.Mode == "OAuth" && profile.Name == selected.Name ? profile : throw Unavailable();
            }
            finally { Array.Clear(bytes); }
        }

        var profile = await ReadAsync();
        if (profile.Expiry <= DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds())
        {
            // 只读身份请求会触发 CLI 自己的续期流程，响应中的身份信息无需保留。
            Array.Clear(await run(Command(selected, "sts", "GetCallerIdentity")));
            profile = await ReadAsync();
        }
        if (profile.Expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Secret) ||
            string.IsNullOrWhiteSpace(profile.Token)) throw Unavailable();
        return new StaticCredentialsProvider(profile.Id, profile.Secret, profile.Token);
    }

    // 只调用固定目录中的官方 CLI。按参数传入名称和路径，避免空格、引号改变命令含义。
    private static ProcessStartInfo Command(AliyunProfile selected, string service, string action)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyAISync", "Tools", "aliyun.exe");
        var start = new ProcessStartInfo(path)
        {
            ArgumentList = { service, action, "--profile", selected.Name, "--config-path", selected.ConfigFile },
            WorkingDirectory = Path.GetDirectoryName(path)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var key in new[] { "OSS_ACCESS_KEY_ID", "OSS_ACCESS_KEY_SECRET", "OSS_SESSION_TOKEN",
            "SKYAISYNC_GITHUB_TOKEN", "SKYAISYNC_RELAY_TOKEN", "ALIBABA_CLOUD_ACCESS_KEY_ID",
            "ALIBABA_CLOUD_ACCESS_KEY_SECRET", "ALIBABA_CLOUD_SECURITY_TOKEN", "ALIBABA_CLOUD_PROFILE",
            "ALIBABACLOUD_PROFILE", "ALICLOUD_PROFILE", "ALIBABA_CLOUD_IGNORE_PROFILE", "ALIBABA_CLOUD_CONFIG_FILE",
            "ALIBABA_CLOUD_CREDENTIALS_FILE", "ALIBABA_CLOUD_ENDPOINT" })
            start.Environment.Remove(key);

        // Windows CLI 还会从主目录定位配置与续期缓存，只修改子进程，保留系统和项目环境。
        var home = AliyunProfile.Home(selected.Isolated);
        string drive = Path.GetPathRoot(home)!.TrimEnd(Path.DirectorySeparatorChar);
        start.Environment["HOMEDRIVE"] = drive;
        start.Environment["HOMEPATH"] = home[drive.Length..];
        return start;
    }

    // 只检查错误流开头的协议错误码。持续排空剩余输出，避免子进程因管道写满而挂起。
    private static async Task<int> ReadErrorAsync(Stream source, byte[] prefix, CancellationToken stop)
    {
        int count = await source.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, stop);
        await source.CopyToAsync(Stream.Null, stop);
        return count;
    }

    // 执行已限定配置的 CLI 命令，返回标准输出供解析，在取消时回收子进程并清空两份缓冲。
    private static async Task<byte[]> RunAsync(ProcessStartInfo start, CancellationToken stop)
    {
        using var process = Process.Start(start) ?? throw Unavailable();
        process.StandardInput.Close();
        using var buffer = new MemoryStream();
        var error = new byte[4096];
        try
        {
            var readError = ReadErrorAsync(process.StandardError.BaseStream, error, stop);
            await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(buffer, stop),
                readError, process.WaitForExitAsync(stop));
            if (process.ExitCode != 0) throw CommandFailed(error.AsSpan(0, await readError));
            return buffer.ToArray();
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            Array.Clear(error);
            Array.Clear(buffer.GetBuffer());
        }
    }
}
