using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SkyAISync.Tests;

[TestClass]
public sealed class StorageTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("SkyStorage-");
    private string FilePath => Path.Combine(temp.FullName, "storage.json");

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

    [TestMethod]
    public void Save_OssAndLocalMapping_SurviveRestart()
    {
        var binding = new ProjectBinding(Guid.NewGuid(), temp.FullName, false);
        var settings = new StorageSettings(StorageKind.Oss, "https://oss-cn-example-internal.aliyuncs.com", "abc", "sync/one") { Projects = [binding], UseAliyunCli = true };
        Assert.AreEqual("cn-example", StorageSettings.OssRegion(new Uri(settings.Endpoint)));
        new SettingsStore(FilePath).Save(settings);
        var loaded = new SettingsStore(FilePath).Load();
        Assert.IsNotNull(loaded);
        Assert.AreEqual(StorageKind.Oss, loaded.Kind);
        Assert.IsTrue(loaded.UseAliyunCli);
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
