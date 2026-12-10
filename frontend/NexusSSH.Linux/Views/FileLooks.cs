using Avalonia.Data.Converters;
using Avalonia.Media;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Views;

/// <summary>Wie die Dateilisten ihre Zeilen zeigen. Namen und alles andere vom Server nur gesäubert (<see cref="Format.Visible"/>).</summary>
internal static class FileLooks
{
    private static readonly Geometry FolderShape = Geometry.Parse("M1,3 H6 L7.5,4.5 H15 V13 H1 Z");
    private static readonly Geometry FileShape = Geometry.Parse("M3,1 H9.5 L13,4.5 V15 H3 Z M9.5,1 V4.5 H13");
    private static readonly Geometry LinkShape = Geometry.Parse("M3,1 H13 V15 H3 Z M6,11 L10.5,6.5 M7,6.5 H10.5 V10");
    private static readonly Geometry SpecialShape = Geometry.Parse("M3,1 H13 V15 H3 Z M6,5 H10 M6,8 H10 M6,11 H10");

    /// <summary>Ordner, Datei, Verweis oder etwas, das sich nicht öffnen lässt (Pipe, Gerät, Verweis ins Leere).</summary>
    public static FuncValueConverter<RemoteEntry?, Geometry?> RemoteIcon { get; } = new(entry => entry switch
    {
        null => null,
        { IsLink: true } => LinkShape,
        { IsSpecial: true } => SpecialShape,
        { IsDirectory: true } => FolderShape,
        _ => FileShape,
    });

    public static FuncValueConverter<LocalEntry?, Geometry?> LocalIcon { get; } = new(entry => entry is { IsDirectory: true } ? FolderShape : entry is null ? null : FileShape);

    /// <summary>Der Name, dahinter das Ziel eines Verweises – beides Text des Servers.</summary>
    public static FuncValueConverter<RemoteEntry?, string> RemoteName { get; } = new(entry => entry is null ? string.Empty
        : entry.LinkText is { Length: > 0 } link ? $"{entry.DisplayName}  {Format.Visible(link)}" : entry.DisplayName);

    public static FuncValueConverter<RemoteEntry?, string> Size { get; } = new(entry => entry is null ? string.Empty : Format.FileSize(entry.Size, entry.IsDirectory));

    public static FuncValueConverter<RemoteEntry?, string> Modified { get; } = new(entry => entry is null ? string.Empty : Format.DateAndTime(entry.Modified));

    public static FuncValueConverter<RemoteEntry?, string> Mode { get; } = new(entry => entry is null ? string.Empty : Format.ModeText(entry.Permissions, entry.IsDirectory, entry.IsLink));

    public static FuncValueConverter<string?, string> Visible { get; } = new(text => Format.Visible(text ?? string.Empty));

    private static readonly Geometry Closed = Geometry.Parse("M4,2 L8,6 L4,10");
    private static readonly Geometry Opened = Geometry.Parse("M2,4 L6,8 L10,4");

    /// <summary>Der Pfeil einer Zeile des Baums: zu (nach rechts) oder offen (nach unten).</summary>
    public static FuncValueConverter<bool, Geometry> TreeArrow { get; } = new(expanded => expanded ? Opened : Closed);

    /// <summary>Wie weit eine Zeile des Baums eingerückt ist: 14 Punkte je Ebene.</summary>
    public static FuncValueConverter<int, Avalonia.Thickness> TreeIndent { get; } = new(depth => new Avalonia.Thickness(Math.Max(0, depth) * 14, 0, 0, 0));

    public static FuncValueConverter<DateTimeOffset, string> Clock { get; } = new(Format.ClockTime);

    public static FuncValueConverter<DateTimeOffset, string> DateTime { get; } = new(Format.DateAndTime);

    public static FuncValueConverter<int, string> Duration { get; } = new(Format.Duration);

    /// <summary>Die Überschrift einer Spalte.</summary>
    public static string TitleOf(FileColumn column) => column switch
    {
        FileColumn.Size => L.Get("ColumnSize"),
        FileColumn.Modified => L.Get("ColumnModified"),
        FileColumn.Permissions => L.Get("ColumnPermissions"),
        FileColumn.Owner => L.Get("ColumnOwner"),
        FileColumn.Group => L.Get("ColumnGroup"),
        FileColumn.Type => L.Get("ColumnType"),
        _ => L.Get("ColumnName"),
    };
}
