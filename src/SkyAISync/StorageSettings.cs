using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SkyAISync;

internal enum StorageKind { Https, Oss }

// 位置、项目映射和受保护的凭据仅供本机使用，不进入会话包和设备索引。
internal sealed record StorageSettings(StorageKind Kind, string Endpoint, string Bucket = "", string Prefix = "")
{
    public ProjectBinding[] Projects { get; init; } = [];
    // 旧配置默认未配对，保存存储地址本身不授权读取和同步历史会话。
    public SyncPair? Pair { get; init; }
    public Guid[] Excluded { get; init; } = [];
    // 兼容旧版配置。未启用 CLI 且没有手填密文时，沿用环境变量。
    public bool UseAliyunCli { get; init; }
    // 仅记录本机选定的 CLI 配置名与来源，不保存 OAuth 令牌。旧版本没有此项，升级后需手动选择。
    public AliyunProfile? CliProfile { get; init; }
    public byte[]? ProtectedOssAccess { get; init; }

    public bool SameLocation(StorageSettings? other) => other is not null && Kind == other.Kind &&
        Endpoint == other.Endpoint && Bucket == other.Bucket && Prefix == other.Prefix;
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => Kind == StorageKind.Oss ? UiText.Get("OssName") : UiText.Get("HttpsName");

    // 保存时就核对签名所需的 OSS 地域，避免用户在换机前才发现地址不能使用。
    internal static string? OssRegion(Uri uri)
    {
        var match = Regex.Match(uri.Host, @"\Aoss-([a-z0-9-]+?)(?:-internal)?\.aliyuncs\.com\z");
        return match.Success && uri.IsDefaultPort ? match.Groups[1].Value : null;
    }

    // 返回首个配置错误。仅加载旧文件时允许待修正的地域和未绑定的 CLI，保存和传输必须完整校验。
    public string? Validate(bool allowLegacy = false)
    {
        if (!Enum.IsDefined(Kind))
            return UiText.Get("ChooseStorage");
        if (Excluded is null || Projects is null || Projects.Any(p => p is null || p.Key == Guid.Empty ||
            string.IsNullOrWhiteSpace(p.Folder) || !Path.IsPathFullyQualified(p.Folder) || p.Folder.Contains('\0')) ||
            Projects.DistinctBy(p => p.Key).Count() != Projects.Length ||
            Projects.DistinctBy(p => p.Folder, StringComparer.OrdinalIgnoreCase).Count() != Projects.Length)
            return UiText.Get("InvalidMapping");

        if (string.IsNullOrWhiteSpace(Endpoint) || Endpoint.Any(char.IsWhiteSpace) ||
            Endpoint.IndexOfAny(['?', '#', '@', '\\']) >= 0 ||
            !Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0 || uri.UserInfo.Length != 0)
            return UiText.Get("InvalidEndpoint");

        if (Kind == StorageKind.Https)
            return Bucket == "" && Prefix == "" && !UseAliyunCli && CliProfile is null && ProtectedOssAccess is null
                ? null : UiText.Get("OnlyRoot");

        if (ProtectedOssAccess is not null && (UseAliyunCli || ProtectedOssAccess.Length == 0))
            return UiText.Get("AccessInvalid");
        if (CliProfile is not null && (!UseAliyunCli || !AliyunProfile.ValidName(CliProfile.Name)))
            return UiText.Get("AccessInvalid");
        if (UseAliyunCli && CliProfile is null && !allowLegacy)
            return UiText.Get("CliChoose");
        if (uri.AbsolutePath != "/")
            return UiText.Get("OnlyEndpoint");
        if (!allowLegacy && OssRegion(uri) is null)
            return UiText.Get("OssRegion");
        if (Bucket is null || !Regex.IsMatch(Bucket, @"\A[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z"))
            return UiText.Get("InvalidBucket");
        if (Prefix is null || Prefix.Contains('\\') || Prefix.Any(char.IsControl) ||
            (Prefix != "" && Prefix.Split('/').Any(part => part is "" or "." or "..")))
            return UiText.Get("InvalidPrefix");
        return null;
    }
}

internal sealed class SettingsStore(string file)
{
    internal string LanguageFile => Path.Combine(Path.GetDirectoryName(file)!, "language.txt");

    internal static SettingsStore ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyAISync", "storage.json"));

    // 首次登记前将随机设备标识单独落盘。断开、写入中断或重试仍可找回本机索引，不依赖机器名。
    internal Guid GetDeviceId()
    {
        string path = Path.Combine(Path.GetDirectoryName(file)!, "sync-device.id");
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, Guid.NewGuid().ToString("N"));
                File.Move(temporary, path);
            }
            finally { File.Delete(temporary); }
        }
        return Guid.TryParseExact(File.ReadAllText(path), "N", out var id) && id != Guid.Empty
            ? id : throw new InvalidDataException(UiText.Get("DeviceIdError"));
    }

    // 首次运行及配置损坏时都留在设置页，绝不回退到公共存储。
    public StorageSettings? Load()
    {
        if (!File.Exists(file)) return null;
        try
        {
            var settings = JsonSerializer.Deserialize<StorageSettings>(File.ReadAllBytes(file), Options);
            // 保留旧映射和配对，待用户修正地域或明确选择 CLI 配置后再恢复传输。
            return settings is not null && settings.Validate(allowLegacy: true) is null ? settings : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Save(StorageSettings settings)
    {
        if (settings.Validate() is string error) throw new ArgumentException(error);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // 在同一目录完成替换，写入失败时保留上一次有效配置。
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(settings, Options));
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter<StorageKind>() }
    };
}
