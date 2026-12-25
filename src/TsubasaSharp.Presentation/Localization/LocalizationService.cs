using System.ComponentModel;
using System.Globalization;

namespace TsubasaSharp.Presentation.Localization;

/// <summary>One selectable UI language, shown with its endonym.</summary>
public sealed record LocaleOption(string Code, string NativeName);

/// <summary>
/// UI-agnostic localization service. View models keep keys and resolve them at read time, so
/// changing the language refreshes every visible string without restarting the session.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public const string ChineseSimplified = "zh-Hans";
    public const string English = "en-US";
    public const string DefaultLanguage = ChineseSimplified;

    /// <summary>Process-wide instance used by the XAML shell; tests should create their own.</summary>
    public static LocalizationService Shared { get; } = new();

    public static IReadOnlyList<LocaleOption> Locales { get; } =
    [
        new(ChineseSimplified, "简体中文"),
        new(English, "English"),
    ];

    private string _currentLanguage = DefaultLanguage;

    public event EventHandler? LanguageChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string CurrentLanguage => _currentLanguage;

    public IReadOnlyDictionary<string, string> CurrentTable => LocalizationCatalog.For(_currentLanguage);

    /// <summary>Resolves a key, falling back to the default language and finally to the key itself.</summary>
    public string this[string key] => Get(key);

    public string Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (CurrentTable.TryGetValue(key, out string? value))
            return value;
        return LocalizationCatalog.ChineseSimplified.TryGetValue(key, out string? fallback) ? fallback : key;
    }

    public string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.InvariantCulture, Get(key), args);

    /// <summary>Accepts canonical codes and a few common aliases. Returns the canonical code on success.</summary>
    public static bool TryNormalizeLanguage(string? code, out string normalized)
    {
        string? candidate = code?.Trim().ToLowerInvariant();
        switch (candidate)
        {
            case "zh-hans":
            case "zh-cn":
            case "zh":
                normalized = ChineseSimplified;
                return true;
            case "en-us":
            case "en":
                normalized = English;
                return true;
            default:
                normalized = DefaultLanguage;
                return false;
        }
    }

    /// <summary>Switches the language immediately. Returns false and changes nothing for an unsupported code.</summary>
    public bool SetLanguage(string? code)
    {
        if (!TryNormalizeLanguage(code, out string normalized))
            return false;
        if (string.Equals(normalized, _currentLanguage, StringComparison.Ordinal))
            return true;

        _currentLanguage = normalized;
        LanguageChanged?.Invoke(this, EventArgs.Empty);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        return true;
    }
}
