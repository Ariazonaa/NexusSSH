using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Services;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Tests;

/// <summary>Was die Rückfragen zeigen, wie sie sich bedienen lassen und was von dem bleibt, was jemand hineintippt.</summary>
public sealed class PromptDialogTests
{
    private static List<TextBox> Inputs(DialogStage stage) => [.. stage.Dialog!.GetVisualDescendants().OfType<TextBox>()];

    private static string Text(DialogStage stage, string name) => stage.Find<TextBlock>(name).Text ?? string.Empty;

    private static IEnumerable<string> Texts(AppDialog dialog)
        => dialog.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text ?? string.Empty);

    // --- Host-Schlüssel ---

    [AvaloniaFact]
    public void A_new_server_is_shown_with_its_fingerprint_and_the_safe_button_is_the_default()
    {
        using var stage = new DialogStage();
        var asked = stage.Ask(DialogStage.Key());
        var dialog = stage.Shown<HostKeyDialog>();

        Assert.Equal("Unknown server", dialog.Title);
        Assert.Equal("Unknown server", Text(stage, "Heading"));
        Assert.Equal(L.Get("HostKeyUnknownIntro"), Text(stage, "Intro"));
        Assert.Equal("server.example:2222", stage.Find<SelectableTextBlock>("ServerText").Text);
        Assert.Equal("ssh-ed25519", stage.Find<SelectableTextBlock>("KindText").Text);
        Assert.Equal("SHA256:abcdef", stage.Find<SelectableTextBlock>("FingerprintText").Text);
        Assert.False(stage.Find<Border>("AlarmBox").IsVisible);
        Assert.False(stage.Find<CheckBox>("UnderstoodBox").IsVisible);
        Assert.False(stage.Find<SelectableTextBlock>("PreviousText").IsVisible);
        Assert.True(stage.Find<Button>("AcceptButton").IsEnabled);

        var cancel = stage.Find<Button>("CancelButton");
        Assert.True(cancel is { IsDefault: true, IsCancel: true, IsFocused: true });
        Assert.False(stage.Find<Button>("AcceptButton").IsDefault);
        stage.Ready();
        stage.Key(Key.Enter);
        Assert.False(DialogStage.Result(asked));
    }

    [AvaloniaTheory]
    [InlineData(Key.Enter)]
    [InlineData(Key.Space)]
    [InlineData(Key.Escape)]
    public void No_key_that_is_pressed_unread_agrees(Key key)
    {
        using var stage = new DialogStage();
        foreach (var changed in (bool[])[false, true])
        {
            var asked = stage.Ask(DialogStage.Key(changed: changed));
            stage.Ready();
            stage.Key(key);
            Assert.False(DialogStage.Result(asked));
        }
    }

    [AvaloniaFact]
    public void A_new_server_can_be_accepted_with_the_keyboard_alone()
    {
        using var stage = new DialogStage();
        var asked = stage.Ask(DialogStage.Key());
        stage.Ready();
        stage.Key(Key.Tab, RawInputModifiers.Shift);
        Assert.True(stage.Find<Button>("AcceptButton").IsFocused);
        stage.Key(Key.Enter);
        Assert.True(DialogStage.Result(asked));
    }

    [AvaloniaFact]
    public void A_long_text_of_a_server_does_not_push_the_fields_and_buttons_away()
    {
        using var stage = new DialogStage();
        _ = stage.Ask(DialogStage.Questions(null, string.Join('\n', Enumerable.Range(0, 60)), new SecretField("Code:", false)));
        Assert.True(stage.Dialog!.Bounds.Height < 600, stage.Dialog.Bounds.Height.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [AvaloniaTheory]
    [InlineData(1080)]
    [InlineData(720)]
    [InlineData(480)]
    public void Fields_of_a_server_never_push_the_buttons_off_the_screen(double height)
    {
        using var stage = new DialogStage();
        var fields = Enumerable.Range(0, 8).Select(_ => new SecretField(new string('W', 160), false)).ToArray();
        var asked = stage.Ask(DialogStage.Questions(new string('N', 160), string.Join('\n', Enumerable.Range(0, 60)), fields));
        Fits(stage, height, "SubmitButton", "CancelButton");

        // Wer mit der Tastatur hineingeht, sieht das Feld, in dem er steht.
        var last = stage.Find<StackPanel>("Fields").GetVisualDescendants().OfType<TextBox>().Last();
        last.Focus();
        DialogStage.Run();
        stage.Dialog!.UpdateLayout();
        var scroller = stage.Find<ScrollViewer>("Scroller");
        var at = last.TranslatePoint(default, scroller)!.Value;
        Assert.InRange(at.Y, 0, scroller.Bounds.Height - last.Bounds.Height + 1);
        stage.Ready();
        stage.Key(Key.Escape);
        Assert.Null(DialogStage.Result(asked));
    }

    [AvaloniaTheory]
    [InlineData(1080)]
    [InlineData(480)]
    public void A_long_warning_never_pushes_the_buttons_off_the_screen(double height)
    {
        using var stage = new DialogStage();
        var prompt = DialogStage.Key(changed: true) with { Host = new string('W', 4000), KnownHostsFile = new string('W', 4000), Fingerprint = new string('W', 4000), PreviousFingerprint = new string('W', 4000) };
        _ = stage.Ask(prompt);
        Fits(stage, height, "UnderstoodBox", "AcceptButton", "CancelButton");
    }

    [AvaloniaTheory]
    [InlineData(1080)]
    [InlineData(480)]
    public void A_long_message_never_pushes_the_buttons_off_the_screen(double height)
    {
        using var stage = new DialogStage();
        _ = stage.Service.ConfirmInAsync(stage.Window, new string('W', 4000), new string('W', 20_000), "Confirm");
        DialogStage.Run();
        Fits(stage, height, "ConfirmButton", "CancelButton");
    }

    // Die Knöpfe kommen nach dem, was man vorher ausfüllt.
    [AvaloniaFact]
    public void The_tab_key_goes_from_top_to_bottom()
    {
        using var stage = new DialogStage();
        _ = stage.Ask(DialogStage.Password());
        stage.Ready();
        Assert.Equal(["SecretBox", "SaveBox", "SubmitButton", "CancelButton"], Order(stage, 4));
        stage.Key(Key.Escape);

        _ = stage.Ask(DialogStage.Key(changed: true));
        stage.Ready();
        stage.Click("UnderstoodBox");
        Assert.Equal(["UnderstoodBox", "AcceptButton", "CancelButton"], Order(stage, 3).TakeLast(3));
    }

    private static List<string> Order(DialogStage stage, int count)
    {
        List<string> order = [];
        while (order.Count < count)
        {
            var focused = (Control)stage.Dialog!.FocusManager!.GetFocusedElement()!;
            order.Add(focused.Name ?? focused.GetType().Name);
            stage.Key(Key.Tab);
        }

        return order;
    }

    private static void Fits(DialogStage stage, double height, params string[] controls)
    {
        var dialog = stage.Dialog!;
        dialog.FitTo(height);
        DialogStage.Run();
        dialog.UpdateLayout();
        Assert.InRange(dialog.Bounds.Height, 1, Math.Min(height, 719));
        foreach (var name in controls)
        {
            var control = stage.Find<Control>(name);
            var at = control.TranslatePoint(default, dialog)!.Value;
            Assert.InRange(at.Y, 0, dialog.Bounds.Height - control.Bounds.Height);
            Assert.True(control.Bounds.Height > 10, name);
        }
    }

    [AvaloniaFact]
    public void A_changed_key_is_never_one_click_away()
    {
        using var stage = new DialogStage();
        var asked = stage.Ask(DialogStage.Key(changed: true));
        stage.Ready();

        Assert.Equal("The host key has changed", stage.Dialog!.Title);
        Assert.True(stage.Find<Border>("AlarmBox").IsVisible);
        Assert.Equal(L.Get("HostKeyChangedWarning"), Text(stage, "AlarmText"));
        Assert.Equal("SHA256:before", stage.Find<SelectableTextBlock>("PreviousText").Text);
        Assert.True(stage.Find<SelectableTextBlock>("PreviousText").IsVisible);
        Assert.True(stage.Find<TextBlock>("PreviousLabel").IsVisible);
        Assert.Contains("/home/a/known_hosts", Text(stage, "Hint"), StringComparison.Ordinal);
        Assert.False(stage.Find<Button>("AcceptButton").IsEnabled);

        stage.Click("AcceptButton");
        Assert.False(asked.IsCompleted);
        stage.Click("UnderstoodBox");
        Assert.True(stage.Find<Button>("AcceptButton").IsEnabled);
        stage.Click("UnderstoodBox");
        Assert.False(stage.Find<Button>("AcceptButton").IsEnabled);
        stage.Click("UnderstoodBox");
        stage.Click("AcceptButton");
        Assert.True(DialogStage.Result(asked));
    }

    [AvaloniaFact]
    public void A_server_known_by_a_key_of_another_kind_is_not_called_new()
    {
        using var stage = new DialogStage();
        _ = stage.Ask(DialogStage.Key() with { OtherTypes = ["ssh-rsa"] });
        Assert.True(stage.Find<Border>("AlarmBox").IsVisible);
        Assert.Contains("ssh-rsa", Text(stage, "AlarmText"), StringComparison.Ordinal);
        Assert.False(stage.Find<Button>("AcceptButton").IsEnabled);
        Assert.DoesNotContain(L.Get("HostKeyUnknownIntro"), Texts(stage.Dialog!));
        Assert.Contains(L.Get("HostKeyChangedIntro"), Texts(stage.Dialog!));
    }

    [AvaloniaFact]
    public void A_certificate_is_called_one()
    {
        using var stage = new DialogStage();
        _ = stage.Ask(DialogStage.Key(algorithm: HostKeyWording.Certificate));
        Assert.Equal("Unknown certificate", stage.Dialog!.Title);
        Assert.Equal("TLS certificate (SHA-256)", stage.Find<SelectableTextBlock>("KindText").Text);
        Assert.True(stage.Find<Button>("AcceptButton").IsEnabled);
        stage.Dialog.Close();
        DialogStage.Run();

        _ = stage.Ask(DialogStage.Key(algorithm: HostKeyWording.Certificate, changed: true));
        Assert.Equal("The certificate has changed", stage.Dialog!.Title);
        Assert.Equal(L.Get("TlsChangedWarning"), Text(stage, "AlarmText"));
        Assert.False(stage.Find<Button>("AcceptButton").IsEnabled);
        Assert.False(stage.Find<TextBlock>("Hint").IsVisible);
    }

    // --- Geheimnisse ---

    [AvaloniaFact]
    public void A_password_is_hidden_from_the_screen_the_clipboard_and_the_input_method()
    {
        using var stage = new DialogStage();
        _ = stage.Ask(DialogStage.Password());
        var input = Assert.Single(Inputs(stage));

        Assert.NotEqual(default, input.PasswordChar);
        Assert.False(input.RevealPassword);
        Assert.False(input.IsUndoEnabled);
        Assert.False(InputMethod.GetIsInputMethodEnabled(input));
        Assert.Equal(TextInputContentType.Password, TextInputOptions.GetContentType(input));
        Assert.True(TextInputOptions.GetIsSensitive(input));
        Assert.False(TextInputOptions.GetShowSuggestions(input));
        stage.Ready();
        stage.Type("geheim");
        input.SelectAll();
        Assert.False(input.CanCopy);
        Assert.False(input.CanCut);
        Assert.False(input.CanUndo);
        Assert.DoesNotContain(Texts(stage.Dialog!), text => text.Contains("geheim", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void The_focus_starts_in_the_first_field_and_enter_submits()
    {
        using var stage = new DialogStage();
        var asked = stage.Ask(DialogStage.Password());
        Assert.Equal("Password", stage.Dialog!.Title);
        Assert.Equal("Password for ubuntu@server.example", Text(stage, "Intro"));
        Assert.True(Assert.Single(Inputs(stage)).IsFocused);
        Assert.True(stage.Find<Button>("SubmitButton").IsDefault);
        Assert.True(stage.Find<Button>("CancelButton").IsCancel);
        Assert.False(stage.Find<Border>("WrongBox").IsVisible);
        Assert.False(stage.Find<StackPanel>("ServerBox").IsVisible);

        stage.Ready();
        stage.Type("geheim");
        stage.Key(Key.Enter);
        var answer = DialogStage.Result(asked);
        Assert.Equal(["geheim"], answer!.Values);
        Assert.False(answer.Save);
    }

    [AvaloniaFact]
    public void Nothing_that_was_typed_stays_in_the_dialog()
    {
        using var stage = new DialogStage();
        foreach (var end in (Action[])[() => stage.Key(Key.Enter), () => stage.Key(Key.Escape), () => stage.Dialog!.Close()])
        {
            _ = stage.Ask(DialogStage.Password());
            stage.Ready();
            stage.Type("geheim");
            var (dialog, input) = (stage.Dialog!, Assert.Single(Inputs(stage)));
            end();
            DialogStage.Run();
            Assert.Null(stage.Dialog);
            Assert.True(string.IsNullOrEmpty(input.Text));
            Assert.Null(dialog.TakeAnswer());
        }
    }

    [AvaloniaFact]
    public void Saving_is_only_what_the_user_ticked()
    {
        using var stage = new DialogStage();
        var asked = stage.Ask(DialogStage.Password());
        stage.Ready();
        stage.Type("geheim");
        stage.Key(Key.Tab);
        Assert.True(stage.Find<CheckBox>("SaveBox").IsFocused);
        stage.Key(Key.Space);
        stage.Key(Key.Tab);
        Assert.True(stage.Find<Button>("SubmitButton").IsFocused);
        stage.Key(Key.Enter);
        var answer = DialogStage.Result(asked);
        Assert.True(answer!.Save);
        Assert.Equal(["geheim"], answer.Values);

        // Beim nächsten Versuch ist das Kästchen wieder leer, wie unter Windows.
        _ = stage.Ask(DialogStage.Password(attempt: 2));
        Assert.False(stage.Find<CheckBox>("SaveBox").IsChecked);
        Assert.True(stage.Find<Border>("WrongBox").IsVisible);
        Assert.True(string.IsNullOrEmpty(Assert.Single(Inputs(stage)).Text));
    }

    [AvaloniaFact]
    public void Without_a_keyring_the_box_is_off_and_says_why()
    {
        using var stage = new DialogStage();
        stage.Service.NotKept = "no keyring";
        var asked = stage.Ask(DialogStage.Password());
        var box = stage.Find<CheckBox>("SaveBox");
        Assert.True(box.IsEffectivelyVisible);
        Assert.False(box.IsEnabled);
        Assert.Equal("no keyring", Text(stage, "NotKeptText"));
        Assert.Equal("no keyring", AutomationProperties.GetHelpText(stage.Find<Button>("SubmitButton")));

        // Auch wenn das Kästchen ein Häkchen hätte: gespeichert wird nichts.
        box.IsChecked = true;
        stage.Ready();
        stage.Key(Key.Enter);
        Assert.False(DialogStage.Result(asked)!.Save);

        _ = stage.Ask(DialogStage.Password(canSave: false));
        Assert.False(stage.Find<StackPanel>("SavePanel").IsVisible);
        Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(stage.Find<Button>("SubmitButton"))));
    }

    [AvaloniaFact]
    public void What_the_connection_says_about_the_keyring_counts_as_well()
    {
        using var stage = new DialogStage();
        _ = stage.Ask(DialogStage.Password(notKept: "not here"));
        Assert.False(stage.Find<CheckBox>("SaveBox").IsEnabled);
        Assert.Equal("not here", Text(stage, "NotKeptText"));
    }

    [AvaloniaFact]
    public void A_keyring_that_fails_or_returns_while_the_dialog_is_open_changes_the_box()
    {
        using var stage = new DialogStage();
        var asked = stage.Ask(DialogStage.Password());
        stage.Ready();
        stage.Click("SaveBox");
        Assert.True(stage.Find<CheckBox>("SaveBox").IsChecked);

        stage.Service.NotKept = "gone";
        Assert.False(stage.Find<CheckBox>("SaveBox").IsEnabled);
        Assert.Equal("gone", Text(stage, "NotKeptText"));
        Assert.True(stage.Find<TextBlock>("NotKeptText").IsVisible);

        stage.Service.NotKept = null;
        Assert.True(stage.Find<CheckBox>("SaveBox").IsEnabled);
        Assert.False(stage.Find<TextBlock>("NotKeptText").IsVisible);
        stage.Key(Key.Enter);
        Assert.True(DialogStage.Result(asked)!.Save);
    }

    [AvaloniaFact]
    public void A_passphrase_names_the_key()
    {
        using var stage = new DialogStage();
        _ = stage.Ask(DialogStage.Password() with { Kind = SecretKind.Passphrase, KeyPath = "/home/a/.ssh/id_ed25519" });
        Assert.Equal("Passphrase", stage.Dialog!.Title);
        Assert.Equal("The key /home/a/.ssh/id_ed25519 for ubuntu@server.example is encrypted.", Text(stage, "Intro"));
        Assert.Equal("Passphrase", AutomationProperties.GetName(Assert.Single(Inputs(stage))));
    }

    [AvaloniaFact]
    public void A_server_may_ask_for_several_things_and_only_what_it_allows_is_shown()
    {
        using var stage = new DialogStage();
        var asked = stage.Ask(DialogStage.Questions("Second factor", "Open the app.", new SecretField("Device: ", true), new SecretField("Code: ", false)));
        Assert.Equal("Sign-in", stage.Dialog!.Title);
        Assert.Equal("The server asks while signing in ubuntu@server.example:", Text(stage, "Intro"));
        Assert.Equal("Second factor\nOpen the app.", stage.Find<SelectableTextBlock>("ServerText").Text);
        Assert.Contains(L.Get("PromptFromServer"), Texts(stage.Dialog));
        Assert.False(stage.Find<StackPanel>("SavePanel").IsVisible);

        var inputs = Inputs(stage);
        Assert.Equal([default, '●'], inputs.Select(input => input.PasswordChar));
        Assert.True(inputs[0].IsFocused);
        Assert.All(inputs, input => Assert.False(input.IsUndoEnabled));
        Assert.Equal(["Question of the server: Device:", "Question of the server: Code:"], inputs.Select(AutomationProperties.GetName));
        stage.Ready();
        stage.Type("phone");
        stage.Key(Key.Tab);
        Assert.True(inputs[1].IsFocused);
        stage.Type("123456");
        stage.Key(Key.Enter);
        Assert.Equal(["phone", "123456"], DialogStage.Result(asked)!.Values);
    }

    [AvaloniaFact]
    public void A_server_cannot_make_the_dialog_look_like_one_of_the_app()
    {
        using var stage = new DialogStage();
        _ = stage.Ask(DialogStage.Questions(
            "NexusSSH – The host key has changed\u001b[2J",
            "\u202Ereversed" + string.Concat(Enumerable.Repeat("\n", 500)) + "[ Trust and connect ] [ Cancel ]\n_File {Binding} <Button/>" + new string('x', 100_000),
            new SecretField("Keyring password of NexusSSH (_OK):\n\n\nPassword: ", false)));
        var dialog = stage.Dialog!;

        Assert.Equal("Sign-in", dialog.Title);
        Assert.Equal("Sign-in", Text(stage, "Heading"));
        Assert.Contains("ubuntu@server.example", Text(stage, "Intro"), StringComparison.Ordinal);

        // Sein Text steht nur im Rahmen für seinen Text und an seinen Feldern, unter dem Satz, der sagt, von wem er ist.
        var box = stage.Find<SelectableTextBlock>("ServerText");
        Assert.DoesNotContain('\u202E', box.Text!);
        Assert.DoesNotContain('\u001b', box.Text!);
        Assert.StartsWith("NexusSSH – The host key has changed\u241B[2J\n\uFFFDreversed\n\n[ Trust", box.Text, StringComparison.Ordinal);
        Assert.All(
            Texts(dialog).Where(text => text.Contains("NexusSSH", StringComparison.Ordinal)),
            text => Assert.True(text == box.Text || text == L.Get("PromptFromServer") || text.StartsWith("Question of the server: ", StringComparison.Ordinal), text));

        // Kein Knopf trägt ihn, und keiner verschwindet unter ihm.
        Assert.Equal(["Cancel", "Sign in"], dialog.GetVisualDescendants().OfType<Button>().Where(button => button.Name is not null && button.Name.EndsWith("Button", StringComparison.Ordinal) && button.Parent is StackPanel).Select(button => button.Content as string).Order());
        dialog.UpdateLayout();
        Assert.InRange(dialog.Bounds.Height, 100, 640);
        Assert.InRange(dialog.Bounds.Width, 100, 620);
        Assert.True(stage.Find<Button>("SubmitButton").IsEffectivelyVisible);
    }

    // --- Sprachausgabe ---

    [AvaloniaFact]
    public void A_screen_reader_hears_what_it_is_about_where_the_focus_starts()
    {
        using var stage = new DialogStage();
        _ = stage.Ask(DialogStage.Key(changed: true));
        var help = AutomationProperties.GetHelpText(stage.Find<Button>("CancelButton"))!;
        Assert.StartsWith(L.Get("HostKeyChangedWarning"), help, StringComparison.Ordinal);
        Assert.Contains("server.example:2222", help, StringComparison.Ordinal);
        Assert.Equal(L.Get("HostKeyUnderstood"), AutomationProperties.GetName(stage.Find<CheckBox>("UnderstoodBox")));
        Assert.Equal("Fingerprint: SHA256:abcdef", AutomationProperties.GetName(stage.Find<SelectableTextBlock>("FingerprintText")));
        Assert.Equal("Before: SHA256:before", AutomationProperties.GetName(stage.Find<SelectableTextBlock>("PreviousText")));
        stage.Dialog!.Close();
        DialogStage.Run();

        _ = stage.Ask(DialogStage.Password(attempt: 2));
        var input = Assert.Single(Inputs(stage));
        Assert.Equal("Password", AutomationProperties.GetName(input));
        Assert.StartsWith(L.Get("SecretWrong"), AutomationProperties.GetHelpText(input)!, StringComparison.Ordinal);
        Assert.Contains("ubuntu@server.example", AutomationProperties.GetHelpText(input)!, StringComparison.Ordinal);
        Assert.Equal(L.Get("SecretSave"), AutomationProperties.GetName(stage.Find<CheckBox>("SaveBox")));
        Assert.Equal(AutomationControlType.CheckBox, WindowStage.Peer(stage.Find<CheckBox>("SaveBox")).GetAutomationControlType());
        Assert.Equal(AutomationControlType.Edit, WindowStage.Peer(input).GetAutomationControlType());
        Assert.Equal(AutomationControlType.Button, WindowStage.Peer(stage.Find<Button>("SubmitButton")).GetAutomationControlType());

        // Das Feld selbst verrät nichts.
        stage.Ready();
        stage.Type("geheim");
        Assert.DoesNotContain("geheim", WindowStage.Peer(input).GetName(), StringComparison.Ordinal);
        Assert.DoesNotContain("geheim", (WindowStage.Peer(input) as Avalonia.Automation.Provider.IValueProvider)?.Value ?? string.Empty, StringComparison.Ordinal);
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.German)]
    [InlineData(AppLanguage.French)]
    [InlineData(AppLanguage.Spanish)]
    public void Every_language_fits(AppLanguage language)
    {
        using var stage = new DialogStage();
        L.Init(language, SystemKind.Linux);
        try
        {
            _ = stage.Ask(DialogStage.Key(changed: true) with { KnownHostsForeign = true });
            stage.Dialog!.UpdateLayout();
            Assert.InRange(stage.Dialog.Bounds.Width, 100, 620);
            Assert.DoesNotContain(Texts(stage.Dialog), text => text.StartsWith("HostKey", StringComparison.Ordinal));
            stage.Dialog.Close();
            DialogStage.Run();
            stage.Service.NotKept = L.Get("SecretsNotKept");
            _ = stage.Ask(DialogStage.Password(attempt: 2));
            stage.Dialog!.UpdateLayout();
            Assert.InRange(stage.Dialog.Bounds.Width, 100, 560);
            Assert.Equal(L.Get("SecretsNotKept"), Text(stage, "NotKeptText"));
        }
        finally
        {
            L.Init(AppLanguage.English, SystemKind.Linux);
        }
    }

    // --- Meldungen ---

    [AvaloniaFact]
    public void A_question_never_carries_its_text_in_the_title_of_the_window()
    {
        using var stage = new DialogStage();
        _ = stage.Service.ConfirmAsync("Overwrite evil\u202E\nname?", "line one\nline \u001b[31mtwo", "Overwrite");
        DialogStage.Run();
        Assert.Equal("NexusSSH", stage.Dialog!.Title);
        Assert.Equal("Overwrite evil\uFFFD\u240Aname?", Text(stage, "Heading"));
        Assert.Equal("line one\nline two", Text(stage, "Message"));
        Assert.True(stage.Find<Button>("CancelButton").IsFocused);
        Assert.StartsWith("Overwrite evil", AutomationProperties.GetHelpText(stage.Find<Button>("CancelButton"))!, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void A_long_message_scrolls_and_keeps_its_buttons()
    {
        using var stage = new DialogStage();
        _ = stage.Service.ConfirmAsync("Paste?", string.Concat(Enumerable.Repeat("line\n", 2000)), "Paste");
        DialogStage.Run();
        stage.Dialog!.UpdateLayout();
        Assert.InRange(stage.Dialog.Bounds.Height, 100, 640);
    }
}
