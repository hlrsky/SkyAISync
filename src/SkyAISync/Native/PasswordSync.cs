using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SkyAISync;

// 同一存储目录只登记一份密码保护的随机同步密钥。密码不参与对象寻址，不会因输错密码而另建一组。
internal static class PasswordSync
{
    // 固定公开定位值沿用 Transfer 的对象命名规则，实际文件受桶、前缀或 HTTPS 根地址隔离。
    private static readonly string Locator = Convert.ToHexString(SHA256.HashData("SkyAISync/password"u8));
    // 格式版本同时用作认证数据。更改密钥派生参数时必须升级版本，不接受云端传入的迭代次数。
    private static ReadOnlySpan<byte> Version => "SKYPW1"u8;
    // 首版 PBKDF2-HMAC-SHA256 工作量，仅在用户设置或输入同步密码时执行。
    private const int Iterations = 600_000;
    // 密钥封装在版本标识后依次保存随机盐、随机数、认证标签和加密后的同步密钥。
    private const int SaltSize = 16, NonceSize = 12, TagSize = 16, KeySize = 32;

    // 创建和加入均接受 8 至 128 位非全空白密码。空目录需再次确认并允许创建，否则返回 null 且不写云端。
    internal static async Task<SyncPair?> ConnectAsync(StorageSettings storage, Transfer transfer, Guid device,
        string password, bool allHistory, bool create, CancellationToken stop)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length is < 8 or > 128)
            throw new ArgumentException(UiText.Get("PasswordLength"));
        if (device == Guid.Empty) throw new InvalidDataException(UiText.Get("DeviceIdError"));
        var envelope = await transfer.FindAsync(Locator, stop);
        if (envelope is null && !create) return null;

        byte[] secret = new byte[KeySize];
        try
        {
            if (envelope is null)
            {
                RandomNumberGenerator.Fill(secret);
                byte[] fresh = await Task.Run(() => Seal(password, secret), stop);
                if (!await transfer.TryCreateAsync(Locator, fresh, stop))
                {
                    // 另一端先完成了设置，必须使用对方实际登记的密钥，绝不把本次生成的密钥写回。
                    envelope = await transfer.FindAsync(Locator, stop) ?? throw new IOException();
                }
            }
            if (envelope is not null)
                await Task.Run(() => Unlock(password, envelope, secret), stop);

            stop.ThrowIfCancellationRequested();
            var pair = SyncPair.Protect(storage, secret, device, false, allHistory) with { UsesPassword = true };
            return await RegisterAsync(storage, transfer, pair, stop);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    // 为新目录生成独立的盐和随机数，仅返回带认证标签的密钥密文，不保存密码或派生密钥。
    private static byte[] Seal(string password, byte[] secret)
    {
        byte[] data = new byte[Version.Length + SaltSize + NonceSize + TagSize + KeySize];
        Version.CopyTo(data);
        var body = data.AsSpan(Version.Length);
        RandomNumberGenerator.Fill(body[..(SaltSize + NonceSize)]);
        using var aes = Cipher(password, body[..SaltSize]);
        aes.Encrypt(body.Slice(SaltSize, NonceSize), secret, body[^KeySize..],
            body.Slice(SaltSize + NonceSize, TagSize), Version);
        return data;
    }

    // 固定格式校验通过后解锁到调用方缓冲区。错误密码和损坏数据都不能进入设备登记流程。
    private static void Unlock(string password, byte[] data, byte[] secret)
    {
        if (data.Length != Version.Length + SaltSize + NonceSize + TagSize + KeySize ||
            !data.AsSpan().StartsWith(Version)) throw new InvalidDataException(UiText.Get("PasswordInvalid"));
        var body = data.AsSpan(Version.Length);
        using var aes = Cipher(password, body[..SaltSize]);
        aes.Decrypt(body.Slice(SaltSize, NonceSize), body[^KeySize..],
            body.Slice(SaltSize + NonceSize, TagSize), secret, Version);
    }

    // 通过系统密码学库从完整密码和该目录的盐派生封装密钥，用完立即清除临时字节。
    private static AesGcm Cipher(string password, ReadOnlySpan<byte> salt)
    {
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
        try { return new AesGcm(key, TagSize); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    // 先找回本机已有方向，再尝试占用空位。登记只发布空索引，项目与会话由后续同步按勾选范围处理。
    private static async Task<SyncPair> RegisterAsync(StorageSettings storage, Transfer transfer, SyncPair pair,
        CancellationToken stop)
    {
        string first = pair.CatalogKey(storage, false), second = pair.CatalogKey(storage, true);
        var a = await SyncCatalog.ReadAsync(transfer, first, stop);
        var b = await SyncCatalog.ReadAsync(transfer, second, stop);
        if (a?.Device == pair.Device) return pair;
        if (b?.Device == pair.Device) return pair with { Secondary = true };

        // 同时登记时，条件写入失败的一端重新核验占用者，不能覆盖已登记的另一台电脑。
        async Task<bool> ClaimAsync(string key)
        {
            var empty = new SyncCatalog(pair.Device, [], []);
            if (await transfer.TryCreateAsync(key, empty.Encrypt(key), stop)) return true;
            var existing = await SyncCatalog.ReadAsync(transfer, key, stop) ?? throw new IOException();
            return existing.Device == pair.Device;
        }

        if (a is null && await ClaimAsync(first)) return pair;
        if (b is null && await ClaimAsync(second)) return pair with { Secondary = true };
        throw new InvalidDataException(UiText.Get("PairUsed"));
    }
}
