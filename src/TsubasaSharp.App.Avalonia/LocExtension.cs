using System.Diagnostics.CodeAnalysis;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.App.Avalonia;

/// <summary>Resolves a localization key in XAML and follows runtime language switches.</summary>
public sealed class LocExtension : MarkupExtension
{
    public LocExtension(string key) => Key = key;

    public string Key { get; }

    // The key is only known when the markup extension is instantiated, so the shared
    // localization service is bound by its public indexer. Keep that indexer and its
    // change event when trimming; the binding itself needs no other reflected members.
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicEvents, typeof(LocalizationService))]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "LocalizationService's public indexer and change event are preserved by DynamicDependency; the binding targets only those members.")]
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding
        {
            Source = LocalizationService.Shared,
            Path = $"[{Key}]",
            Mode = BindingMode.OneWay,
        };
}
