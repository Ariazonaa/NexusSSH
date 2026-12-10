using System.Reflection;
using System.Text.RegularExpressions;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Einstellungen, die die Linux-Fassung verbirgt (<c>Views/NotBuilt.cs</c>), weil noch niemand auf sie hört: Hört jemand darauf, muss
/// ihre Zeile wieder erscheinen. Geprüft an den Quellen, mit den Namen, die es in Core wirklich gibt – wer eines dieser Ereignisse
/// abonniert oder einen dieser Wege ruft, nimmt den Schlüssel heraus. Zur Laufzeit prüft es <c>FilesTests</c> (Linux.Tests).
/// </summary>
public sealed class LinuxNotBuiltTests
{
    private static readonly string Linux = Path.Combine(AppContext.BaseDirectory, "Sources", "Linux");

    // Woran man erkennt, dass jemand auf eine Einstellung hört: Ereignisse und Methoden der Shell. Für Einstellungen, die noch versteckt
    // sind – zurzeit keine; kommt eine dazu, steht hier, woran man erkennt, dass sie wieder gezeigt werden muss.
    private static readonly Dictionary<string, string[]> Listeners = new(StringComparer.Ordinal);

    // Einstellungen, deren Zeile die Linux-Fassung zeigt, weil jemand darauf hört – und woran man das erkennt. Bearbeitet und verglichen
    // wird aus dem Dateibrowser: Doppelklick, Enter und „Bearbeiten“ auf eine Datei (OpenCommand meldet sie zum Bearbeiten), die Vergleiche;
    // Hinweise, Glocke und Töne hört das Fenster (MainWindow.Attend).
    private static readonly Dictionary<string, string[]> Heard = new(StringComparer.Ordinal)
    {
        ["EditorPath"] = ["EditRemoteFile", "OpenCommand", "FileOpened"],
        ["ComparePath"] = ["CompareAsync", "CompareWithLocalAsync", "CompareWithMarkedAsync", "MarkForCompare"],
        ["Notifications"] = ["AttentionRequested"],
        ["BellTaskbar"] = ["BellRang", "AttentionRequested"],
        ["BellSound"] = ["BellRang", "SoundRequested"],
        ["SoundsOnlyInBackground"] = ["SoundRequested"],
        ["SoundConnectFailed"] = ["SoundRequested"],
        ["SoundAuthFailed"] = ["SoundRequested"],
        ["SoundConnectionLost"] = ["SoundRequested"],
        ["SoundTransferFailed"] = ["SoundRequested"],
        ["SoundConnected"] = ["SoundRequested"],
        ["SoundTransferDone"] = ["SoundRequested"],
    };

    [Fact]
    public void A_setting_that_is_shown_is_one_linux_listens_to()
    {
        var (hidden, sources) = (HiddenKeys(), Sources());
        foreach (var (key, markers) in Heard)
        {
            Assert.DoesNotContain(key, hidden);
            Assert.All(markers, marker => Assert.Contains(sources, source => Regex.IsMatch(source.Text, $@"\b{marker}\b")));
        }
    }

    private static List<string> HiddenKeys()
    {
        var source = File.ReadAllText(Path.Combine(Linux, "Views", "NotBuilt.cs"));
        var found = Regex.Match(source, @"SettingKeys = new\(StringComparer\.Ordinal\)\s*\{(?<keys>.*?)\};", RegexOptions.Singleline);

        // Fände das Muster den Block nicht mehr, wäre die Liste leer und alles grün: Der Block selbst muss gefunden werden.
        Assert.True(found.Success, "SettingKeys in NotBuilt.cs nicht gefunden");
        return [.. Regex.Matches(found.Groups["keys"].Value, "\"([A-Za-z]+)\"").Select(match => match.Groups[1].Value)];
    }

    private static List<(string Name, string Text)> Sources()
        => [.. Directory.GetFiles(Linux, "*.cs", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) != "NotBuilt.cs")
            .Select(file => (Path.GetFileName(file), File.ReadAllText(file)))];

    [Fact]
    public void Every_hidden_setting_is_one_nothing_on_linux_listens_to()
    {
        var hidden = HiddenKeys();
        Assert.Equal(Listeners.Keys.Order(StringComparer.Ordinal), hidden.Order(StringComparer.Ordinal));

        var sources = Sources();
        foreach (var key in hidden)
        {
            foreach (var marker in Listeners[key])
            {
                Assert.DoesNotContain(sources, source => Regex.IsMatch(source.Text, $@"\b{marker}\b"));
            }
        }
    }

    // Ein Name, den es nicht gibt, prüfte nichts: Jedes Merkmal ist ein Mitglied der Shell oder des Dateibrowsers.
    [Fact]
    public void Every_marker_is_a_real_member()
    {
        const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var marker in Listeners.Values.Concat(Heard.Values).SelectMany(markers => markers).Distinct())
        {
            Assert.True(
                typeof(ShellViewModel).GetMember(marker, Members).Length > 0 || typeof(SftpBrowserViewModel).GetMember(marker, Members).Length > 0,
                marker);
        }
    }

    // Unter Linux gehen Dateien aus der App nur über „Herunterladen nach …“ in den Dateimanager: kein Merker auf allen Laufwerken, keine
    // virtuellen Dateien.
    [Fact]
    public void Linux_watches_no_drives_for_a_drop()
        => Assert.DoesNotContain(Sources(), source => Regex.IsMatch(source.Text, @"\b(DropLanding|NewDropLanding|VirtualFilesForDrop)\b"));
}
