using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

/// <summary>Was die Rückfrage zu einem geänderten Host-Schlüssel über den alten Eintrag sagt.</summary>
[Collection(LanguageCollection.Name)]
public sealed class HostKeyWordingTests
{
    public HostKeyWordingTests() => L.Init(AppLanguage.English);

    private static ConnectionPrompt.HostKey Changed(string? file, int? line, bool foreign)
        => new("h", 22, "ssh-ed25519", "SHA256:new", Changed: true, file, line, _ => { }, "SHA256:old", foreign);

    [Fact]
    public void An_entry_in_the_apps_own_list_will_be_replaced()
        => Assert.Equal(
            @"Previous entry: C:\x\known_hosts, line 4. That is the list NexusSSH keeps; “Accept the new key” replaces the entry.",
            HostKeyWording.ChangedHint(Changed(@"C:\x\known_hosts", 4, foreign: false)));

    [Fact]
    public void An_entry_in_the_users_file_stays_and_the_hint_names_the_line_to_remove()
    {
        var hint = HostKeyWording.ChangedHint(Changed(@"C:\Users\a\.ssh\known_hosts", 12, foreign: true));

        Assert.StartsWith(@"Previous entry: C:\Users\a\.ssh\known_hosts, line 12.", hint);
        Assert.Contains("NexusSSH never changes it", hint);
        Assert.Contains("remove line 12 there yourself", hint);
    }

    [Fact]
    public void Without_an_old_entry_there_is_nothing_to_say()
        => Assert.Equal(string.Empty, HostKeyWording.ChangedHint(Changed(null, null, foreign: false)));

    private static ConnectionPrompt.HostKey Unreadable(string file, string reason)
        => new("h", 22, "ssh-ed25519", "SHA256:new", Changed: true, file, null, _ => { }) { KnownHostsUnreadable = reason };

    [Fact]
    public void An_unreadable_known_hosts_says_which_file_and_why_instead_of_a_changed_key()
    {
        // Ein root-eigenes ~/.ssh/known_hosts nach `sudo ssh`: Die Warnung kommt bei jeder Verbindung – sie muss sagen,
        // warum, sonst lernt man, sie wegzuklicken.
        var prompt = Unreadable("/home/a/.ssh/known_hosts", "Permission denied (os error 13)");

        Assert.True(HostKeyWording.IsAlarming(prompt));
        Assert.Equal(
            "/home/a/.ssh/known_hosts could not be read (Permission denied (os error 13)). NexusSSH cannot check this server against it – it might hold a different key for the server, or a revocation.",
            HostKeyWording.Alarm(prompt));
        Assert.Equal("Host key cannot be checked", HostKeyWording.Title(prompt));
        Assert.Equal(L.Get("HostKeyUnreadableIntro"), HostKeyWording.Intro(prompt));
        Assert.Equal(L.Get("HostKeyTrust"), HostKeyWording.Accept(prompt));
        // Kein „bisheriger Eintrag, Zeile 0“: Es gibt keinen.
        Assert.Equal(string.Empty, HostKeyWording.Hint(prompt));
    }

    // „…weiß, warum er anders ist“ passt nicht, wenn nichts anders ist, sondern nichts geprüft: Vergleichen lässt er sich nur auf
    // anderem Weg.
    [Fact]
    public void The_box_to_tick_says_what_fits()
    {
        Assert.Equal(L.Get("HostKeyUnderstood"), HostKeyWording.Understood(Changed(@"C:\x\known_hosts", 4, foreign: false)));
        Assert.Equal("I have compared the fingerprint another way and trust the server without that check.", HostKeyWording.Understood(Unreadable("/home/a/.ssh/known_hosts", "denied")));
        Assert.NotEqual(L.Get("HostKeyUnderstood"), L.Get("HostKeyUnreadableUnderstood"));
    }

    [Fact]
    public void The_file_and_the_reason_appear_without_control_characters()
    {
        var alarm = HostKeyWording.Alarm(Unreadable("/tmp/x\u001b[31m\nfake", "bad\r\nreason\u202e"));

        Assert.DoesNotContain('\u001b', alarm);
        Assert.DoesNotContain('\n', alarm);
        Assert.DoesNotContain('\r', alarm);
        Assert.DoesNotContain('\u202e', alarm);
        Assert.Contains("fake", alarm);
    }

    [Theory]
    [InlineData(AppLanguage.German)]
    [InlineData(AppLanguage.English)]
    [InlineData(AppLanguage.French)]
    [InlineData(AppLanguage.Spanish)]
    public void Every_language_names_the_file_and_the_reason(AppLanguage language)
    {
        L.Init(language);
        try
        {
            var alarm = HostKeyWording.Alarm(Unreadable("C:\\Users\\a\\.ssh\\known_hosts", "Zugriff verweigert"));
            Assert.Contains("C:\\Users\\a\\.ssh\\known_hosts", alarm);
            Assert.Contains("Zugriff verweigert", alarm);
            Assert.NotEqual(L.Get("HostKeyChangedWarning"), alarm);
        }
        finally
        {
            L.Init(AppLanguage.English);
        }
    }

    [Fact]
    public void The_german_wording_names_the_same_things()
    {
        L.Init(AppLanguage.German);
        try
        {
            var hint = HostKeyWording.ChangedHint(Changed("known_hosts", 3, foreign: true));
            Assert.Contains("Zeile 3", hint);
            Assert.Contains("NexusSSH ändert sie nie", hint);
        }
        finally
        {
            L.Init(AppLanguage.English);
        }
    }
}
