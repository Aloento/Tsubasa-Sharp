using System.Reflection;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void Catalog_HasExactKeyParityAndNonEmptyValues()
    {
        var zh = LocalizationCatalog.ChineseSimplified;
        var en = LocalizationCatalog.English;

        Assert.True(zh.Count > 150, $"Expected a complete dictionary, got {zh.Count} keys.");
        Assert.Equal(zh.Keys.OrderBy(k => k, StringComparer.Ordinal), en.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach ((string key, string value) in zh)
            Assert.False(string.IsNullOrWhiteSpace(value), $"Chinese value missing for {key}");
        foreach ((string key, string value) in en)
            Assert.False(string.IsNullOrWhiteSpace(value), $"English value missing for {key}");
    }

    [Fact]
    public void LocKeys_ConstantsMatchCatalogExactly()
    {
        string[] constants = typeof(LocKeys)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(constants, LocalizationCatalog.ChineseSimplified.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(constants, LocalizationCatalog.English.Keys.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Fact]
    public void Values_DifferForTranslatedUiStrings_ButBrandIsShared()
    {
        Assert.NotEqual(LocalizationCatalog.ChineseSimplified[LocKeys.NavDashboard], LocalizationCatalog.English[LocKeys.NavDashboard]);
        Assert.NotEqual(LocalizationCatalog.ChineseSimplified[LocKeys.DashboardStart], LocalizationCatalog.English[LocKeys.DashboardStart]);
        Assert.Equal("TSUBASA-SHARP", LocalizationCatalog.English[LocKeys.AppBrand]);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.AppBrand], LocalizationCatalog.English[LocKeys.AppBrand]);
    }

    [Fact]
    public void FormatPlaceholders_MatchBetweenLanguages()
    {
        // Placeholder-bearing strings must carry the same numbered holes in both languages.
        foreach ((string key, string chinese) in LocalizationCatalog.ChineseSimplified)
        {
            int[] zh = NumberedHoles(chinese);
            int[] en = NumberedHoles(LocalizationCatalog.English[key]);
            Assert.Equal(zh, en);
        }
    }

    private static int[] NumberedHoles(string text)
    {
        var found = new List<int>();
        for (int i = 0; i < text.Length - 1; i++)
        {
            if (text[i] != '{') continue;
            int j = i + 1;
            int n = 0;
            bool any = false;
            while (j < text.Length && char.IsAsciiDigit(text[j]))
            {
                n = n * 10 + (text[j] - '0');
                j++;
                any = true;
            }
            if (any && j < text.Length && text[j] == '}')
                found.Add(n);
        }
        found.Sort();
        return found.ToArray();
    }

    [Fact]
    public void NewService_DefaultsToChineseSimplified()
    {
        var loc = new LocalizationService();
        Assert.Equal("zh-Hans", loc.CurrentLanguage);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.NavDashboard], loc[LocKeys.NavDashboard]);
        Assert.Equal("简体中文", LocalizationService.Locales.Single(l => l.Code == "zh-Hans").NativeName);
        Assert.Equal("English", LocalizationService.Locales.Single(l => l.Code == "en-US").NativeName);
    }

    [Fact]
    public void SetLanguage_SwitchesImmediatelyAndNotifiesBindings()
    {
        var loc = new LocalizationService();
        var changed = new List<string>();
        loc.LanguageChanged += (_, _) => changed.Add(loc.CurrentLanguage);
        var propertyNames = new List<string?>();
        loc.PropertyChanged += (_, e) => propertyNames.Add(e.PropertyName);

        Assert.True(loc.SetLanguage("en-US"));

        Assert.Equal("en-US", loc.CurrentLanguage);
        Assert.Equal(LocalizationCatalog.English[LocKeys.NavDashboard], loc[LocKeys.NavDashboard]);
        Assert.Equal(["en-US"], changed);
        Assert.Contains("Item[]", propertyNames);
        Assert.Contains(string.Empty, propertyNames);
    }

    [Fact]
    public void SetLanguage_UnsupportedCodesAreIgnored()
    {
        var loc = TestData.Loc("en-US");
        int events = 0;
        loc.LanguageChanged += (_, _) => events++;

        Assert.False(loc.SetLanguage("fr-FR"));
        Assert.Equal("en-US", loc.CurrentLanguage);
        Assert.Equal(0, events);
    }

    [Theory]
    [InlineData("zh-hans", "zh-Hans")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh", "zh-Hans")]
    [InlineData(" en-us ", "en-US")]
    [InlineData("EN", "en-US")]
    public void TryNormalizeLanguage_AcceptsAliases(string input, string expected)
    {
        Assert.True(LocalizationService.TryNormalizeLanguage(input, out string normalized));
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void MissingKey_FallsBackToKeyInsteadOfThrowing()
    {
        var loc = new LocalizationService();
        Assert.Equal("no.such.key", loc["no.such.key"]);
    }

    [Fact]
    public void Format_UsesInvariantCultureHoles()
    {
        var loc = TestData.Loc("en-US");
        string text = loc.Format(LocKeys.LogsCount, 3, 7);
        Assert.Contains("3", text);
        Assert.Contains("7", text);
        Assert.DoesNotContain("{", text);
    }
}
