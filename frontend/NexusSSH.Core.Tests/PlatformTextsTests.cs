using System.Text.RegularExpressions;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Texte je System: Unter Windows gilt das Wörterbuch der Sprache, unter Linux daraus alles, was nicht eigens für Linux
/// geschrieben ist. Das System nennt der Test (<see cref="L.Init(AppLanguage, SystemKind)"/>), beide Zweige laufen also auf jedem Rechner.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed partial class PlatformTextsTests : IDisposable
{
    // Was Windows nennt oder etwas, das es nur dort gibt. „Explorador“ ist im Spanischen auch der Dateibrowser der App.
    [GeneratedRegex(@"Windows|\bExplorers?\b|l['’]Explorateur|al Explorador|el Explorador,|del Explorador\b|WebView2|Microsoft|Task-Manager|Task Manager|Anmeldeinformation|Credential|Registry|PowerShell|VcXsrv|Xming|X410|WinMerge|Beyond Compare|MobaXterm|PuTTY|WinSCP|mRemoteNG|Royal TS|SecureCRT|X[Ss]hell|Pageant|Notepad|\.exe\b|\.cmd\b|[A-Z]:\\")]
    private static partial Regex OfWindows();

    /// <summary>
    /// Texte, die Windows nennen und unter Linux so bleiben – mit dem Grund. Ein neuer Text dieser Art braucht eine
    /// Fassung für Linux oder einen Platz in dieser Liste.
    /// </summary>
    private static readonly Dictionary<string, string> StayOnLinux = new()
    {
        ["ThemeImportHint"] = "Windows Terminal ist der Name des Programms, dessen Dateien gelesen werden",
        ["SftpLinkDeniedWindows"] = "meint den Server, nicht diesen Rechner",
        ["UiZoomHint"] = "die eigene Skalierung gibt es unter Linux nicht; die Einstellung fehlt dort",
        ["LogCopiedFiles"] = "Dateien in der Zwischenablage sind virtuelle Dateien wie beim Ziehen hinaus; die gibt es unter Linux nicht",
        ["LogDropTooLong"] = "Ziehen hinaus gibt es unter Linux nicht",
        ["TerminalNeedsWebView"] = "die Laufzeit des Terminals unter Windows; unter Linux ist es eine andere",
        ["TerminalGetWebView"] = "wie TerminalNeedsWebView",
        ["SettingMonitorBarHint"] = "vergleicht das Aussehen mit MobaXterm; niemand muss es haben",
        ["CmdImportSessions"] = "Import aus PuTTY und WinSCP (Registry) gibt es unter Linux nicht; der Befehl fehlt dort",
        ["SessionFileEmpty"] = "Import aus Dateien gibt es auch unter Linux: ForeignFiles liest alle genannten Formate auf jedem System",
        ["IntroImportSessions"] = "wie CmdImportSessions; der Knopf fehlt dort",
        ["KeyConvertToPpk"] = "umgewandelt wird im Kern auf jedem System; PuTTY, für das es ist, gibt es auch unter Linux",
    };

    public PlatformTextsTests() => L.Init(AppLanguage.English);

    public void Dispose() => L.Init(AppLanguage.English);

    private static ConnectionPrompt.HostKey Certificate() => new("h", 21, HostKeyWording.Certificate, "SHA256:x", false, null, null, _ => { }, null);

    [Fact]
    public void Linux_has_its_own_version_of_the_same_texts_in_every_language()
    {
        foreach (var language in L.Languages)
        {
            var linux = L.LinuxTexts(language);
            Assert.Equal(L.LinuxTexts(AppLanguage.German).Keys.Order(), linux.Keys.Order());
            foreach (var (key, text) in linux)
            {
                var windows = L.Texts(language)[key];
                Assert.False(string.IsNullOrWhiteSpace(text));
                Assert.True(text != windows, $"{language}, {key}: steht schon so im Wörterbuch");
                Assert.Equal(Regex.Matches(windows, @"\{\d+\}").Select(match => match.Value).Order(), Regex.Matches(text, @"\{\d+\}").Select(match => match.Value).Order());
            }
        }
    }

    [Fact]
    public void Every_text_that_names_windows_has_a_version_for_linux_or_a_reason_to_stay()
    {
        foreach (var language in L.Languages)
        {
            var named = L.Texts(language).Where(pair => OfWindows().IsMatch(pair.Value)).Select(pair => pair.Key);
            Assert.Empty(named.Except(L.LinuxTexts(language).Keys).Except(StayOnLinux.Keys));

            Assert.All(L.LinuxTexts(language), pair => Assert.DoesNotMatch(OfWindows(), pair.Value));
        }

        Assert.Empty(StayOnLinux.Keys.Intersect(L.LinuxTexts(AppLanguage.German).Keys));
        Assert.All(StayOnLinux.Keys, key => Assert.Matches(OfWindows(), L.German[key]));
    }

    [Fact]
    public void On_windows_no_text_comes_from_the_version_for_linux()
    {
        foreach (var language in L.Languages)
        {
            L.Init(language, SystemKind.Windows);
            Assert.All(L.Texts(language), pair => Assert.Equal(pair.Value, L.Get(pair.Key)));
        }
    }

    [Fact]
    public void On_linux_every_text_is_its_own_version_or_the_one_of_the_language()
    {
        foreach (var language in L.Languages)
        {
            L.Init(language, SystemKind.Linux);
            Assert.All(L.Texts(language), pair => Assert.Equal(L.LinuxTexts(language).GetValueOrDefault(pair.Key, pair.Value), L.Get(pair.Key)));
        }

        Assert.Equal("NoSuchKey", L.Get("NoSuchKey"));
    }

    [Fact]
    public void Without_a_system_named_the_running_one_counts()
    {
        foreach (var named in (SystemKind[])[SystemKind.Windows, SystemKind.Linux])
        {
            L.Init(AppLanguage.English, named);
            Assert.Equal(named, L.Platform);

            L.Init(AppLanguage.English);
            Assert.Equal(OperatingSystem.IsWindows() ? SystemKind.Windows : SystemKind.Linux, L.Platform);
        }
    }

    [Theory]
    [InlineData(AppLanguage.German, "Wie Windows", "Windows kennt das Zertifikat dieses Servers nicht – es ist selbst signiert, abgelaufen oder für einen anderen Namen ausgestellt. Vergleiche den Fingerabdruck mit dem, den dir der Betreiber nennt.")]
    [InlineData(AppLanguage.English, "Windows default", "Windows does not know this server's certificate – it is self-signed, expired or issued for another name. Compare the fingerprint with the one its operator gives you.")]
    [InlineData(AppLanguage.French, "Couleur de Windows", "Windows ne connaît pas le certificat de ce serveur – il est auto-signé, expiré ou émis pour un autre nom. Comparez l'empreinte avec celle que vous donne son exploitant.")]
    [InlineData(AppLanguage.Spanish, "Predeterminado de Windows", "Windows no conoce el certificado de este servidor: está autofirmado, ha caducado o se emitió para otro nombre. Compara la huella digital con la que te dé su operador.")]
    public void Windows_keeps_its_texts_word_for_word(AppLanguage language, string accent, string certificate)
    {
        L.Init(language, SystemKind.Windows);

        Assert.Equal(accent, AccentColors.All[0].Name);
        Assert.Equal(certificate, HostKeyWording.Intro(Certificate()));
    }

    [Theory]
    [InlineData(AppLanguage.German, "Wie das System", "Dieser Rechner kennt das Zertifikat")]
    [InlineData(AppLanguage.English, "System default", "This computer does not know")]
    [InlineData(AppLanguage.French, "Couleur du système", "Cet ordinateur ne connaît pas")]
    [InlineData(AppLanguage.Spanish, "Predeterminado del sistema", "Este equipo no conoce")]
    public void The_texts_of_linux_reach_whoever_asks_for_one(AppLanguage language, string accent, string certificate)
    {
        L.Init(language, SystemKind.Linux);

        Assert.Equal(accent, AccentColors.All[0].Name);
        Assert.StartsWith(certificate, HostKeyWording.Intro(Certificate()), StringComparison.Ordinal);
    }

    /// <summary>Wie im Kern (<c>transfers.rs</c>, <c>local_mode</c>): Unter Unix gehen beim Hochladen die Rechte mit.</summary>
    [Theory]
    [InlineData(AppLanguage.German, "beim Hochladen und von Server zu Server auch ihre Rechte (beim Herunterladen nicht)")]
    [InlineData(AppLanguage.English, "when uploading and from server to server also their permissions (not when downloading)")]
    [InlineData(AppLanguage.French, "lors d'un envoi et de serveur à serveur aussi leurs droits (pas lors d'un téléchargement)")]
    [InlineData(AppLanguage.Spanish, "al subir y de servidor a servidor también sus permisos (no al descargar)")]
    public void On_linux_permissions_go_along_when_uploading(AppLanguage language, string expected)
    {
        L.Init(language, SystemKind.Linux);

        Assert.Contains(expected, L.Get("SettingTransferPreserveHint"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AppLanguage.German)]
    [InlineData(AppLanguage.English)]
    [InlineData(AppLanguage.French)]
    [InlineData(AppLanguage.Spanish)]
    public void On_linux_the_x_server_is_the_one_of_this_computer(AppLanguage language)
    {
        L.Init(language, SystemKind.Linux);

        Assert.Contains("XWayland", L.Get("ProfileForwardX11Hint"), StringComparison.Ordinal);
        Assert.Contains("$DISPLAY", L.Get("SettingX11DisplayHint"), StringComparison.Ordinal);

        L.Init(language, SystemKind.Windows);
        Assert.Contains("VcXsrv", L.Get("ProfileForwardX11Hint"), StringComparison.Ordinal);
        Assert.Contains("VcXsrv, Xming, MobaXterm", L.Get("SettingX11DisplayHint"), StringComparison.Ordinal);
    }

    /// <summary>Aus PuTTY und WinSCP (Registry) übernimmt die App unter Linux nichts – also verspricht sie es beim ersten Start nicht.</summary>
    [Theory]
    [InlineData(AppLanguage.German)]
    [InlineData(AppLanguage.English)]
    [InlineData(AppLanguage.French)]
    [InlineData(AppLanguage.Spanish)]
    public void On_linux_servers_come_from_the_ssh_config_and_from_files_only(AppLanguage language)
    {
        L.Init(language, SystemKind.Linux);
        foreach (var text in (string[])[L.Get("IntroStepAddText"), L.Get("ImportTooltip")])
        {
            Assert.Contains("~/.ssh/config", text, StringComparison.Ordinal);
            Assert.DoesNotMatch("PuTTY|WinSCP|MobaXterm", text);
        }

        L.Init(language, SystemKind.Windows);
        Assert.Matches("PuTTY, WinSCP (oder|or|ou|o) MobaXterm", L.Get("IntroStepAddText"));
        Assert.Matches("PuTTY, WinSCP (und|and|et|y) MobaXterm", L.Get("ImportTooltip"));
    }

    [Fact]
    public void The_help_on_linux_promises_nothing_that_only_windows_has()
    {
        L.Init(AppLanguage.English, SystemKind.Windows);
        Assert.Contains(HelpContent.Topics([]), topic => topic.Text.Contains("from the list into Explorer", StringComparison.Ordinal));
        Assert.Contains(L.Get("NewsUpdateWait"), HelpContent.WhatsNew());

        foreach (var language in L.Languages)
        {
            L.Init(language, SystemKind.Linux);
            Assert.All(HelpContent.Topics([]), topic => Assert.DoesNotMatch(OfWindows(), topic.Text));
            Assert.NotEmpty(HelpContent.WhatsNew());
            Assert.DoesNotContain(L.Get("NewsUpdateWait"), HelpContent.WhatsNew());
            Assert.All(HelpContent.WhatsNew(), news => Assert.DoesNotMatch(OfWindows(), news));
            Assert.IsType<List<string>>(HelpContent.WhatsNew());
        }
    }
}
