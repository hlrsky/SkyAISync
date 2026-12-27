using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32;

namespace SkyAISync.Tests;

[TestClass]
public sealed class StartupTests
{
    // 使用随机隔离的测试键，绝不读写 Windows 实际的登录启动列表。
    private readonly string testKey = $@"Software\SkyAISync.Tests.{Guid.NewGuid():N}";
    private const string Exe = @"C:\测试 目录\SkyAISync.exe";

    [TestCleanup]
    public void Cleanup() => Registry.CurrentUser.DeleteSubKey(testKey, throwOnMissingSubKey: false);

    [TestMethod]
    public void Startup_Toggle_QuotesPathAndIsIdempotent()
    {
        var entry = new StartupRegistration(Exe, testKey);
        Assert.AreEqual(false, entry.Read());
        Assert.IsTrue(entry.Set(true));
        Assert.IsTrue(entry.Set(true));
        using var run = Registry.CurrentUser.OpenSubKey(testKey)!;
        Assert.AreEqual($"\"{Exe}\" --tray", run.GetValue("SkyAISync"));
        Assert.AreEqual(true, entry.Read());
        Assert.IsTrue(entry.Set(false));
        Assert.IsTrue(entry.Set(false));
        Assert.IsNull(run.GetValue("SkyAISync"));
    }

    [TestMethod]
    public void Startup_OtherInstallation_IsPreserved()
    {
        var entry = new StartupRegistration(Exe, testKey);
        using var run = Registry.CurrentUser.CreateSubKey(testKey);
        const string other = @"D:\Other\SkyAISync.exe --tray";
        run.SetValue("SkyAISync", other);
        Assert.IsNull(entry.Read());
        Assert.IsFalse(entry.Set(false));
        Assert.IsFalse(entry.Set(true));
        Assert.AreEqual(other, run.GetValue("SkyAISync"));
    }

    [TestMethod]
    public void Startup_OnlyExplicitTrayLaunch_IsHidden()
    {
        Assert.IsTrue(StartupRegistration.TrayOnly(["--tray"]));
        Assert.IsFalse(StartupRegistration.TrayOnly([]));
        Assert.IsFalse(StartupRegistration.TrayOnly(["--tray", "other"]));
        Assert.IsFalse(StartupRegistration.TrayOnly(["tray"]));
    }
}
