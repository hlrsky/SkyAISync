using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace SkyAISync;

// 安装程序和设置页共用当前用户的登录启动项，不要求管理员权限。
internal sealed class StartupRegistration(string executable, string key = @"Software\Microsoft\Windows\CurrentVersion\Run")
{
    private const string Name = "SkyAISync";
    internal const string TrayArgument = "--tray";
    private readonly string command = $"\"{executable}\" {TrayArgument}";

    internal static bool TrayOnly(string[] args) =>
        args.Length == 1 && string.Equals(args[0], TrayArgument, StringComparison.OrdinalIgnoreCase);

    // 读取失败或当前启动项属于另一个副本时返回未知，禁止误删用户手动配置的命令。
    internal bool? Read()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(key);
            var entry = run?.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (entry is null) return false;
            return string.Equals(entry as string, command, StringComparison.OrdinalIgnoreCase) ? true : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    internal bool Set(bool enabled)
    {
        if (Read() is not bool current) return false;
        if (current == enabled) return true;
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(key);
            if (enabled) run.SetValue(Name, command, RegistryValueKind.String);
            else run.DeleteValue(Name, throwOnMissingValue: false);
            return Read() == enabled;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }
}
