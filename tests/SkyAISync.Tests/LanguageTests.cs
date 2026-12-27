using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SkyAISync.Tests;

[TestClass]
public sealed class LanguageTests
{
    [TestMethod]
    public void Resources_EnglishAndChinese_HaveMatchingKeysAndPlaceholders()
    {
        // 禁止回退到默认语言，避免遗漏的译文被中文资源静默补齐。
        var chinese = Read(CultureInfo.InvariantCulture);
        var english = Read(CultureInfo.GetCultureInfo("en"));
        Assert.IsNotEmpty(chinese);
        CollectionAssert.AreEquivalent(chinese.Keys.ToArray(), english.Keys.ToArray());
        foreach (var (key, value) in english)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(value), key);
            Assert.IsFalse(Regex.IsMatch(value, @"\p{IsCJKUnifiedIdeographs}") && key != "ChangeLanguage", key);
            CollectionAssert.AreEquivalent(Arguments(chinese[key]), Arguments(value), key);
        }
    }

    private static Dictionary<string, string> Read(CultureInfo culture) =>
        UiText.Strings.GetResourceSet(culture, true, false)!.Cast<DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!);

    private static string[] Arguments(string value) =>
        Regex.Matches(value, @"\{\d+(?::[^}]*)?\}").Select(match => match.Value).ToArray();
}
