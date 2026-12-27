using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SkyAISync.Tests;

[TestClass]
public sealed class ProjectBindingTests
{
    // 不论使用何种账号，本机路径和认证信息都不参与远端身份计算。
    [TestMethod]
    [DataRow("git@host.test:org/repo.git")]
    [DataRow("https://user:secret@HOST.test/org/repo")]
    [DataRow("ssh://git@host.test:22/org/repo.git")]
    [DataRow("https://host.test:443/org/repo.git/")]
    public void KeyFromRemote_EquivalentOrigins_ShareKey(string remote)
    {
        var key = ProjectBinding.KeyFromRemote("https://host.test/org/repo");
        Assert.IsNotNull(key);
        Assert.AreEqual(key, ProjectBinding.KeyFromRemote(remote));
    }

    [TestMethod]
    [DataRow("https://host.test/other/repo")]
    [DataRow("https://host.test/org/Repo")]
    [DataRow("ssh://git@host.test:2222/org/repo")]
    [DataRow("https://other.test/org/repo")]
    public void KeyFromRemote_DifferentRepos_DoNotCollide(string remote)
    {
        Assert.AreNotEqual(ProjectBinding.KeyFromRemote("https://host.test/org/repo"), ProjectBinding.KeyFromRemote(remote));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(@"C:\src\test")]
    [DataRow("../other")]
    [DataRow("file:///tmp/demo")]
    public void KeyFromRemote_NoNetworkOrigin_UsesManualBinding(string remote)
    {
        Assert.IsNull(ProjectBinding.KeyFromRemote(remote));
    }

    [TestMethod]
    public async Task DetectAsync_NonGitFolder_DoesNotAddFiles()
    {
        var temp = Directory.CreateTempSubdirectory("SkyProject-");
        try
        {
            Assert.IsNull(await ProjectBinding.DetectAsync(temp.FullName));
            Assert.IsEmpty(temp.GetFileSystemInfos());
        }
        finally { temp.Delete(); }
    }
}
