using Avalonia.Data.Converters;
using Avalonia.Media;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>
/// Was die Startseite umrechnet. Was im Quadrat einer Kachel steht, entscheidet <see cref="TileMarks.Face"/> wie unter Windows; die
/// Symbole von Windows gibt es hier nicht – an ihrer Stelle steht der Anfangsbuchstabe. Namen und Adressen können aus einer fremden
/// Datei stammen (<c>~/.ssh/config</c>, Export) und stehen nur gesäubert da.
/// </summary>
public static class HomeLooks
{
    private static (TileFace Kind, string Text) Face(ServerProfile profile)
        => TileMarks.Face(profile.Mark, profile.System, profile.GroupMark, profile.Name, profile.IsLocal);

    /// <summary>Die Buchstaben im Quadrat: das eigene Zeichen, sonst der Anfangsbuchstabe; leer bei Logo und Terminal.</summary>
    public static string TileLetters(ServerProfile profile) => Face(profile) switch
    {
        (TileFace.Letters, var letters) => letters,
        (TileFace.Symbol, _) => TileMarks.Initial(profile.Name),
        _ => string.Empty,
    };

    public static FuncValueConverter<ServerProfile?, string> TileText { get; } = new(profile => profile is null ? string.Empty : TileLetters(profile));

    public static FuncValueConverter<ServerProfile?, bool> ShowsLetters { get; } = new(profile => profile is not null && TileLetters(profile).Length > 0);

    public static FuncValueConverter<ServerProfile?, bool> ShowsSystem { get; } = new(profile => profile is not null && Face(profile).Kind == TileFace.System);

    public static FuncValueConverter<ServerProfile?, bool> ShowsTerminal { get; } = new(profile => profile is not null && Face(profile).Kind == TileFace.Terminal);

    /// <summary>Das Logo des Betriebssystems; jedes Element bekommt eine eigene Geometrie.</summary>
    public static FuncValueConverter<string?, Geometry?> SystemIcon { get; } = new(system
        => ServerSystems.Find(system) is not null && ServerSystemIcons.Find(system) is { } path ? Geometry.Parse(path) : null);

    public static FuncValueConverter<string?, string?> SystemName { get; } = new(system => ServerSystems.Find(system)?.Name);

    /// <summary>Die Zeile unter dem Namen: Benutzer@Host, bei einem lokalen Terminal dieser Rechner.</summary>
    public static FuncValueConverter<ServerProfile?, string> Subtitle { get; } = new(profile
        => profile is null ? string.Empty : profile.IsLocal ? L.Get("TileThisPc") : Format.Visible(profile.Address));

    /// <summary>Adresse und Schlagworte, wie sie als Hinweis an der Kachel stehen.</summary>
    public static FuncValueConverter<ServerProfile?, string> Summary { get; } = new(profile
        => profile is null ? string.Empty : Format.VisibleText(Format.ProfileSummary(profile.Address, profile.Tags)));

    /// <summary>Was eine Sprachausgabe an einer Kachel liest: Name und Adresse.</summary>
    public static FuncValueConverter<ServerProfile?, string> TileName { get; } = new(profile
        => profile is null ? string.Empty : $"{Format.Visible(profile.Name)}, {(profile.IsLocal ? L.Get("TileThisPc") : Format.Visible(profile.Address))}");

    /// <summary>Ein Knopf, der in jeder Kachel steht, heißt nach ihr: Mit Tab erreicht, liest eine Sprachausgabe nur ihn.</summary>
    public static FuncValueConverter<string?, string> MoreName { get; } = new(name => $"{L.Get("MoreActions")}: {Format.Visible(name ?? string.Empty)}");

    public static FuncValueConverter<string?, string> GroupToggleName { get; } = new(name => $"{L.Get("GroupCollapse")}: {Format.Visible(name ?? string.Empty)}");

    public static FuncValueConverter<string?, string> GroupOpenName { get; } = new(name => $"{L.Get("GroupOpen")}: {Format.Visible(name ?? string.Empty)}");

    public static FuncValueConverter<string?, string> GroupLetters { get; } = new(mark => TileMarks.Letters(mark));

    public static FuncValueConverter<string?, bool> HasGroupLetters { get; } = new(mark => TileMarks.Letters(mark).Length > 0);

    public static FuncValueConverter<DateTimeOffset?, string> LastSeen { get; } = new(Format.LastSeen);

    public static FuncValueConverter<ProfileGroup?, string> GroupSummary { get; } = new(group => group?.Summary ?? string.Empty);
}
