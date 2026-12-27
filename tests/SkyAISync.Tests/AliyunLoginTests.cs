using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SkyAISync.Tests;

[TestClass]
public sealed class AliyunLoginTests
{
    // 仅使用内存中的伪造配置，测试进程不依赖本机阿里云账号。
    private static byte[] Profile(long expiry) => Encoding.UTF8.GetBytes($$"""
        {"mode":"OAuth","access_key_id":"test","access_key_secret":"dummy","sts_token":"temporary","sts_expiration":{{expiry}}}
        """);

    [TestMethod]
    public async Task ValidSession_DoesNotRequestRefreshAndClearsOutput()
    {
        var sample = Profile(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
        var provider = await AliyunLogin.ResolveAsync(command =>
        {
            Assert.AreEqual("configure get", command);
            return Task.FromResult(sample);
        });
        Assert.IsNotNull(provider);
        Assert.IsTrue(sample.All(b => b == 0));
    }

    [TestMethod]
    public async Task ExpiredSession_RefreshesOnceAndRereads()
    {
        var commands = new List<string>();
        await AliyunLogin.ResolveAsync(command =>
        {
            commands.Add(command);
            return Task.FromResult(Profile(commands.Count == 3 ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() : 0));
        });
        CollectionAssert.AreEqual(new[] { "configure get", "sts GetCallerIdentity", "configure get" }, commands);
    }

    [TestMethod]
    [DataRow("{\"mode\":\"AK\"}")]
    [DataRow("{\"mode\":\"OAuth\",\"sts_expiration\":4294967296}")]
    [DataRow("{\"mode\":\"OAuth\",\"sts_expiration\":0}")]
    public async Task InvalidSession_RefusesFallback(string data)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            AliyunLogin.ResolveAsync(_ => Task.FromResult(Encoding.UTF8.GetBytes(data))));
    }
}
