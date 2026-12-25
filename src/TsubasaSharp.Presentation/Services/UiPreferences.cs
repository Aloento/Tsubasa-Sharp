using System.Security;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.Presentation;

public enum ThemePreference
{
    Light = 0,
    Dark = 1,
    System = 2,
}

/// <summary>Persisted tokens; the theme file keeps the historical Light/Dark/System spelling.</summary>
public static class ThemeTokens
{
    public static string ToToken(ThemePreference preference) => preference switch
    {
        ThemePreference.Dark => "Dark",
        ThemePreference.System => "System",
        _ => "Light",
    };

    public static bool TryParse(string? text, out ThemePreference preference)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "light": preference = ThemePreference.Light; return true;
            case "dark": preference = ThemePreference.Dark; return true;
            case "system": preference = ThemePreference.System; return true;
            default: preference = ThemePreference.Light; return false;
        }
    }

    public static ThemePreference ParseOrDefault(string? text) =>
        TryParse(text, out ThemePreference preference) ? preference : ThemePreference.Light;
}

public sealed record UiPreferences(string Language, ThemePreference Theme)
{
    public static UiPreferences Default { get; } = new(LocalizationService.DefaultLanguage, ThemePreference.Light);

    public bool IsSupportedLanguage => LocalizationService.TryNormalizeLanguage(Language, out _);
    public bool IsDefinedTheme => Enum.IsDefined(Theme);
}

public interface IUiPreferencesStore
{
    UiPreferences Load();
    void Save(UiPreferences preferences);
}

/// <summary>
/// Two tiny plain-text files under the user local app-data folder. A missing, oversized, or
/// unreadable file falls back to defaults instead of preventing the shell from opening.
/// </summary>
public sealed class FileUiPreferencesStore : IUiPreferencesStore
{
    private const int MaxPreferenceBytes = 256;

    public FileUiPreferencesStore(string themeFilePath, string languageFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(themeFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(languageFilePath);
        ThemeFilePath = Path.GetFullPath(themeFilePath);
        LanguageFilePath = Path.GetFullPath(languageFilePath);
    }

    public string ThemeFilePath { get; }
    public string LanguageFilePath { get; }

    public static FileUiPreferencesStore CreateDefault() => new(AppPaths.ThemeFile, AppPaths.LanguageFile);

    public UiPreferences Load()
    {
        ThemePreference theme = ThemeTokens.ParseOrDefault(ReadSmallText(ThemeFilePath));
        string language = LocalizationService.TryNormalizeLanguage(ReadSmallText(LanguageFilePath), out string normalized)
            ? normalized
            : LocalizationService.DefaultLanguage;
        return new UiPreferences(language, theme);
    }

    public void Save(UiPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        if (!LocalizationService.TryNormalizeLanguage(preferences.Language, out string language))
            throw new ArgumentException("Unsupported UI language.", nameof(preferences));
        if (!Enum.IsDefined(preferences.Theme))
            throw new ArgumentException("Unsupported theme preference.", nameof(preferences));

        EnsureDirectory(ThemeFilePath);
        EnsureDirectory(LanguageFilePath);
        File.WriteAllText(ThemeFilePath, ThemeTokens.ToToken(preferences.Theme));
        File.WriteAllText(LanguageFilePath, language);
    }

    private static void EnsureDirectory(string filePath)
    {
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
    }

    private static string? ReadSmallText(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length > MaxPreferenceBytes)
                return null;
            return File.ReadAllText(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
        {
            return null;
        }
    }
}
