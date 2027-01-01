using System.Diagnostics;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SkyAISync.Tests;

[TestClass]
public sealed class AliyunLoginTests
{
    // 独立目录下的虚构配置，名称带空格以验证传给 CLI 时仍是单个参数。
    private static readonly AliyunProfile Selected = new("sample account", true);

    // 续期被拒应明确要求用户重新登录，普通网络错误不能误报过期或泄露命令输出。
    [TestMethod]
    public async Task RejectedRefresh_RequiresSignInWithoutExposingCliOutput()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AliyunLogin.ResolveAsync(Selected, start =>
        {
            if (start.ArgumentList[0] == "configure") return Task.FromResult(Profile(0));
            throw AliyunLogin.CommandFailed("OAuth: invalid_grant, refresh token expired; private-data"u8);
        }));
        Assert.AreNotEqual(UiText.Get("CliError"), error.Message);
        Assert.AreEqual(UiText.Get("CliSignInRequired"), error.Message);
        Assert.IsTrue(AliyunLogin.IsLoginError(error));
        Assert.DoesNotContain("private-data", error.Message);
        var network = AliyunLogin.CommandFailed("dial tcp: timeout; private-data"u8);
        Assert.AreEqual(UiText.Get("CliError"), network.Message);
        Assert.IsTrue(AliyunLogin.IsLoginError(network));
        Assert.IsFalse(AliyunLogin.IsLoginError(new InvalidDataException("private-data")));
    }

    // 根据过期时间和配置名模拟 CLI 输出的 UTF-8 字节，不读取真实账号。
    private static byte[] Profile(long expiry, string name = "sample account") => Encoding.UTF8.GetBytes($$"""
        {"name":"{{name}}","mode":"OAuth","access_key_id":"test","access_key_secret":"dummy","sts_token":"temporary","sts_expiration":{{expiry}}}
        """);

    // 从两份虚构配置中只列出唯一有效的 OAuth 项。两个目录的同名项须可区分，坏文件不能冒充默认账号。
    [TestMethod]
    public void Read_DisambiguatesSourcesAndRejectsUnsafeProfiles()
    {
        var temp = Directory.CreateTempSubdirectory("SkyProfiles-");
        try
        {
            string standard = Path.Combine(temp.FullName, "standard.json");
            string isolated = Path.Combine(temp.FullName, "isolated.json");
            File.WriteAllText(standard, """
                {"current":"unrelated","profiles":[
                  {"name":"unrelated","mode":"AK"},{"name":"sample account","mode":"OAuth"},
                  {"mode":"OAuth"},{"name":"--profile","mode":"OAuth"},
                  {"name":"duplicate","mode":"OAuth"},{"name":"duplicate","mode":"OAuth"}]}
                """);
            File.WriteAllText(isolated, """{"profiles":[{"name":"sample account","mode":"OAuth"}]}""");
            var first = Assert.ContainsSingle(AliyunProfile.Read(standard, false));
            var second = Assert.ContainsSingle(AliyunProfile.Read(isolated, true));
            Assert.AreEqual(new AliyunProfile(Selected.Name, false), first);
            Assert.AreEqual(Selected, second);
            Assert.AreNotEqual(first.ConfigFile, second.ConfigFile);
            // 单独的高代理项在解析 JSON 结构时合法，提取字符串时才会报错。
            foreach (string damaged in new[] { "{", """{"profiles":[{"name":"\uD800","mode":"OAuth"}]}""" })
            {
                File.WriteAllText(isolated, damaged);
                Assert.IsEmpty(AliyunProfile.Read(isolated, true));
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    // 检查每次模拟调用的独立参数，确保读取和续期使用同一个来源及名称。
    private static void AssertSelected(ProcessStartInfo start)
    {
        var args = start.ArgumentList;
        int name = args.IndexOf("--profile");
        int file = args.IndexOf("--config-path");
        Assert.IsTrue(name >= 2 && file >= 2);
        Assert.AreEqual(Selected.Name, args[name + 1]);
        Assert.AreEqual(Selected.ConfigFile, args[file + 1]);
        Assert.AreEqual(AliyunProfile.Home(Selected.Isolated), start.Environment["HOMEDRIVE"] + start.Environment["HOMEPATH"]);
        Assert.IsFalse(start.Environment.ContainsKey("ALIBABA_CLOUD_PROFILE"));
    }

    // 输入未过期的匹配凭据时只读取一次，并在返回凭据提供程序后清零原始输出。
    [TestMethod]
    public async Task ValidSession_DoesNotRequestRefreshAndClearsOutput()
    {
        var sample = Profile(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
        var provider = await AliyunLogin.ResolveAsync(Selected, start =>
        {
            AssertSelected(start);
            Assert.AreEqual("configure get", string.Join(" ", start.ArgumentList.Take(2)));
            return Task.FromResult(sample);
        });
        Assert.IsNotNull(provider);
        Assert.IsTrue(sample.All(b => b == 0));
    }

    // 输入过期凭据时只刷新一次，身份请求与前后两次读取不得跟随默认账号。
    [TestMethod]
    public async Task ExpiredSession_RefreshesOnceAndRereads()
    {
        var commands = new List<string>();
        await AliyunLogin.ResolveAsync(Selected, start =>
        {
            AssertSelected(start);
            commands.Add(string.Join(" ", start.ArgumentList.Take(2)));
            return Task.FromResult(Profile(commands.Count == 3 ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() : 0));
        });
        CollectionAssert.AreEqual(new[] { "configure get", "sts GetCallerIdentity", "configure get" }, commands);
    }

    // 初次或续期后若 CLI 返回另一个账号，即使临时凭据有效也须拒绝并清零。
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WrongProfile_NeverUsesAnotherAccount(bool afterRefresh)
    {
        var other = Profile(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), "other");
        int calls = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => AliyunLogin.ResolveAsync(Selected, _ =>
        {
            calls++;
            return Task.FromResult(afterRefresh && calls < 3 ? Profile(0) : other);
        }));
        Assert.AreEqual(afterRefresh ? 3 : 1, calls);
        Assert.IsTrue(other.All(b => b == 0));
    }

    // 传入错误模式、缺少配置名或缺少临时密钥的返回值，必须拒绝授权。
    [TestMethod]
    [DataRow("{\"name\":\"sample account\",\"mode\":\"AK\"}")]
    [DataRow("{\"mode\":\"OAuth\",\"access_key_id\":\"test\",\"access_key_secret\":\"dummy\",\"sts_token\":\"temporary\",\"sts_expiration\":4294967296}")]
    [DataRow("{\"name\":\"sample account\",\"mode\":\"OAuth\",\"sts_expiration\":4294967296}")]
    [DataRow("{\"name\":\"sample account\",\"mode\":\"OAuth\",\"sts_expiration\":0}")]
    public async Task InvalidSession_RefusesFallback(string data)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            AliyunLogin.ResolveAsync(Selected, _ => Task.FromResult(Encoding.UTF8.GetBytes(data))));
    }
}
