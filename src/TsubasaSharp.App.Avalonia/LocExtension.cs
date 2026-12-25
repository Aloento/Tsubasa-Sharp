using Avalonia.Data;
using Avalonia.Markup.Xaml;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.App.Avalonia;

/// <summary>Resolves a localization key in XAML and follows runtime language switches.</summary>
public sealed class LocExtension : MarkupExtension
{
    public LocExtension(string key) => Key = key;

    public string Key { get; }

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding
        {
            Source = LocalizationService.Shared,
            Path = $"[{Key}]",
            Mode = BindingMode.OneWay,
        };
}
