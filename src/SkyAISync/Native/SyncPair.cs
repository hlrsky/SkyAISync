using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkyAISync;

// 两台电脑分别写入 A/B 索引。设备标识、加密密钥、历史范围与开关沿用旧版格式。
internal sealed record SyncPair(Guid Device, bool Secondary, byte[] ProtectedSecret, DateTimeOffset Since, bool Enabled)
{
    // 已通过个人密码登记的设备为 true。旧版记录缺省为 false，仍使用原有索引和密钥。
    public bool UsesPassword { get; init; }

    private static byte[] Scope(StorageSettings storage) => Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { storage.Kind, storage.Endpoint, storage.Bucket, storage.Prefix }));

    // 将共享密钥按 Windows 用户和存储位置保护，返回指定设备、索引方向和历史范围的本地记录。
    internal static SyncPair Protect(StorageSettings storage, byte[] secret, Guid device, bool secondary, bool allHistory)
    {
        if (device == Guid.Empty || secret.Length != 32) throw new CryptographicException();
        return new(device, secondary, ProtectedData.Protect(secret, Scope(storage), DataProtectionScope.CurrentUser),
            allHistory ? DateTimeOffset.MinValue : DateTimeOffset.UtcNow, true);
    }

    private byte[] Open(StorageSettings storage)
    {
        if (ProtectedSecret is null || Device == Guid.Empty) throw new CryptographicException();
        return ProtectedData.Unprotect(ProtectedSecret, Scope(storage), DataProtectionScope.CurrentUser);
    }

    public string CatalogKey(StorageSettings storage, bool peer)
    {
        byte[] secret = Open(storage);
        try
        {
            // 两个方向有独立的地址和密钥，断网后同时上线也不会争写同一个索引。
            return Convert.ToHexString(HMACSHA256.HashData(secret,
                Secondary ^ peer ? "SkyAISync/auto/v1/B"u8 : "SkyAISync/auto/v1/A"u8));
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}

internal sealed record ChatKey(Guid Project, ClientKind Kind, int Format, string Id);
internal sealed record SyncItem(ChatKey Key, string Digest, string Code, string? Previous, string? Revision = null);
internal sealed record SyncCatalog(Guid Device, Guid[] Projects, SyncItem[] Items)
{
    // 目录与手动会话包使用独立的认证域，目录中包含的传输码也不能明文落盘。
    private static ReadOnlySpan<byte> Domain => "SkyAISync/catalog/v1"u8;

    internal byte[] Encrypt(string key)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(this);
        try
        {
            if (clear.Length > Packet.MaxBytes - 28) throw Conversation.Invalid();
            var bytes = new byte[clear.Length + 28];
            var nonce = bytes.AsSpan(0, 12);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(Convert.FromHexString(key), 16);
            aes.Encrypt(nonce, clear, bytes.AsSpan(28), bytes.AsSpan(12, 16), Domain);
            return bytes;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    internal static async Task<SyncCatalog?> ReadAsync(Transfer transfer, string key, CancellationToken stop)
    {
        var bytes = await transfer.FindAsync(key, stop);
        if (bytes is null) return null;
        if (bytes.Length <= 28) throw Conversation.Invalid();
        var clear = new byte[bytes.Length - 28];
        try
        {
            using var aes = new AesGcm(Convert.FromHexString(key), 16);
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), clear, Domain);
            var catalog = JsonSerializer.Deserialize<SyncCatalog>(clear) ?? throw Conversation.Invalid();
            if (catalog.Device == Guid.Empty || catalog.Items is null || catalog.Projects is null)
                throw Conversation.Invalid();
            foreach (var item in catalog.Items)
            {
                if (item?.Key is not { } id || item.Code is null || item.Digest is not { Length: 64 } ||
                    !Enum.IsDefined(id.Kind) || !Conversation.ValidId(id.Kind, id.Id)) throw Conversation.Invalid();
                _ = Packet.ObjectName(item.Code);
            }
            return catalog;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}
