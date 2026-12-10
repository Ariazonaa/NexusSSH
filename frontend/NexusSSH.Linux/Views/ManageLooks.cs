using Avalonia.Data.Converters;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Was die Seiten der Verwaltung (Tunnel, Schlüssel, bekannte Server, Identitäten, Abgleiche, Übersicht, Snippets) umrechnen – dieselben
/// Sätze wie unter Windows (<c>Ui.Key…</c>, <c>Ui.Tunnel…</c>). Namen und Kommentare stammen aus Dateien, aus einem Export oder vom
/// Server und stehen nur gesäubert da (<see cref="Format.Visible"/>). Ein Knopf, der in jeder Zeile steht, heißt nach ihr: Mit Tab
/// erreicht, liest eine Sprachausgabe nur ihn.
/// </summary>
public static class ManageLooks
{
    private static string Shown(string? text) => Format.Visible(text ?? string.Empty);

    /// <summary>Server, Art und Strecke eines Tunnels – und ob er für das ganze Netz offen ist.</summary>
    public static FuncValueConverter<TunnelRow?, string> TunnelLine { get; } = new(row => row is null ? string.Empty
        : row.IsOpen ? $"{row.Server} · {row.KindText} · {Shown(row.Route)} · {L.Get("TunnelOpenBadge")}"
        : $"{row.Server} · {row.KindText} · {Shown(row.Route)}");

    public static FuncValueConverter<string?, string> TunnelSwitchName { get; } = new(name => L.Get("TunnelSwitch", Shown(name)));

    public static FuncValueConverter<string?, string> MoreName { get; } = new(name => $"{L.Get("MoreActions")}: {Shown(name)}");

    public static FuncValueConverter<string?, string> ForgetHostName { get; } = new(host => $"{L.Get("ForgetHost")}: {Shown(host)}");

    public static FuncValueConverter<KnownHost?, string> KnownHostTitle { get; } = new(host => host is null ? string.Empty
        : host.IsAuthority ? L.Get("AuthorityFor", Shown(host.Name)) : Shown(host.Name));

    public static FuncValueConverter<KnownHost?, string> KnownHostKey { get; } = new(host => host is null ? string.Empty : $"{Shown(host.Algorithm)} {Shown(host.Fingerprint)}");

    /// <summary>Wie das Format einer Schlüsseldatei heißt.</summary>
    public static string FormatName(KeyFormat format) => format switch
    {
        KeyFormat.Ppk => "PuTTY (.ppk)",
        KeyFormat.Pem => "PEM",
        _ => "OpenSSH",
    };

    /// <summary>Art, Format und ob eine Passphrase den Schlüssel schützt.</summary>
    public static FuncValueConverter<KeyFile?, string> KeySummary { get; } = new(key => key is null ? string.Empty
        : $"{(key.Kind.Length > 0 ? Shown(key.Kind) : L.Get("KeyKindUnknown"))}  ·  {FormatName(key.Format)}  ·  {(key.IsEncrypted ? L.Get("KeyWithPassphrase") : L.Get("KeyWithoutPassphrase"))}");

    /// <summary>Kommentar eines Schlüssels und wer ihn benutzt; leer, wenn es beides nicht gibt.</summary>
    public static FuncValueConverter<KeyFile?, string> KeyNote { get; } = new(key => key is null ? string.Empty
        : string.Join("  ·  ", new[] { Shown(key.Comment), key.UsedBy.Length > 0 ? L.Get("KeyUsedBy", Shown(key.UsedBy)) : string.Empty }.Where(part => part.Length > 0)));

    public static FuncValueConverter<KeyFile?, bool> HasKeyNote { get; } = new(key => key is not null && (key.Comment.Length > 0 || key.UsedBy.Length > 0));

    public static string ConvertText(KeyFormat format) => format == KeyFormat.Ppk ? L.Get("KeyConvertToOpenSsh") : L.Get("KeyConvertToPpk");

    public static FuncValueConverter<KeyFormat, string> KeyConvertText { get; } = new(ConvertText);

    public static FuncValueConverter<KeyFile?, string> KeyConvertName { get; } = new(key => key is null ? string.Empty : $"{ConvertText(key.Format)}: {Shown(key.Name)}");

    public static FuncValueConverter<string?, string> KeyCopyName { get; } = new(name => $"{L.Get("KeyCopyPublic")}: {Shown(name)}");

    public static FuncValueConverter<string?, string> KeyPassphraseName { get; } = new(name => $"{L.Get("KeyChangePassphrase")}: {Shown(name)}");

    public static FuncValueConverter<string?, bool> HasText { get; } = new(text => !string.IsNullOrEmpty(text));

    public static FuncValueConverter<string?, string> EditName { get; } = new(name => $"{L.Get("Edit")}: {Shown(name)}");

    public static FuncValueConverter<string?, string> DeleteName { get; } = new(name => $"{L.Get("Delete")}: {Shown(name)}");

    public static FuncValueConverter<string?, string> RunSyncName { get; } = new(name => $"{L.Get("SyncRun")}: {Shown(name)}");

    public static FuncValueConverter<string?, string> RenameName { get; } = new(name => $"{L.Get("Rename")}: {Shown(name)}");

    /// <summary>
    /// Was in der Übersicht statt der Werte einer Sitzung steht, solange sie keine hat: aus „misst“, Zustand, „hat Werte“ und „liefert
    /// keine“, in dieser Reihenfolge.
    /// </summary>
    public static FuncMultiValueConverter<object?, string> OverviewNote { get; } = new(values
        => values.ToList() is [bool measurable, ConnectionState state, bool metrics, bool unavailable]
            ? ShellViewModel.OverviewNote(measurable, state, metrics, unavailable)
            : string.Empty);

    /// <summary>
    /// Eine Zeile der Übersicht für eine Sprachausgabe: Name und Adresse. Die Werte stehen darin nicht – sie ändern sich alle paar
    /// Sekunden, und mit jedem Namen läse Orca die Zeile neu vor.
    /// </summary>
    public static FuncValueConverter<SessionViewModel?, string> OverviewName { get; } = new(session
        => session is null ? string.Empty : $"{Shown(session.Title)}, {Shown(session.Profile.Address)}");

    /// <summary>Die erste Zeile eines Befehls – darunter steht er in der Spalte der Snippets.</summary>
    public static FuncValueConverter<string?, string> FirstLine { get; } = new(text => Shown((text ?? string.Empty).Split('\n', 2)[0].TrimEnd('\r')));

    public static FuncValueConverter<string?, string> SnippetEditName { get; } = new(name => L.Get("SnippetEdit", Shown(name)));

    public static FuncValueConverter<int, string> Count { get; } = new(count => count.ToString(L.Culture));

    /// <summary>Ein Befehl in einem Ordner steht eingerückt unter dessen Überschrift.</summary>
    public static FuncValueConverter<string?, Avalonia.Thickness> SnippetIndent { get; } = new(folder => new(string.IsNullOrEmpty(folder) ? 0 : 19, 0, 0, 0));

    /// <summary>Der Pfeil einer Überschrift: nach rechts, wenn ihr Ordner zu ist.</summary>
    public static FuncValueConverter<bool, Avalonia.Media.ITransform?> CollapseTurn { get; } = new(collapsed => collapsed ? new Avalonia.Media.RotateTransform(-90) : null);

    /// <summary>Ohne verbundene Sitzung mit Shell sind die Snippets grau.</summary>
    public static FuncValueConverter<bool, double> SnippetsOpacity { get; } = new(runnable => runnable ? 1 : 0.45);
}
