using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkyAISync;

// 一次配对只连接两台电脑。云端只存密文，配对密钥用当前 Windows 用户的 DPAPI 保护。
internal sealed record SyncPair(Guid Device, bool Secondary, byte[] ProtectedSecret, DateTimeOffset Since, bool Enabled)
{
    private static byte[] Scope(StorageSettings storage) => Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { storage.Kind, storage.Endpoint, storage.Bucket, storage.Prefix }));

    public static SyncPair Create(StorageSettings storage, string? invitation, bool allHistory)
    {
        byte[] secret = invitation is null ? RandomNumberGenerator.GetBytes(32) : Parse(invitation.Trim());
        try
        {
            return new(Guid.NewGuid(), invitation is not null,
                ProtectedData.Protect(secret, Scope(storage), DataProtectionScope.CurrentUser),
                allHistory ? DateTimeOffset.MinValue : DateTimeOffset.UtcNow, true);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static string Encode(byte[] key) =>
        "SKY1-" + Convert.ToHexString(key) + "-" + Convert.ToHexString(SHA256.HashData(key)[..4]);

    private static byte[] Parse(string text)
    {
        if (text.Length != 78) throw new FormatException();
        var key = Convert.FromHexString(text.AsSpan(5, 64));
        if (!string.Equals(Encode(key), text, StringComparison.OrdinalIgnoreCase)) throw new FormatException();
        return key;
    }

    public string Invitation(StorageSettings storage)
    {
        if (Secondary) throw new InvalidOperationException();
        var secret = Open(storage);
        try { return Encode(secret); }
        finally { CryptographicOperations.ZeroMemory(secret); }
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
