using NexusSSH.Core.Backend;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

/// <summary>Ob sich Passwörter speichern lassen: was der Kern dazu sagt, und was der Dialog daraus macht.</summary>
[Collection(LanguageCollection.Name)]
public sealed class SecretsTests
{
    private static readonly ServerProfile Profile = new("p1", "web01", "10.0.1.10", 22, "ubuntu", "", []);

    public SecretsTests() => L.Init(AppLanguage.English);

    private static CoreBackend Backend(FakeTransport transport, string? told = null)
    {
        transport.Responses["profiles.list"] = told is null
            ? """{"ok":true,"profiles":[]}"""
            : $$"""{"ok":true,"profiles":[],"secrets_persistent":{{told}}}""";
        return new CoreBackend(transport);
    }

    private static ConnectionPrompt.Secret Question(Action<SecretAnswer?> answer, bool canSave = true)
        => new(SecretKind.Password, "ubuntu", "10.0.1.10", null, null, null, [new SecretField("", false)], canSave, 1, answer);

    [Fact]
    public void A_core_that_says_nothing_keeps_passwords_as_on_windows()
    {
        using var backend = Backend(new FakeTransport());

        Assert.True(backend.SecretsPersistent);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void What_the_core_reported_before_anyone_listened_comes_with_the_profiles(string told, bool expected)
    {
        using var backend = Backend(new FakeTransport(), told);

        Assert.Equal(expected, backend.SecretsPersistent);
    }

    [Fact]
    public void A_report_changes_it_and_an_older_answer_does_not_change_it_back()
    {
        var transport = new FakeTransport();
        using var backend = Backend(transport, "false");
        var changes = 0;
        backend.SecretsPersistentChanged += () => changes++;

        transport.Raise("""{"event":"secrets.persistent","persistent":true}""");
        Assert.True(backend.SecretsPersistent);

        // Die Liste wurde gelesen, bevor der Kern es meldete.
        transport.Raise("""{"event":"profiles.changed"}""");
        Assert.True(backend.SecretsPersistent);

        transport.Raise("""{"event":"secrets.persistent","persistent":true}""");
        Assert.Equal(1, changes);
        transport.Raise("""{"event":"secrets.persistent","persistent":false}""");
        Assert.False(backend.SecretsPersistent);
        Assert.Equal(2, changes);

        // Eine Meldung, die nichts sagt, ändert nichts.
        transport.Raise("""{"event":"secrets.persistent"}""");
        Assert.False(backend.SecretsPersistent);
    }

    [Fact]
    public void A_password_that_could_not_be_removed_is_reported_in_the_users_language()
    {
        var transport = new FakeTransport();
        using var backend = Backend(transport);
        string? warning = null;
        backend.Warning += text => warning = text;

        transport.Raise("""{"event":"core.warning","code":"secret_not_removed","message":"the keyring is locked"}""");

        Assert.Equal("The saved password could not be removed. (the keyring is locked)", warning);
    }

    [Fact]
    public void Where_passwords_are_kept_the_question_offers_to_save()
    {
        var backend = new ScriptedBackend(Profile);
        var prompts = new FakePrompts { Secret = new SecretAnswer(["geheim"], Save: true) };
        var shell = TestShell.Create(backend, prompts);
        shell.OpenSession(Profile);
        SecretAnswer? answered = null;

        backend.Last.Ask(Question(answer => answered = answer));

        Assert.True(shell.SecretsPersistent);
        Assert.Null(shell.SecretsNotKept);
        Assert.Null(Assert.IsType<ConnectionPrompt.Secret>(Assert.Single(prompts.Asked)).NotKept);
        Assert.True(answered!.Save);
    }

    [Fact]
    public void Where_they_are_not_the_box_is_off_with_its_reason_and_nothing_is_saved()
    {
        var backend = new ScriptedBackend(Profile);
        var prompts = new FakePrompts { Secret = new SecretAnswer(["geheim"], Save: true) };
        var shell = TestShell.Create(backend, prompts);
        shell.OpenSession(Profile);
        var changed = new List<string?>();
        shell.PropertyChanged += (_, change) => changed.Add(change.PropertyName);

        backend.Report(secretsPersistent: false);

        Assert.False(shell.SecretsPersistent);
        Assert.Equal(L.Get("SecretsNotKept"), shell.SecretsNotKept);
        Assert.Contains(nameof(shell.SecretsPersistent), changed);
        Assert.Contains(nameof(shell.SecretsNotKept), changed);

        SecretAnswer? answered = null;
        backend.Last.Ask(Question(answer => answered = answer));

        var asked = Assert.IsType<ConnectionPrompt.Secret>(Assert.Single(prompts.Asked));
        Assert.True(asked.CanSave, "das Kästchen ist da – abgeschaltet, nicht verschwunden");
        Assert.Equal(shell.SecretsNotKept, asked.NotKept);
        Assert.Equal(["geheim"], answered!.Values);
        Assert.False(answered.Save, "auch wenn der Dialog etwas anderes sagt");

        // Abgebrochen bleibt abgebrochen, und wo es kein Kästchen gibt, braucht es keinen Grund.
        prompts.Secret = null;
        backend.Last.Ask(Question(answer => answered = answer));
        Assert.Null(answered);
        backend.Last.Ask(Question(_ => { }, canSave: false));
        Assert.Null(Assert.IsType<ConnectionPrompt.Secret>(prompts.Asked[^1]).NotKept);

        // Der Schlüsselbund ist entsperrt: Ab jetzt lässt sich wieder speichern.
        backend.Report(secretsPersistent: true);
        prompts.Secret = new SecretAnswer(["geheim"], Save: true);
        backend.Last.Ask(Question(answer => answered = answer));
        Assert.Null(Assert.IsType<ConnectionPrompt.Secret>(prompts.Asked[^1]).NotKept);
        Assert.True(answered!.Save);
    }
}
