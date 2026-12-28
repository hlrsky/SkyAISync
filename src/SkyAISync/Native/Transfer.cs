using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OSS = AlibabaCloud.OSS.V2;

namespace SkyAISync;

internal sealed record Packet(string Code, byte[] Bytes)
{
    public const int MaxBytes = 64 * 1024 * 1024;
    private const int Header = 28;

    // 每次发送独立生成密钥。中转只看到密钥摘要和密文，配对码不能用作解密凭据。
    public static Packet Seal(Conversation chat)
    {
        chat.Validate(chat.Project, chat.Kind);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(chat);
        try
        {
            if (clear.Length > MaxBytes - Header) throw Conversation.Invalid();
            byte[] bytes = new byte[Header + clear.Length];
            RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(bytes.AsSpan(0, 12), clear, bytes.AsSpan(Header), bytes.AsSpan(12, 16), chat.Project.ToByteArray());
            return new(Convert.ToHexString(key), bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] Key(string code) => code.Length == 64 && Regex.IsMatch(code, @"\A[a-fA-F0-9]+\z")
        ? Convert.FromHexString(code) : throw new InvalidDataException(UiText.Get("InvalidTransfer"));

    public static string ObjectName(string code)
    {
        byte[] key = Key(code);
        try { return $"skyaisync/v1/{Convert.ToHexString(SHA256.HashData(key))}.sky"; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public Conversation Decode(Guid project, ClientKind kind)
    {
        if (Bytes.Length is <= Header or > MaxBytes) throw Conversation.Invalid();
        byte[] key = Key(Code);
        byte[] clear = new byte[Bytes.Length - Header];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(Bytes.AsSpan(0, 12), Bytes.AsSpan(Header), Bytes.AsSpan(12, 16), clear, project.ToByteArray());
            var chat = JsonSerializer.Deserialize<Conversation>(clear) ?? throw Conversation.Invalid();
            chat.Validate(project, kind);
            return chat;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
        }
    }
}

internal sealed class Transfer(StorageSettings settings, HttpClient? http = null)
{
    // 只复用该存储配置的凭据，保存设置时会重建传输实例。
    private OSS.Credentials.StaticCredentialsProvider? credentials;
    private DateTimeOffset refreshAt;
    private static readonly HttpClient Relay = new(new HttpClientHandler { AllowAutoRedirect = false });

    public async Task<string> SendAsync(Conversation chat, CancellationToken stop)
    {
        var packet = await Task.Run(() => Packet.Seal(chat), stop);
        await PutVerifiedAsync(packet.Code, packet.Bytes, stop);
        return packet.Code;
    }

    internal async Task PutVerifiedAsync(string code, byte[] bytes, CancellationToken stop, bool create = false)
    {
        await ExchangeAsync(code, bytes, stop, create);
        // 防止错误的中转地址返回普通成功页。只有原样读回密文才能提示用户关机。
        var stored = await ExchangeAsync(code, null, stop);
        if (!stored.AsSpan().SequenceEqual(bytes)) throw new InvalidDataException(UiText.Get("ReadBackFailed"));
    }

    // 首次登记密码或设备时仅创建并读回。遇到并发占用返回 false，调用方必须重新读取并认证已有对象。
    internal async Task<bool> TryCreateAsync(string code, byte[] bytes, CancellationToken stop)
    {
        try
        {
            await PutVerifiedAsync(code, bytes, stop, create: true);
            return true;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Conflict
            or System.Net.HttpStatusCode.PreconditionFailed) { return false; }
        catch (OSS.OperationException ex) when (ex.InnerException is OSS.ServiceException { StatusCode: 409 }) { return false; }
        catch (OSS.ServiceException ex) when (ex.StatusCode == 409) { return false; }
    }

    internal async Task<byte[]?> FindAsync(string code, CancellationToken stop)
    {
        // 只有明确的 404 才表示对端尚未登记。授权失败或断网不能当成空目录写回。
        try { return await ExchangeAsync(code, null, stop); }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
        catch (OSS.OperationException e) when (e.InnerException is OSS.ServiceException { StatusCode: 404 }) { return null; }
        catch (OSS.ServiceException e) when (e.StatusCode == 404) { return null; }
    }

    public async Task<Conversation> ReceiveAsync(string code, NativeClient target, CancellationToken stop)
    {
        byte[] bytes = await ExchangeAsync(code.Trim(), null, stop);
        var chat = await Task.Run(() => new Packet(code.Trim(), bytes).Decode(target.Project.Key, target.Kind), stop);
        // 在显示预览或定位已存在的会话之前，核对反重力桌面版与命令行版的目标。
        target.CheckTarget(chat);
        return chat;
    }

    private async Task<byte[]> ExchangeAsync(string code, byte[]? upload, CancellationToken stop, bool create = false)
    {
        if (settings.Validate() is string error) throw new InvalidDataException(error);
        string name = Packet.ObjectName(code);
        if (settings.Kind == StorageKind.Oss) return await OssAsync(name, upload, stop, create);

        using var request = new HttpRequestMessage(upload is null ? HttpMethod.Get : HttpMethod.Put,
            $"{settings.Endpoint.TrimEnd('/')}/{name}");
        if (upload is not null) request.Content = new ByteArrayContent(upload);
        if (create) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        string? token = Environment.GetEnvironmentVariable("SKYAISYNC_RELAY_TOKEN");
        if (!string.IsNullOrEmpty(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await (http ?? Relay).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop);
        response.EnsureSuccessStatusCode();
        if (upload is not null) return [];
        await using var stream = await response.Content.ReadAsStreamAsync(stop);
        return await ReadLimitedAsync(stream, stop);
    }

    // 使用本次存储快照的固定授权读写对象。上传返回空数组，下载返回密文，create 要求只创建新对象。
    private async Task<byte[]> OssAsync(string name, byte[]? upload, CancellationToken stop, bool create)
    {
        // 只将 OSS 签名请求发往用户选定的阿里云地域域名，禁止向任意主机发送临时凭据。
        var endpoint = new Uri(settings.Endpoint);
        var config = OSS.Configuration.LoadDefault();
        config.Region = StorageSettings.OssRegion(endpoint) ?? throw new InvalidDataException(UiText.Get("OssRegion"));
        config.Endpoint = endpoint.GetLeftPart(UriPartial.Authority);
        // 只使用用户在本机选择的身份来源，续期失败时禁止悄悄改用其他账号。
        if (settings.ProtectedOssAccess is not null)
            config.CredentialsProvider = credentials ??= OssAccess.Open(settings);
        else if (settings.UseAliyunCli)
        {
            if (credentials is null || DateTimeOffset.UtcNow >= refreshAt)
            {
                credentials = await AliyunLogin.GetAsync(settings.CliProfile, stop);
                refreshAt = DateTimeOffset.UtcNow.AddMinutes(1);
            }
            config.CredentialsProvider = credentials;
        }
        else config.CredentialsProvider = new OSS.Credentials.EnvironmentVariableCredentialsProvider();
        using var client = new OSS.Client(config);
        string key = settings.Prefix == "" ? name : $"{settings.Prefix}/{name}";
        if (upload is not null)
        {
            using var stream = new MemoryStream(upload, writable: false);
            // 版本控制桶会忽略 PutObject 的禁止覆盖标志。首次登记限定偏移为零，已存在的非空对象不能被覆盖。
            if (create)
                await client.AppendObjectAsync(new OSS.Models.AppendObjectRequest
                { Bucket = settings.Bucket, Key = key, Body = stream, Position = 0 }, default, stop);
            else
                await client.PutObjectAsync(new OSS.Models.PutObjectRequest
                { Bucket = settings.Bucket, Key = key, Body = stream }, default, stop);
            return [];
        }
        var result = await client.GetObjectAsync(new OSS.Models.GetObjectRequest
        { Bucket = settings.Bucket, Key = key }, HttpCompletionOption.ResponseHeadersRead, default, stop);
        await using var body = result.Body ?? throw Conversation.Invalid();
        return await ReadLimitedAsync(body, stop);
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, CancellationToken stop)
    {
        using var output = new MemoryStream();
        var block = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(block, stop)) != 0)
        {
            if (output.Length + n > Packet.MaxBytes) throw Conversation.Invalid();
            output.Write(block, 0, n);
        }
        return output.ToArray();
    }
}
