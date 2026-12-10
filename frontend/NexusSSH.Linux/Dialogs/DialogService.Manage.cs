using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Dialogs;

// Die Dialoge der Verwaltung: Tunnel, Schlüssel (anlegen, Passphrase, umwandeln, hinterlegte am Server), Zertifizierungsstellen und
// Identitäten – dieselben Felder und Regeln wie unter Windows (DialogService.Tunnels/Keys/Authority dort). Eine Passphrase steht nur in
// ihrem Feld (SecretBox) und geht von dort an den Kern; das Feld wird beim Schließen geleert. Was aus einer Datei, einem Export oder vom
// Server stammt, steht nur gesäubert im Dialog, nie im Titel des Fensters.
internal sealed partial class DialogService
{
    /// <summary>
    /// Legt einen Tunnel an oder ändert ihn: zu welchem Server, welche Art, welche Ports und wohin. Liefert Server und Tunnel; <c>null</c>
    /// bei Abbruch. Bei einem vorhandenen Tunnel steht der Server fest.
    /// </summary>
    public async Task<(ServerProfile Server, ProfileTunnel Tunnel)?> EditTunnelAsync(Window window, IReadOnlyList<ServerProfile> servers, ServerProfile? server, ProfileTunnel? tunnel)
        => servers.Count > 0 && await ShowAsync(() => TunnelDialog(servers, server, tunnel), window, null, CancellationToken.None) is ValueTuple<ServerProfile, ProfileTunnel> answer
            ? answer
            : null;

