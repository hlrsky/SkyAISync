using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using AlibabaCloud.OSS.V2.Credentials;

namespace SkyAISync;

// 手填凭据与设备配对密钥分开保护。更换桶或目录时，禁止自动带入上一个位置的凭据。
internal static class OssAccess
{
    private static byte[] Scope(StorageSettings settings) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        Purpose = "SkyAISync/oss-access/v1",
        settings.Endpoint,
        settings.Bucket,
        settings.Prefix
    });

    // 以输入的 RAM 凭据生成加密配置，同位置可保留原密文。切换为手填时同时解除 CLI 选择。
    public static StorageSettings WithOssAccess(this StorageSettings settings, string id, string secret, string token,
        StorageSettings? previous = null)
    {
        // 仅原位置且三栏全部留空时保留旧值，禁止混用两套凭据。
        if (id.Length == 0 && secret.Length == 0 && token.Length == 0 && previous?.ProtectedOssAccess is not null &&
            settings.SameLocation(previous))
        {
            _ = Open(previous);
            return settings with { UseAliyunCli = false, CliProfile = null, ProtectedOssAccess = previous.ProtectedOssAccess };
        }
        if (settings.Kind != StorageKind.Oss || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret))
            throw new ArgumentException(UiText.Get("AccessRequired"));

        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(new[] { id.Trim(), secret.Trim(), token.Trim() });
        try
        {
            return settings with
            {
                UseAliyunCli = false,
                CliProfile = null,
                ProtectedOssAccess = ProtectedData.Protect(clear, Scope(settings), DataProtectionScope.CurrentUser)
            };
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public static StaticCredentialsProvider Open(StorageSettings settings)
    {
        if (settings.Kind != StorageKind.Oss || settings.UseAliyunCli || settings.ProtectedOssAccess is not { Length: > 0 } blob)
            throw Invalid();
        try
        {
            byte[] clear = ProtectedData.Unprotect(blob, Scope(settings), DataProtectionScope.CurrentUser);
            try
            {
                var values = JsonSerializer.Deserialize<string[]>(clear);
                if (values is not [_, _, _] || string.IsNullOrWhiteSpace(values[0]) ||
                    string.IsNullOrWhiteSpace(values[1]) || values[2] is null) throw Invalid();
                return values[2].Length == 0 ? new(values[0], values[1]) : new(values[0], values[1], values[2]);
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            // 不回退到其他账号，也不向界面或日志传递底层错误。
            throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new(UiText.Get("AccessInvalid"));
}
