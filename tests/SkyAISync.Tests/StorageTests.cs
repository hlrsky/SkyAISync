using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SkyAISync.Tests;

[TestClass]
public sealed class StorageTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("SkyStorage-");
    private string FilePath => Path.Combine(temp.FullName, "storage.json");
    private static readonly StorageSettings Oss = new(StorageKind.Oss, "https://oss-cn-example.aliyuncs.com", "sample-bucket");

    // 本地连接保存失败或断开后仍可凭同一标识找回索引，标识损坏时不自动抢占另一台的位置。
    [TestMethod]
    public void DeviceId_SurvivesStorageChangesAndRejectsCorruption()
    {
        var store = new SettingsStore(FilePath);
        var id = store.GetDeviceId();
        Assert.AreNotEqual(Guid.Empty, id);
        store.Save(Oss);
        Assert.AreEqual(id, new SettingsStore(FilePath).GetDeviceId());
        var file = Path.Combine(temp.FullName, "sync-device.id");
        File.WriteAllText(file, "damaged");
        Assert.Throws<InvalidDataException>(() => store.GetDeviceId());
        Assert.AreEqual("damaged", File.ReadAllText(file));
    }

    // 从绑定的 CLI 配置改为手动授权时，只持久化加密的密钥，重启后不能沿用旧的 CLI 身份。
    [TestMethod]
    [DataRow("")]
    [DataRow("temporary-example-token")]
    public void ManualAccess_RoundTripUsesOnlyEncryptedLocalCredentials(string token)
    {
        // 仅使用虚构值，在隔离目录验证密文落盘、重启和临时令牌的传递。
        var store = new SettingsStore(FilePath);
        const string id = "sample-access-id", secret = "sample-access-secret";
        var cli = Oss with { UseAliyunCli = true, CliProfile = new("sample", true) };
        store.Save(cli.WithOssAccess(id, secret, token));
        string text = File.ReadAllText(FilePath);
        foreach (var value in new[] { id, secret, token }.Where(v => v.Length != 0))
            Assert.IsFalse(text.Contains(value));
        var loaded = store.Load();
        Assert.IsNotNull(loaded);
        Assert.IsFalse(loaded.UseAliyunCli);
        Assert.IsNull(loaded.CliProfile);
        var access = OssAccess.Open(loaded).GetCredentials();
        Assert.AreEqual(id, access.AccessKeyId);
        Assert.AreEqual(secret, access.AccessKeySecret);
        Assert.AreEqual(token, access.SecurityToken ?? "");
    }

    [TestMethod]
    public void ManualAccess_BindsToLocationAndRejectsDamagedData()
    {
        // 密文不能跨位置复用，损坏时也不能回退到其他身份。
        var saved = Oss.WithOssAccess("sample", "secret", "");
        foreach (var changed in new[] { saved with { Bucket = "other" }, saved with { Prefix = "other" },
            saved with { Endpoint = "https://oss-cn-other.aliyuncs.com" } })
        {
            Assert.Throws<InvalidDataException>(() => OssAccess.Open(changed));
            Assert.Throws<ArgumentException>(() => changed.WithOssAccess("", "", "", saved));
        }
        Assert.IsNotNull((saved with { UseAliyunCli = true }).Validate());
        Assert.IsNotNull((saved with { Kind = StorageKind.Https, Bucket = "" }).Validate());
        Assert.Throws<ArgumentException>(() => (Oss with { Kind = StorageKind.Https }).WithOssAccess("a", "b", ""));
        saved.ProtectedOssAccess![0] ^= 1;
        Assert.Throws<InvalidDataException>(() => OssAccess.Open(saved));
    }

    [TestMethod]
    public void ManualAccess_PreservesOrReplacesTheWholeSet()
    {
        var original = Oss.WithOssAccess("first", "original", "temporary");
        var keep = Oss.WithOssAccess("", "", "", original);
        Assert.AreEqual("temporary", OssAccess.Open(keep).GetCredentials().SecurityToken);
        Assert.Throws<ArgumentException>(() => Oss.WithOssAccess("", "", ""));
        Assert.Throws<ArgumentException>(() => Oss.WithOssAccess("second", "", "", original));
        Assert.Throws<ArgumentException>(() => Oss.WithOssAccess(" ", "new-secret", "", original));
        Assert.Throws<ArgumentException>(() => Oss.WithOssAccess("", "", "token", original));
        var replacement = Oss.WithOssAccess("second", "changed", "", original);
        var access = OssAccess.Open(replacement).GetCredentials();
        Assert.AreEqual("second", access.AccessKeyId);
        Assert.IsTrue(string.IsNullOrEmpty(access.SecurityToken));
    }

    [TestMethod]
    public void Load_MissingOrDamagedSettings_NeverInventsAnEndpoint()
    {
        var store = new SettingsStore(FilePath);
        Assert.IsNull(store.Load());
        Assert.IsFalse(File.Exists(FilePath));
        foreach (string text in new[] { "{", "{}", "null", """{"Endpoint":"https://local.test"}""", """{"Kind":"Oss","Endpoint":"https://local.test"}""" })
        {
            File.WriteAllText(FilePath, text);
            Assert.IsNull(store.Load());
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("  ")]
    [DataRow("http://demo.test")]
    [DataRow("https://user:password@demo.test")]
    [DataRow("https://demo.test/path?token=test")]
    [DataRow("https://demo.test/#private")]
    public void Save_UnsafeEndpoint_PreservesPreviousSettings(string endpoint)
    {
        var good = new StorageSettings(StorageKind.Https, "https://demo.test/api");
        var store = new SettingsStore(FilePath);
        store.Save(good);
        Assert.ThrowsExactly<ArgumentException>(() => store.Save(good with { Endpoint = endpoint }));
        Assert.AreEqual(good.Endpoint, store.Load()?.Endpoint);
    }

    [TestMethod]
    [DataRow("https://oss.test", "abc", "")]
    [DataRow("https://oss-cn-example.aliyuncs.com:8443", "abc", "")]
    [DataRow("https://oss-cn-example.aliyuncs.com", "", "")]
    [DataRow("https://oss-cn-example.aliyuncs.com/path", "abc", "")]
    [DataRow("https://oss-cn-example.aliyuncs.com", "A_bad_bucket", "")]
    [DataRow("https://oss-cn-example.aliyuncs.com", "abc", "../danger")]
    [DataRow("https://oss-cn-example.aliyuncs.com", "abc", "/root")]
    public void Validate_BadOssLocation_IsRejected(string endpoint, string bucket, string prefix)
    {
        Assert.IsNotNull(new StorageSettings(StorageKind.Oss, endpoint, bucket, prefix).Validate());
    }

    [TestMethod]
    public void Load_LegacyEndpoint_PreservesProjectMappingWhileBlockingTransfers()
    {
        // 升级时原有的手动配对码不能因地域校验升级而丢失。
        var binding = new ProjectBinding(Guid.NewGuid(), temp.FullName, false);
        var prior = new StorageSettings(StorageKind.Oss, "https://oss.test", "abc") { Projects = [binding] };
        File.WriteAllText(FilePath, System.Text.Json.JsonSerializer.Serialize(prior));
        var loaded = new SettingsStore(FilePath).Load();
        Assert.IsNotNull(loaded);
        Assert.AreEqual(binding, Assert.ContainsSingle(loaded.Projects));
        Assert.IsNotNull(loaded.Validate());
    }

    // 旧版仅有 CLI 开关时应保留原始项目映射，要求重新选择配置才能保存或传输。
    [TestMethod]
    public void Load_UnboundCli_PreservesMappingButRequiresExplicitChoice()
    {
        var binding = new ProjectBinding(Guid.NewGuid(), temp.FullName, false);
        var previous = Oss with { Projects = [binding], UseAliyunCli = true };
        string original = System.Text.Json.JsonSerializer.Serialize(previous, new System.Text.Json.JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
        File.WriteAllText(FilePath, original);
        var store = new SettingsStore(FilePath);
        var loaded = store.Load();
        Assert.IsNotNull(loaded);
        Assert.IsTrue(loaded.UseAliyunCli);
        Assert.IsNull(loaded.CliProfile);
        Assert.AreEqual(binding, Assert.ContainsSingle(loaded.Projects));
        Assert.IsNotNull(loaded.Validate());
        Assert.Throws<ArgumentException>(() => store.Save(loaded));
        Assert.AreEqual(original, File.ReadAllText(FilePath));
    }

    // 两个来源均须精确保存配置名和来源，重启后不能依赖用户当前的默认账号。
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Save_OssAndLocalMapping_SurviveRestart(bool isolated)
    {
        var binding = new ProjectBinding(Guid.NewGuid(), temp.FullName, false);
        var settings = new StorageSettings(StorageKind.Oss, "https://oss-cn-example-internal.aliyuncs.com", "abc", "sync/one")
        {
            Projects = [binding], UseAliyunCli = true, CliProfile = new("sample account", isolated)
        };
        Assert.AreEqual("cn-example", StorageSettings.OssRegion(new Uri(settings.Endpoint)));
        new SettingsStore(FilePath).Save(settings);
        var loaded = new SettingsStore(FilePath).Load();
        Assert.IsNotNull(loaded);
        Assert.AreEqual(StorageKind.Oss, loaded.Kind);
        Assert.IsTrue(loaded.UseAliyunCli);
        Assert.AreEqual(settings.CliProfile, loaded.CliProfile);
        Assert.IsNotNull((loaded with { UseAliyunCli = false }).Validate());
        Assert.AreEqual(settings.Endpoint, loaded.Endpoint);
        Assert.AreEqual(settings.Bucket, loaded.Bucket);
        Assert.AreEqual(settings.Prefix, loaded.Prefix);
        Assert.AreEqual(binding, Assert.ContainsSingle(loaded.Projects));
    }

    // 映射冲突应在写入前拒绝，避免同一会话在本机出现两个归属项目。
    [TestMethod]
    public void Validate_DuplicateProjectOrFolder_IsRejected()
    {
        var binding = new ProjectBinding(Guid.NewGuid(), temp.FullName, false);
        var settings = new StorageSettings(StorageKind.Https, "https://demo.test");
        Assert.IsNotNull((settings with { Projects = [binding, binding with { Folder = Path.Combine(temp.FullName, "other") }] }).Validate());
        Assert.IsNotNull((settings with { Projects = [binding, binding with { Key = Guid.NewGuid() }] }).Validate());
    }

    public void Dispose() => temp.Delete(recursive: true);
}