    private static FormDialog TunnelDialog(IReadOnlyList<ServerProfile> servers, ServerProfile? server, ProfileTunnel? tunnel)
    {
        var which = new ComboBox
        {
            ItemsSource = servers.Select(candidate => Format.Visible(candidate.Name)).ToList(),
            SelectedIndex = Math.Max(0, servers.ToList().FindIndex(candidate => candidate.Id == server?.Id)),
            IsEnabled = tunnel is null,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var kind = new ComboBox
        {
            ItemsSource = new List<string> { L.Get("TunnelKindLocalLong"), L.Get("TunnelKindRemoteLong"), L.Get("TunnelKindDynamicLong") },
            SelectedIndex = (int)(tunnel?.Kind ?? TunnelKind.Local),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var name = new TextBox { Text = tunnel?.Name ?? string.Empty, MaxLength = 64 };
        var listen = Port(tunnel?.ListenPort);
        var host = new TextBox { Text = tunnel?.TargetHost ?? string.Empty, PlaceholderText = "127.0.0.1", MaxLength = 255 };
        var port = Port(tunnel is { TargetPort: > 0 } ? tunnel.TargetPort : null);
        (port.Width, port.HorizontalAlignment) = (double.NaN, HorizontalAlignment.Stretch);
        var listenLabel = new TextBlock();
        var hostLabel = new TextBlock();

        var target = new Grid { ColumnDefinitions = new("*,160"), ColumnSpacing = 12 };
        var targetHost = Labeled(hostLabel, host);
        var targetPort = Labeled(new TextBlock { Text = L.Get("TunnelTargetPort") }, port);
        Grid.SetColumn(targetPort, 1);
        target.Children.Add(targetHost);
        target.Children.Add(targetPort);

        var open = Check(L.Get("TunnelOpen"), tunnel?.Open ?? false);
        var openHint = Hint(L.Get("TunnelOpenHint"));
        openHint.Margin = new(28, -6, 0, 0);
        var auto = Check(L.Get("TunnelAuto"), tunnel?.Auto ?? true);
        var problem = Problem(L.Get("TunnelInvalid"));

        var panel = new StackPanel { Spacing = 12, Width = 480 };
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("TunnelServer") }, which));
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("TunnelKind") }, kind));
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("TunnelName") }, name));
        panel.Children.Add(Labeled(listenLabel, listen));
        panel.Children.Add(target);
        panel.Children.Add(open);
        panel.Children.Add(openHint);
        panel.Children.Add(auto);
        panel.Children.Add(problem);

        var dialog = new FormDialog(
            tunnel is null ? L.Get("TunnelDialogNew") : L.Get("TunnelDialogEdit"),
            new ScrollViewer { Content = panel },
            (L.Get("Save"), () => which.SelectedIndex is >= 0 and var index && index < servers.Count && Draft() is { IsValid: true } draft ? (servers[index], draft) : null),
            focus: tunnel is null ? kind : name);

        TunnelKind Chosen() => (TunnelKind)Math.Max(0, kind.SelectedIndex);

        ProfileTunnel Draft() => new(
            tunnel?.Id ?? string.Empty,
            Chosen(),
            (name.Text ?? string.Empty).Trim(),
            Number(listen),
            Chosen() == TunnelKind.Dynamic ? string.Empty : (host.Text ?? string.Empty).Trim(),
            Chosen() == TunnelKind.Dynamic ? 0 : Number(port),
            open.IsChecked == true,
            auto.IsChecked == true);

        // Was das Feld meint, hängt an der Art: Der Port lauscht hier oder am Server, das Ziel wird von der jeweils anderen Seite aus
        // gesehen – und ein dynamischer Tunnel hat keines.
        void Show()
        {
            var chosen = Chosen();
            listenLabel.Text = chosen == TunnelKind.Remote ? L.Get("TunnelListenThere") : L.Get("TunnelListenHere");
            hostLabel.Text = chosen == TunnelKind.Remote ? L.Get("TunnelTargetFromHere") : L.Get("TunnelTargetFromServer");
            AutomationProperties.SetName(listen, listenLabel.Text);
            AutomationProperties.SetName(host, hostLabel.Text);
            target.IsVisible = chosen != TunnelKind.Dynamic;
            openHint.IsVisible = open.IsChecked == true;
            var valid = Draft().IsValid;
            problem.IsVisible = !valid && (Number(listen) != 0 || host.Text is { Length: > 0 });
            dialog.CanConfirm = valid;
        }

        kind.SelectionChanged += (_, _) => Show();
        host.TextChanged += (_, _) => Show();
        listen.ValueChanged += (_, _) => Show();
        port.ValueChanged += (_, _) => Show();
        open.IsCheckedChanged += (_, _) => Show();
        Show();
        return dialog;

        static NumericUpDown Port(int? value) => new()
        {
            Minimum = 1,
            Maximum = 65535,
            Increment = 1,
            FormatString = "0",
            ShowButtonSpinner = false,
            Value = value is > 0 ? value.Value : null,
            Width = 240,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        static int Number(NumericUpDown box) => box.Value is { } value && value is >= 1 and <= 65535 && value == decimal.Truncate(value) ? (int)value : 0;
    }

    /// <summary>
    /// Fragt nach dem Dateinamen und der Passphrase für ein neues Schlüsselpaar. <c>null</c> bei Abbruch. Die Passphrase steht zweimal da:
    /// Ein Tippfehler darin sperrte den Schlüssel für immer.
    /// </summary>
    /// <param name="identity">Die Identität des Profils: Dann steht zur Wahl, ob der Schlüssel ihr gilt (vorgewählt: nur diesem Profil).</param>
    /// <param name="users">Wie viele Profile die Identität benutzen.</param>
    public async Task<KeyRequest?> AskKeyAsync(Window window, ServerProfile profile, Identity? identity, int users)
        => await ShowAsync(() => KeyDialog(profile, identity, users), window, null, CancellationToken.None) as KeyRequest;

    private static FormDialog KeyDialog(ServerProfile profile, Identity? identity, int users)
    {
        var name = new TextBox { Text = KeyRequest.SuggestedName(profile), MaxLength = 64 };
        var passphrase = new SecretBox();
        var repeat = new SecretBox();
        var panel = new StackPanel { Spacing = 12, Width = 420 };
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("KeyNameLabel") }, name));
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("KeyPassphraseLabel") }, passphrase));
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("KeyPassphraseRepeatLabel") }, repeat));
        CheckBox? forIdentity = null;
        if (identity is not null)
        {
            forIdentity = Check(L.Get("KeyForIdentity", Format.Visible(identity.Name), users), false);
            panel.Children.Add(forIdentity);
        }

        panel.Children.Add(Hint(L.Get("KeyHint")));
        var dialog = new FormDialog(
            L.Get("KeyTitle", Format.Visible(profile.Name)),
            new ScrollViewer { Content = panel },
            (L.Get("KeyAction"), () => new KeyRequest((name.Text ?? string.Empty).Trim(), passphrase.Text is { Length: > 0 } secret ? secret : null, forIdentity?.IsChecked == true)),
            focus: name);
        void Validate() => dialog.CanConfirm = KeyRequest.IsValidName((name.Text ?? string.Empty).Trim()) && (passphrase.Text ?? string.Empty) == (repeat.Text ?? string.Empty);
        name.TextChanged += (_, _) => Validate();
        passphrase.TextChanged += (_, _) => Validate();
        repeat.TextChanged += (_, _) => Validate();
        Validate();
        dialog.Closed += (_, _) => Forget(passphrase, repeat);
        return dialog;
    }

    /// <summary>
    /// „Hinterlegte Schlüssel“: die Dateien <c>authorized_keys</c> des Kontos mit ihren Schlüsseln, je einer mit „Entfernen“ (die Rückfrage
    /// steht in der Zeile selbst – ein zweiter Dialog geht über einem offenen nicht), unter jeder Datei „Eigenen Schlüssel hinzufügen“. Nach
    /// jedem Schritt liest der Dialog neu; was geschieht, entscheidet Core.
    /// </summary>
    public async Task ShowAuthorizedKeysAsync(Window window, AuthorizedKeysViewModel keys)
        => await ShowAsync(() => AuthorizedKeysDialog(keys), window, null, CancellationToken.None);

    private static FormDialog AuthorizedKeysDialog(AuthorizedKeysViewModel keys)
    {
        var list = new StackPanel { Spacing = 14 };
        var status = Problem(string.Empty);
        var panel = new StackPanel { Spacing = 12, Width = 480 };
        panel.Children.Add(Hint(L.Get("AuthorizedIntro")));
        panel.Children.Add(status);
        panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 420 });
        var dialog = new FormDialog(L.Get("AuthorizedTitle", Format.Visible(keys.ServerName)), panel, null);

        void Say(string? text)
        {
            status.Text = text is { Length: > 0 } ? Shown(text) : string.Empty;
            status.IsVisible = status.Text.Length > 0;
        }

        async Task Run(Func<Task<string?>> step)
        {
            var had = list.IsKeyboardFocusWithin;
            list.IsEnabled = false;
            Say(L.Get("AuthorizedLoading"));
            var failure = await step();
            Render();
            Say(failure ?? (keys.Error.Length > 0 ? keys.Error : null));
            list.IsEnabled = true;

            // Die Zeilen sind neu: Wer darin war, steht wieder in der Liste, nicht nirgends.
            if (had && list.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.IsEffectivelyVisible) is { } first)
            {
                first.Focus();
            }
        }

        Control Row(AuthorizedKeyItem item)
        {
            var info = new StackPanel { Spacing = 2 };
            info.Children.Add(new SelectableTextBlock { Text = Shown(item.Title), TextWrapping = TextWrapping.Wrap });
            info.Children.Add(Caption(item.Details, mono: item.CanRemove));
            if (item.LocalName.Length > 0)
            {
                info.Children.Add(Caption(item.IsProfileKey ? $"{L.Get("AuthorizedLocal", item.LocalName)} · {L.Get("AuthorizedProfileKey")}" : L.Get("AuthorizedLocal", item.LocalName)));
            }

            var row = new Grid { ColumnDefinitions = new("*,Auto"), RowDefinitions = new("Auto,Auto"), ColumnSpacing = 12 };
            row.Children.Add(info);
            if (!item.CanRemove)
            {
                return row;
            }

            var remove = new Button { Content = L.Get("AuthorizedRemove"), VerticalAlignment = VerticalAlignment.Top };
            AutomationProperties.SetName(remove, $"{L.Get("AuthorizedRemove")}: {Shown(item.Title)}");
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);

            // Die Rückfrage erscheint unter der Zeile: deutlicher, wenn es der eigene oder der letzte Schlüssel ist.
            var confirm = new StackPanel { Spacing = 6, IsVisible = false, Margin = new(0, 6, 0, 0) };
            confirm.Children.Add(Problem(keys.RemoveWarning(item)));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var yes = new Button { Content = L.Get("AuthorizedRemoveYes") };
            var no = new Button { Content = L.Get("Cancel") };
            buttons.Children.Add(yes);
            buttons.Children.Add(no);
            confirm.Children.Add(buttons);
            Grid.SetRow(confirm, 1);
            Grid.SetColumnSpan(confirm, 2);
            row.Children.Add(confirm);

            remove.Click += (_, _) =>
            {
                confirm.IsVisible = true;
                no.Focus();
                remove.IsEnabled = false;
            };
            no.Click += (_, _) =>
            {
                remove.IsEnabled = true;
                remove.Focus();
                confirm.IsVisible = false;
            };
            yes.Click += async (_, _) => await Run(() => keys.RemoveAsync(item));
            return row;
        }

        void Render()
        {
            list.Children.Clear();
            foreach (var file in keys.Files)
            {
                var head = new StackPanel { Spacing = 2 };
                head.Children.Add(new SelectableTextBlock { Text = Shown(file.Title), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
                if (file.Note.Length > 0)
                {
                    head.Children.Add(Caption(file.Note));
                }

                list.Children.Add(head);
                foreach (var item in file.Keys)
                {
                    list.Children.Add(Row(item));
                }

                if (file.File.Error.Length == 0)
                {
                    list.Children.Add(Adding(file));
                }
            }
        }

        // Einen eigenen Schlüssel an diese Datei hängen – nur die, die dort noch nicht stehen.
        Control Adding(AuthorizedKeyFileItem file)
        {
            var add = new StackPanel { Spacing = 6 };
            add.Children.Add(Caption(L.Get("AuthorizedAddHeader")));
            if (file.Addable.Count == 0)
            {
                add.Children.Add(Caption(L.Get("AuthorizedNothingToAdd")));
                return add;
            }

            var names = file.Addable.Select(key => Format.Visible(key.Comment.Length > 0 ? $"{key.Name} · {key.Comment}" : key.Name)).ToList();
            var choice = new ComboBox { ItemsSource = names, SelectedIndex = 0, MinWidth = 280, MaxWidth = 360 };
            AutomationProperties.SetName(choice, $"{L.Get("AuthorizedAddHeader")}: {Shown(file.Title)}");
            var button = new Button { Content = L.Get("AuthorizedAdd") };
            AutomationProperties.SetName(button, $"{L.Get("AuthorizedAdd")}: {Shown(file.Title)}");
            button.Click += async (_, _) =>
            {
                if (choice.SelectedIndex is >= 0 and var index && index < file.Addable.Count)
                {
                    var key = file.Addable[index];
                    await Run(() => keys.AddAsync(file, key));
                }
            };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(choice);
            line.Children.Add(button);
            add.Children.Add(line);
            return add;
        }

        dialog.Opened += async (_, _) => await Run(async () =>
        {
            await keys.LoadAsync();
            return null;
        });
        return dialog;
    }

    /// <summary>
    /// Ändert die Passphrase einer Schlüsseldatei: die bisherige (wenn es eine gibt), die neue zweimal – ein Tippfehler darin sperrte den
    /// Schlüssel für immer. <paramref name="apply"/> bekommt die bisherige und die neue und nennt, woran es lag (<c>null</c> = gelungen);
    /// scheitert es, bleibt der Dialog mit dem Satz offen. <c>true</c>, wenn geändert wurde.
    /// </summary>
    public async Task<bool> ChangeKeyPassphraseAsync(Window window, KeyFile key, Func<string?, string?, Task<string?>> apply)
        => await ShowAsync(() => PassphraseDialog(key, apply), window, null, CancellationToken.None) is true;

    private static FormDialog PassphraseDialog(KeyFile key, Func<string?, string?, Task<string?>> apply)
    {
        var current = new SecretBox();
        var next = new SecretBox();
        var repeat = new SecretBox();
        var bare = Problem(L.Get("KeyPassphraseNone"));
        var problem = Problem(string.Empty);
        var currentField = Labeled(new TextBlock { Text = L.Get("KeyPassphraseCurrent") }, current);
        currentField.IsVisible = key.IsEncrypted;
        var panel = new StackPanel { Spacing = 10, Width = 440 };
        panel.Children.Add(Hint(key.Format == KeyFormat.Pem ? L.Get("KeyPassphrasePemHint") : L.Get("KeyPassphraseHint")));
        panel.Children.Add(currentField);
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("KeyPassphraseNew") }, next));
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("KeyPassphraseRepeatLabel") }, repeat));
        panel.Children.Add(bare);
        panel.Children.Add(problem);
        var dialog = new FormDialog(
            L.Get("KeyPassphraseTitle", Format.Visible(key.Name)),
            new ScrollViewer { Content = panel },
            (L.Get("KeyPassphraseApply"), () => true),
            focus: key.IsEncrypted ? current : next);

        void Show()
        {
            var (old, fresh, again) = (current.Text ?? string.Empty, next.Text ?? string.Empty, repeat.Text ?? string.Empty);

            // Ein verschlüsselter Schlüssel ohne neue Passphrase: Das ist erlaubt, soll aber niemandem unterlaufen.
            bare.IsVisible = key.IsEncrypted && fresh.Length == 0 && again.Length == 0;
            problem.IsVisible = problem.Text is { Length: > 0 };
            dialog.CanConfirm = fresh == again && (key.IsEncrypted ? old.Length > 0 : fresh.Length > 0);
        }

        void Edited()
        {
            problem.Text = string.Empty;
            Show();
        }

        current.TextChanged += (_, _) => Edited();
        next.TextChanged += (_, _) => Edited();
        repeat.TextChanged += (_, _) => Edited();
        Show();

        // Der Kern rechnet daran spürbar: Der Dialog wartet, statt sich zu schließen.
        dialog.Applying = async () =>
        {
            try
            {
                if (await apply(key.IsEncrypted ? current.Text ?? string.Empty : null, next.Text ?? string.Empty) is { } failed)
                {
                    problem.Text = Shown(failed);
                    Show();
                    return false;
                }

                return true;
            }
            catch (Exception)
            {
                problem.Text = L.Get("KeyFailed");
                Show();
                throw;
            }
        };
        dialog.Closed += (_, _) => Forget(current, next, repeat);
        return dialog;
    }

    /// <summary>
    /// Wandelt eine Schlüsseldatei in das andere Format um (<see cref="KeyFile.OtherFormat"/>): fragt nach dem Namen der neuen Datei und,
    /// bei einem verschlüsselten Schlüssel, nach seiner Passphrase. <paramref name="apply"/> bekommt Passphrase und Namen und nennt, woran es
    /// lag (<c>null</c> = gelungen). <c>true</c>, wenn die neue Datei entstand.
    /// </summary>
    public async Task<bool> ConvertKeyAsync(Window window, KeyFile key, Func<string?, string, Task<string?>> apply)
        => await ShowAsync(() => ConvertDialog(key, apply), window, null, CancellationToken.None) is true;

    private static FormDialog ConvertDialog(KeyFile key, Func<string?, string, Task<string?>> apply)
    {
        var name = new TextBox { Text = key.ConvertedName, MaxLength = 64 };
        var passphrase = new SecretBox();
        var passphraseField = Labeled(new TextBlock { Text = L.Get("KeyConvertPassphrase") }, passphrase);
        passphraseField.IsVisible = key.IsEncrypted;
        var problem = Problem(string.Empty);
        var panel = new StackPanel { Spacing = 10, Width = 440 };
        var formatName = Views.ManageLooks.FormatName(key.OtherFormat);
        panel.Children.Add(Hint(L.Get("KeyConvertHint", formatName, Format.Visible(key.Name)) + (key.IsEncrypted ? " " + L.Get("KeyConvertSamePassphrase") : string.Empty)));
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("KeyConvertName") }, name));
        panel.Children.Add(passphraseField);
        panel.Children.Add(problem);
        var dialog = new FormDialog(
            L.Get("KeyConvertTitle", Format.Visible(key.Name)),
            new ScrollViewer { Content = panel },
            (L.Get("KeyConvertApply"), () => true),
            focus: key.IsEncrypted ? passphrase : name);

        void Show()
        {
            problem.IsVisible = problem.Text is { Length: > 0 };
            dialog.CanConfirm = KeyRequest.IsValidName((name.Text ?? string.Empty).Trim()) && (!key.IsEncrypted || passphrase.Text is { Length: > 0 });
        }

        void Edited()
        {
            problem.Text = string.Empty;
            Show();
        }

        name.TextChanged += (_, _) => Edited();
        passphrase.TextChanged += (_, _) => Edited();
        Show();
        dialog.Applying = async () =>
        {
            try
            {
                if (await apply(key.IsEncrypted ? passphrase.Text ?? string.Empty : null, name.Text ?? string.Empty) is { } failed)
                {
                    problem.Text = Shown(failed);
                    Show();
                    return false;
                }

                return true;
            }
            catch (Exception)
            {
                problem.Text = L.Get("KeyFailed");
                Show();
                throw;
            }
        };
        dialog.Closed += (_, _) => Forget(passphrase);
        return dialog;
    }

    /// <summary>
    /// Eine Zertifizierungsstelle für Host-Zertifikate eintragen (<c>@cert-authority</c>): für welche Server und mit welchem Schlüssel.
    /// Vertrauen für viele Server auf einmal – deshalb drückt Enter hier nicht „Vertrauen“. <paramref name="trust"/> nennt, woran es lag
    /// (<c>null</c> = eingetragen). <c>true</c>, wenn eingetragen wurde.
    /// </summary>
    public async Task<bool> AddAuthorityAsync(Window window, Func<string, string, string?> trust)
        => await ShowAsync(() => AuthorityDialog(trust), window, null, CancellationToken.None) is true;

    private static FormDialog AuthorityDialog(Func<string, string, string?> trust)
    {
        var patterns = new TextBox { PlaceholderText = "*.example.org", MaxLength = HostAuthority.MaxPatterns };
        var key = new TextBox { PlaceholderText = "ssh-ed25519 AAAA…", TextWrapping = TextWrapping.Wrap, MaxHeight = 120, FontFamily = new FontFamily("monospace") };
        var everything = Problem(L.Get("AuthorityEverything"));
        var problem = Problem(string.Empty);
        var panel = new StackPanel { Spacing = 10, Width = 480 };
        panel.Children.Add(Hint(L.Get("AuthorityDialogHint")));
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("AuthorityPatterns") }, patterns));
        panel.Children.Add(Hint(L.Get("AuthorityPatternsHint")));
        panel.Children.Add(everything);
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("AuthorityKey") }, key));
        panel.Children.Add(Hint(L.Get("AuthorityKeyHint")));
        panel.Children.Add(problem);
        var dialog = new FormDialog(L.Get("AuthorityDialogTitle"), new ScrollViewer { Content = panel }, (L.Get("AuthorityTrust"), () => true), focus: patterns)
        {
            ConfirmsOnEnter = false,
        };

        void Show()
        {
            everything.IsVisible = HostAuthority.CoversEverything(patterns.Text ?? string.Empty);
            problem.IsVisible = problem.Text is { Length: > 0 };
            dialog.CanConfirm = HostAuthority.IsPatterns(patterns.Text ?? string.Empty) && HostAuthority.LooksLikeKey((key.Text ?? string.Empty).Trim());
        }

        void Edited()
        {
            problem.Text = string.Empty;
            Show();
        }

        patterns.TextChanged += (_, _) => Edited();
        key.TextChanged += (_, _) => Edited();
        Show();

        // Der Dialog bleibt offen, wenn es nicht ging: Der Benutzer sieht, woran es lag, und kann es richten.
        dialog.Applying = () =>
        {
            if (trust(patterns.Text ?? string.Empty, key.Text ?? string.Empty) is { } failed)
            {
                problem.Text = Shown(failed);
                Show();
                return Task.FromResult(false);
            }

            return Task.FromResult(true);
        };
        return dialog;
    }

    /// <summary>Legt eine Identität an (<c>null</c>) oder ändert eine: Name, Benutzer, Schlüsseldatei, Agent. <c>null</c> bei Abbruch.</summary>
    /// <param name="pickKey">Wählt eine Schlüsseldatei; <c>null</c>, wenn keine gewählt wurde.</param>
    public async Task<Identity?> EditIdentityAsync(Window window, Identity? identity, Func<Window, Task<string?>> pickKey)
        => await ShowAsync(() => IdentityDialog(identity, pickKey), window, null, CancellationToken.None) as Identity;

    private static FormDialog IdentityDialog(Identity? identity, Func<Window, Task<string?>> pickKey)
    {
        var name = new TextBox { Text = identity?.Name ?? string.Empty, MaxLength = 100 };
        var user = new TextBox { Text = identity?.User ?? string.Empty, PlaceholderText = "root", MaxLength = 100 };
        var key = new TextBox { Text = identity?.KeyPath ?? string.Empty, PlaceholderText = L.Get("ProfileKeyFilePlaceholder") };
        var browse = new Button { Content = L.Get("Browse"), VerticalAlignment = VerticalAlignment.Bottom };
        AutomationProperties.SetName(browse, $"{L.Get("Browse")}: {L.Get("ProfileKeyFile")}");
        var agent = Check(L.Get("ProfileUseAgent"), identity?.UseAgent ?? true);
        var keyRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        var keyField = Labeled(new TextBlock { Text = L.Get("ProfileKeyFile") }, key);
        Grid.SetColumn(browse, 1);
        keyRow.Children.Add(keyField);
        keyRow.Children.Add(browse);
        var panel = new StackPanel { Spacing = 12, Width = 420 };
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("IdentityName") }, name));
        panel.Children.Add(Labeled(new TextBlock { Text = L.Get("ProfileUser") }, user));
        panel.Children.Add(keyRow);
        panel.Children.Add(agent);
        var dialog = new FormDialog(
            identity is null ? L.Get("IdentityAdd") : L.Get("IdentityEditTitle", Format.Visible(identity.Name)),
            new ScrollViewer { Content = panel },
            (L.Get("Save"), () => new Identity(identity?.Id ?? string.Empty, name.Text ?? string.Empty, user.Text ?? string.Empty, key.Text ?? string.Empty, agent.IsChecked == true)),
            focus: name);
        void Validate() => dialog.CanConfirm = (name.Text ?? string.Empty).Trim().Length > 0 && Identity.IsValidUser((user.Text ?? string.Empty).Trim());
        name.TextChanged += (_, _) => Validate();
        user.TextChanged += (_, _) => Validate();
        Validate();
        browse.Click += async (_, _) =>
        {
            if (await pickKey(dialog) is { } file)
            {
                key.Text = file;
            }
        };
        return dialog;
    }

    // --- Bausteine ---

    // Eine Beschriftung über ihrem Feld; eine Sprachausgabe nennt das Feld bei ihr.
    private static StackPanel Labeled(TextBlock label, Control field)
    {
        AutomationProperties.SetName(field, label.Text ?? string.Empty);
        AutomationProperties.SetLabeledBy(field, label);
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(label);
        stack.Children.Add(field);
        return stack;
    }

    private static CheckBox Check(string text, bool chosen)
    {
        var box = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = chosen };
        AutomationProperties.SetName(box, text);
        return box;
    }

    // Was schiefging oder Vorsicht braucht: in der Farbe für Probleme, und eine Sprachausgabe sagt es, sobald es erscheint.
    private static TextBlock Problem(string text)
    {
        var problem = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsVisible = text.Length > 0 };
        problem.Bind(TextBlock.ForegroundProperty, problem.GetResourceObservable("ProblemTextBrush"));
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Polite);
        return problem;
    }

    // Eine Zeile vom Server oder aus einer Datei, klein und grau; Fingerabdrücke in fester Breite, zum Vergleichen Zeichen für Zeichen.
    private static SelectableTextBlock Caption(string text, bool mono = false)
    {
        var caption = new SelectableTextBlock { Text = Shown(text), TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        caption.Bind(TextBlock.ForegroundProperty, caption.GetResourceObservable("TextFillColorSecondaryBrush"));
        if (mono)
        {
            caption.FontFamily = new FontFamily("monospace");
        }

        return caption;
    }

    private static void Forget(params SecretBox[] boxes)
    {
        foreach (var box in boxes)
        {
            box.Clear();
        }
    }
}
