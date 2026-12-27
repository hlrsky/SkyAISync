using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Resources;
using System.Windows;

namespace SkyAISync;

internal static class UiText
{
    internal static readonly ResourceManager Strings = new("SkyAISync.Strings", typeof(UiText).Assembly);
    private static CultureInfo culture = CultureInfo.GetCultureInfo("zh-CN");
    public static bool Chinese => culture.TwoLetterISOLanguageName == "zh";

    public static string Get(string key, params object[] args)
    {
        var text = Strings.GetString(key, culture) ?? throw new MissingManifestResourceException(key);
        return args.Length == 0 ? text : string.Format(culture, text, args);
    }

    // 首次使用跟随系统，之后优先读取本机选择。语言设置独立于存储，首次配置页也能切换。
    public static void Initialize(string file)
    {
        string language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        try
        {
            string? saved = File.Exists(file) ? File.ReadAllText(file).Trim() : null;
            if (saved is "zh" or "en") language = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 配置不可读时沿用系统语言，不中断客户端启动。
        }
        Apply(language == "zh");
    }

    public static bool Toggle(string file)
    {
        Apply(!Chinese);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, culture.TwoLetterISOLanguageName);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Apply(bool chinese)
    {
        culture = CultureInfo.GetCultureInfo(chinese ? "zh-CN" : "en");
        // 更新动态资源而不重建窗口，保留尚未提交的地址和项目选择。
        foreach (DictionaryEntry entry in Strings.GetResourceSet(culture, true, true)!)
            Application.Current.Resources[$"Ui.{entry.Key}"] = entry.Value;
    }
}
