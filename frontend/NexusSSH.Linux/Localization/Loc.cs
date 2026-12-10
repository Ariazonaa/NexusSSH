using Avalonia.Markup.Xaml;
using NexusSSH.Core.Localization;

namespace NexusSSH.Linux.Localization;

/// <summary>
/// XAML-Markup-Extension für die Lokalisierung: <c>Text="{loc:Loc Key=Settings}"</c> liefert den übersetzten Text zum
/// Schlüssel. Aufgelöst wird beim Laden, die Sprache steht zu diesem Zeitpunkt fest (Wechsel per Neustart, wie unter
/// Windows).
/// </summary>
public sealed class Loc : MarkupExtension
{
    /// <summary>Schlüssel im Katalog (<see cref="L"/>).</summary>
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) => L.Get(Key);
}
