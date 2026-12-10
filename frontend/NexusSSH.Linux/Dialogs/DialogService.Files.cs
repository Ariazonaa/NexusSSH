using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using NexusSSH.Core;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Linux.Dialogs;

// Die Fragen des Dateibrowsers und der Transfers. Was vom Server kommt (Namen, Pfade, Besitzer, das Ziel eines Links), steht nur als
// Text im Dialog, nie im Titel des Fensters.
internal sealed partial class DialogService
{
    // Was ein Server in ein Feld der Eigenschaften schreibt, ist nie länger.
    private const int MostShown = 600;

    /// <summary>
    /// Am Ziel gibt es schon etwas mit demselben Namen: überschreiben, Gleiches oder nicht Älteres stehen lassen, oder das Neue
    /// umbenennen – einmal für alles. <c>null</c> bei Abbruch. Eine gemerkte Regel gilt ohne Frage; „merken“ schreibt sie in die Einstellungen.
    /// </summary>
    public async Task<ExistingRule?> AskExistingAsync(Window window, string text, AppSettings settings)
    {
        if (settings.TransferRule != ExistingRule.Ask)
        {
            return settings.TransferRule;
        }

        return await ShowAsync(() => ExistingDialog(text, settings), window, null, CancellationToken.None) as ExistingRule?;
    }

    private static FormDialog ExistingDialog(string text, AppSettings settings)
    {
        var choices = new (ExistingRule Rule, RadioButton Button)[]
        {
            (ExistingRule.Overwrite, Radio(L.Get("ExistingOverwrite"), true)),
            (ExistingRule.SkipSame, Radio(L.Get("ExistingSkipSame"), false)),
            (ExistingRule.Newer, Radio(L.Get("ExistingNewer"), false)),
            (ExistingRule.Rename, Radio(L.Get("ExistingRename"), false)),
        };
        var remember = new CheckBox { Content = new TextBlock { Text = L.Get("ExistingRemember"), TextWrapping = TextWrapping.Wrap } };
        AutomationProperties.SetName(remember, L.Get("ExistingRemember"));
        var panel = new StackPanel { Spacing = 4, MaxWidth = 500 };
        panel.Children.Add(new TextBlock { Text = Shown(text), TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) });
        foreach (var (_, button) in choices)
        {
            panel.Children.Add(button);
        }

        panel.Children.Add(Hint(L.Get("ExistingHint")));
        panel.Children.Add(remember);
        // Wie unter Windows: Den Fokus hat „Abbrechen“, und Enter tut nichts, was sich nicht zurücknehmen ließe.
        return new FormDialog(L.Get("OverwriteTitle"), panel, (L.Get("ExistingContinue"), Chosen)) { ConfirmsOnEnter = false };

        object? Chosen()
        {
            var rule = choices.FirstOrDefault(choice => choice.Button.IsChecked == true).Rule;
            rule = rule == ExistingRule.Ask ? ExistingRule.Overwrite : rule;
            if (remember.IsChecked == true)
            {
                settings.TransferRule = rule;
            }

            return rule;
        }

        static RadioButton Radio(string text, bool chosen)
        {
            var button = new RadioButton { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, GroupName = "existing", IsChecked = chosen };
            AutomationProperties.SetName(button, text);
            return button;
        }
    }

    /// <summary>
    /// Vor einem Ordner-Transfer: Was nach den Ausschlüssen nicht mitginge, steht je Muster da, und der Benutzer wählt, was trotzdem mit
    /// soll. Liefert die Muster, die für diesen Transfer gelten (alle, wenn nichts darauf passt – dann wird nicht gefragt), <c>null</c>
    /// bei Abbruch.
    /// </summary>
    public async Task<IReadOnlyList<string>?> AskExcludesAsync(Window window, TransferExcludes rules, Func<TransferExcludes, Task<IReadOnlyList<ExcludedItem>>> find)
    {
        if (rules.IsEmpty)
        {
            return [];
        }

        var groups = rules.Group(await find(rules));
        if (groups.Count == 0)
        {
            return rules.Patterns;
        }

        // Geht nach dem Suchen auf, ohne dass der Benutzer gerade danach fragte: Was er bis dahin tippt, gilt nicht ihr.
        return await ShowAsync(() => Paused(ExcludesDialog(rules, groups)), window, null, CancellationToken.None) as IReadOnlyList<string>;
    }

    private static FormDialog ExcludesDialog(TransferExcludes rules, IReadOnlyList<ExcludedGroup> groups)
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 500 };
        panel.Children.Add(new TextBlock { Text = L.Get("ExcludeAskText"), TextWrapping = TextWrapping.Wrap });
        List<(CheckBox Box, string Pattern)> boxes = [];
        foreach (var group in groups.Take(50))
        {
            // Muster und Beispiel stammen aus den Einstellungen bzw. vom Server oder von der Platte: nur als Text.
            var title = L.Get("ExcludeAskTake", Shown(group.Pattern));
            var box = new CheckBox { Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetName(box, title);
            boxes.Add((box, group.Pattern));
            panel.Children.Add(box);
            var detail = Hint(L.Get("ExcludeAskFound", Counts(group), Shown(group.Example.Length > 120 ? group.Example[..120] + "…" : group.Example)));
            detail.Margin = new(28, -6, 0, 0);
            panel.Children.Add(detail);
        }

        panel.Children.Add(Hint(L.Get("ExcludeAskHint")));
        return new FormDialog(L.Get("ExcludeAskTitle"), panel, (L.Get("ExcludeAskStart"), Chosen), focus: boxes[0].Box);

        // Was angehakt ist, geht mit: Sein Muster gilt für diesen Transfer nicht.
        object? Chosen()
        {
            var taken = boxes.Where(entry => entry.Box.IsChecked == true).Select(entry => entry.Pattern).ToHashSet(StringComparer.Ordinal);
            return (IReadOnlyList<string>)[.. rules.Patterns.Where(pattern => !taken.Contains(pattern))];
        }

        static string Counts(ExcludedGroup group) => (group.Folders, group.Files) switch
        {
            ( > 0, > 0) => L.Get("ExcludeAskBoth", group.Folders, group.Files),
            ( > 0, _) => L.Get("ExcludeAskFolders", group.Folders),
            _ => L.Get("ExcludeAskFiles", group.Files),
        };
    }

    /// <summary>Zwei Wege und „Abbrechen“: <c>true</c> der erste, <c>false</c> der zweite, <c>null</c> abgebrochen.</summary>
    public async Task<bool?> ChooseAsync(Window window, string title, string text, string first, string second)
        => await ShowAsync(() => new FormDialog(title, Message(text), (first, () => true), (second, () => false)), window, null, CancellationToken.None) as bool?;

    /// <summary>
    /// Das Passwort für <c>sudo</c>. Es geht von hier an den Kern und von dort an <c>sudo</c>, wird weder gespeichert noch gezeigt.
    /// <c>null</c> bei Abbruch oder leerer Eingabe.
    /// </summary>
    public async Task<string?> AskSudoPasswordAsync(Window window, string server)
        => await ShowAsync(() => SudoDialog(server), window, null, CancellationToken.None) as string;

    private static FormDialog SudoDialog(string server)
    {
        var box = new SecretBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(box, L.Get("RootPasswordLabel"));
        var panel = new StackPanel { Spacing = 12, MaxWidth = 500 };
        panel.Children.Add(new TextBlock { Text = L.Get("RootPasswordText", Shown(server)), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = L.Get("RootPasswordLabel") });
        panel.Children.Add(box);
        var dialog = new FormDialog(L.Get("RootPasswordTitle"), panel, (L.Get("RootConfirm"), () => box.Text is { Length: > 0 } password ? password : null), focus: box) { CanConfirm = false };
        box.TextChanged += (_, _) => dialog.CanConfirm = box.Text is { Length: > 0 };

        // Was getippt wurde, bleibt nicht im Feld, auch nicht nach „Abbrechen“.
        dialog.Closed += (_, _) => box.Clear();
        return dialog;
    }

    /// <summary>
    /// Eigenschaften eines Eintrags: Pfad, Art, Größe, Zeit, Rechte, Besitzer – alles vom Server, als reiner Text. Rechte, Besitzer und
    /// Gruppe lassen sich ändern (bei einem Ordner auch für alles darin): Dann kommt zurück, was geändert wurde, sonst <c>null</c>. An
    /// einem Link ändert sich nichts (chmod träfe sein Ziel); „Zum Ziel“ führt dorthin, wenn es feststeht.
    /// </summary>
    public async Task<PropertyChange?> ShowPropertiesAsync(
        Window window,
        RemoteEntry entry,
        string path,
        Func<Task<string>>? measure = null,
        Func<Task<RemoteEntry>>? learnTarget = null,
        Func<RemoteEntry, Task>? goToTarget = null)
    {
        var shown = entry;
        var answer = await ShowAsync(() => PropertiesDialog(entry, path, measure, learnTarget, goToTarget is null ? null : link => shown = link), window, null, CancellationToken.None);
        if (answer is RemoteEntry link && goToTarget is not null)
        {
            await goToTarget(link);
            return null;
        }

        return answer as PropertyChange;
    }

    private static FormDialog PropertiesDialog(RemoteEntry entry, string path, Func<Task<string>>? measure, Func<Task<RemoteEntry>>? learnTarget, Action<RemoteEntry>? learned)
    {
        static string TargetText(RemoteEntry link, string target)
            => link.IsDangling ? $"{Shown(target)}\n{L.Get("LinkDangling")}" : Shown(target);

        var grid = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 16, RowSpacing = 8, MaxWidth = 500 };
        void Row(string label, Control value)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var name = new TextBlock { Text = label };
            name.Bind(TextBlock.ForegroundProperty, name.GetResourceObservable("TextFillColorSecondaryBrush"));
            Grid.SetRow(name, grid.RowDefinitions.Count - 1);
            Grid.SetRow(value, grid.RowDefinitions.Count - 1);
            Grid.SetColumn(value, 1);
            grid.Children.Add(name);
            grid.Children.Add(value);
            AutomationProperties.SetName(value, label);
        }

        static SelectableTextBlock Value(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

        Row(L.Get("PropertyPath"), Value(Shown(path)));
        Row(L.Get("PropertyType"), Value(entry.IsLink ? L.Get("TypeLink") : entry.IsSpecial ? L.Get("TypeSpecial") : entry.IsDirectory ? L.Get("TypeFolder") : L.Get("TypeFile")));
        SelectableTextBlock? target = null;
        if (entry.IsLink)
        {
            target = Value(entry.LinkTarget is { Length: > 0 } listed ? TargetText(entry, listed) : learnTarget is null ? L.Get("LinkTargetUnknown") : "…");
            target.MaxHeight = 120;
            Row(L.Get("PropertyTarget"), target);
        }

        if (!entry.IsDirectory)
        {
            var size = Format.FileSize(entry.Size, isDirectory: false);
            Row(L.Get("ColumnSize"), Value(entry.Size < 1024 ? size : $"{size}  ({entry.Size.ToString("N0", L.Culture)} B)"));
        }

        Row(L.Get("ColumnModified"), Value(Format.DateAndTime(entry.Modified)));
        foreach (var (label, value) in new[]
        {
            (L.Get("PropertyPermissions"), Format.Permissions(entry.Permissions, entry.IsDirectory, entry.IsLink)),
            (L.Get("PropertyOwner"), Shown(entry.Owner ?? string.Empty)),
            (L.Get("PropertyGroup"), Shown(entry.Group ?? string.Empty)),
        })
        {
            if (value.Length > 0)
            {
                Row(label, Value(value));
            }
        }

        // Die Größe eines Ordners rechnet der Server auf Wunsch aus (du) – das kann dauern, deshalb ein Knopf.
        if (entry.IsDirectory && !entry.IsLink && measure is not null)
        {
            var ask = new Button { Content = L.Get("FolderSizeAsk") };
            var cell = new StackPanel { Children = { ask } };
            ask.Click += async (_, _) =>
            {
                var measured = Value(L.Get("FolderSizeBusy"));
                cell.Children.Clear();
                cell.Children.Add(measured);
                measured.Text = Shown(await measure());
            };
            Row(L.Get("ColumnSize"), cell);
        }

        if (entry.IsLink)
        {
            // „Zum Ziel“ gibt es erst, wenn das Ziel feststeht – nicht bei einem Link ins Leere und nicht, wenn der Server es nie nennt.
            var link = entry;
            FormDialog? dialog = null;
            dialog = new FormDialog(entry.DisplayName, grid, learned is null ? null : (L.Get("GoToTarget"), () => link)) { CanConfirm = Goes(entry) };
            if (learnTarget is not null && entry.LinkTarget is not { Length: > 0 })
            {
                _ = LearnAsync();
            }

            return dialog;

            async Task LearnAsync()
            {
                try
                {
                    link = await learnTarget();
                }
                catch (Exception e) when (e is RemoteFileException or IOException or OperationCanceledException)
                {
                }

                target!.Text = link.LinkTarget is { Length: > 0 } known ? TargetText(link, known) : L.Get("LinkTargetUnknown");
                learned?.Invoke(link);
                dialog.CanConfirm = Goes(link);
            }

            static bool Goes(RemoteEntry link) => !link.IsDangling && link.LinkTarget is { Length: > 0 };
        }

        TextBox Field(string label, string text, int most)
        {
            var box = new TextBox { Text = text, MaxLength = most, Width = 150 };
            AutomationProperties.SetName(box, label);
            return box;
        }

        var mode = Field(L.Get("ChangePermissionsLabel"), entry.Permissions is { } current ? Format.Octal(current) : string.Empty, 4);
        mode.IsEnabled = entry.Permissions is not null;
        var owner = Field(L.Get("ChangeOwnerLabel"), Shown(entry.Owner ?? string.Empty), 64);
        var group = Field(L.Get("ChangeGroupLabel"), Shown(entry.Group ?? string.Empty), 64);
        var recursive = new CheckBox { Content = new TextBlock { Text = L.Get("ChangeRecursive"), TextWrapping = TextWrapping.Wrap }, IsVisible = entry.IsDirectory };
        AutomationProperties.SetName(recursive, L.Get("ChangeRecursive"));
        var fields = new WrapPanel { Margin = new(0, 8, 0, 0) };
        foreach (var (label, box) in new[] { (L.Get("ChangePermissionsLabel"), mode), (L.Get("ChangeOwnerLabel"), owner), (L.Get("ChangeGroupLabel"), group) })
        {
            fields.Children.Add(new StackPanel { Spacing = 4, Margin = new(0, 0, 12, 0), Children = { new TextBlock { Text = label }, box } });
        }

        var all = new StackPanel { Spacing = 8, Children = { grid, fields, recursive } };

        // Übernehmen geht erst, wenn die Eingaben taugen und etwas ändern würden. Besitzer und Gruppe stehen gesäubert im Feld: Sagt
        // der Server dort etwas mit Steuerzeichen, gilt erst ein geänderter Text als Wunsch des Benutzers.
        PropertyChange? Read() => PropertyChange.From(entry with { Owner = Shown(entry.Owner ?? string.Empty), Group = Shown(entry.Group ?? string.Empty) }, mode.Text ?? string.Empty, owner.Text ?? string.Empty, group.Text ?? string.Empty, recursive.IsChecked == true);
        var properties = new FormDialog(entry.DisplayName, all, (L.Get("ChangePermissions"), () => Read())) { CanConfirm = false };
        void Update() => properties.CanConfirm = Read() is not null;
        mode.TextChanged += (_, _) => Update();
        owner.TextChanged += (_, _) => Update();
        group.TextChanged += (_, _) => Update();
        recursive.IsCheckedChanged += (_, _) => Update();
        return properties;
    }

    /// <summary>
    /// Vor einem Abgleich: in welche Richtung, ob nach Inhalt verglichen wird, was ausgelassen wird (vorbelegt aus den Einstellungen,
    /// nur für diesen Abgleich) und – mit einem Namen – unter welchem er gemerkt wird (dann steht er auf der Startseite unter „Abgleiche“).
    /// <c>null</c> bei Abbruch; <c>Name</c> <c>null</c>, wenn keiner (oder kein tauglicher) eingetragen ist.
    /// </summary>
    public async Task<(SyncDirection Direction, bool ByContent, IReadOnlyList<string> Exclude, string? Name)?> AskSyncDirectionAsync(Window window, string localFolder, string remoteFolder, IReadOnlyList<string> excludes)
        => await ShowAsync(() => SyncDirectionDialog(localFolder, remoteFolder, excludes), window, null, CancellationToken.None) as (SyncDirection, bool, IReadOnlyList<string>, string?)?;

    private static FormDialog SyncDirectionDialog(string localFolder, string remoteFolder, IReadOnlyList<string> excludes)
    {
        var byContent = new CheckBox { Content = new TextBlock { Text = L.Get("SyncByContent"), TextWrapping = TextWrapping.Wrap } };
        AutomationProperties.SetName(byContent, L.Get("SyncByContent"));
        var exclude = new TextBox { Text = string.Join('\n', excludes), AcceptsReturn = true, Height = 96, FontFamily = new FontFamily("monospace") };
        AutomationProperties.SetName(exclude, L.Get("SyncExclude"));
        var remember = new TextBox { Name = "SyncRememberBox", MaxLength = SavedSync.MaxNameLength };
        AutomationProperties.SetName(remember, L.Get("SyncRemember"));
        var panel = new StackPanel { Spacing = 8, MaxWidth = 500 };

        // Der Pfad des Servers kam einmal vom Server: als Text, ohne Steuerzeichen.
        panel.Children.Add(new SelectableTextBlock { Text = Shown(L.Get("SyncDirectionText", localFolder, remoteFolder)), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(byContent);
        var hint = Hint(L.Get("SyncByContentHint"));
        hint.Margin = new(28, -6, 0, 0);
        panel.Children.Add(hint);
        panel.Children.Add(new TextBlock { Text = L.Get("SyncExclude") });
        panel.Children.Add(exclude);
        panel.Children.Add(Hint(L.Get("SyncExcludeHint")));

        // Mit einem Namen steht der Abgleich danach auf der Startseite – leer bleibt alles wie bisher.
        panel.Children.Add(new TextBlock { Text = L.Get("SyncRemember") });
        panel.Children.Add(remember);
        panel.Children.Add(Hint(L.Get("SyncRememberHint")));

        // Wie unter Windows liegt der Fokus auf „Abbrechen“: Erst die Richtung zu wählen ist eine Entscheidung.
        return new FormDialog(
            L.Get("SyncTitle"),
            new ScrollViewer { Content = panel, MaxHeight = 480 },
            (L.Get("SyncUpload"), () => Chosen(SyncDirection.Upload)),
            (L.Get("SyncDownload"), () => Chosen(SyncDirection.Download)))
        {
            ConfirmsOnEnter = false,
        };

        object? Chosen(SyncDirection direction)
            => ((SyncDirection, bool, IReadOnlyList<string>, string?)?)(
                direction,
                byContent.IsChecked == true,
                TransferExcludes.Parse(exclude.Text ?? string.Empty),
                SavedSync.IsValidName(remember.Text ?? string.Empty) ? (remember.Text ?? string.Empty).Trim() : null);
    }

    /// <summary>
    /// Zeigt, was ein Abgleich übertrüge – die Zusammenfassung und die ersten Dateien – und fragt, ob er beginnen soll. <c>null</c> bei
    /// Abbruch; sonst, ob vorher gelöscht wird, was nur am Ziel liegt. Das Kästchen dafür ist nie vorgewählt, und was gelöscht würde,
    /// steht darunter.
    /// </summary>
    /// <remarks>Geht nach dem Vergleichen auf (das dauern kann) – wie jede Frage, die von selbst kommt, mit der Pause zu Beginn.</remarks>
    public async Task<bool?> ConfirmSyncAsync(Window window, SyncPlan plan)
        => await ShowAsync(() => Paused(SyncPlanDialog(plan)), window, null, CancellationToken.None) as bool?;

    private static FormDialog SyncPlanDialog(SyncPlan plan)
    {
        const int Listed = 200;
        static SelectableTextBlock Lines(IEnumerable<string> lines, int count)
        {
            var shown = lines.Take(Listed).ToList();
            if (count > Listed)
            {
                shown.Add(L.Get("SyncMore", count - Listed));
            }

            return new SelectableTextBlock { Text = string.Join('\n', shown), FontFamily = new FontFamily("monospace"), FontSize = 12 };
        }

        var panel = new StackPanel { Spacing = 12, MaxWidth = 500 };
        panel.Children.Add(new TextBlock { Text = SftpBrowserViewModel.Describe(plan), TextWrapping = TextWrapping.Wrap });
        if (plan.Items.Count > 0)
        {
            var items = Lines(plan.Items.Select(item => item.IsNew ? $"{Shown(item.RelativePath)}  ({L.Get("SyncNew")})" : Shown(item.RelativePath)), plan.Items.Count);
            AutomationProperties.SetName(items, L.Get("SyncTitle"));
            panel.Children.Add(new ScrollViewer { MaxHeight = 260, Content = items });
        }

        CheckBox? delete = null;
        if (plan.Extra.Count > 0)
        {
            var text = plan.Direction == SyncDirection.Upload ? L.Get("SyncDeleteRemote", plan.Extra.Count) : L.Get("SyncDeleteLocal", plan.Extra.Count);
            delete = new CheckBox { Name = "DeleteExtraBox", IsChecked = false, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetName(delete, text);
            panel.Children.Add(delete);
            var extra = Lines(plan.Extra.Select(item => Shown(item.RelativePath)), plan.Extra.Count);
            extra.Bind(TextBlock.ForegroundProperty, extra.GetResourceObservable("TextFillColorSecondaryBrush"));
            AutomationProperties.SetName(extra, text);
            panel.Children.Add(new ScrollViewer { MaxHeight = 120, Content = extra });
        }

        // Nichts zu übertragen und nichts zu löschen: nur „Schließen“. Ohne etwas zu übertragen geht „Übertragen“ nur mit dem Kästchen.
        var start = plan.Items.Count > 0 || delete is not null ? (L.Get("SyncStart"), () => (object?)(delete?.IsChecked == true)) : ((string, Func<object?>)?)null;
        var dialog = new FormDialog(L.Get("SyncTitle"), new ScrollViewer { Content = panel, MaxHeight = 520 }, start) { CanConfirm = plan.Items.Count > 0 };
        delete?.IsCheckedChanged += (_, _) => dialog.CanConfirm = plan.Items.Count > 0 || delete.IsChecked == true;
        return dialog;
    }

    private static TextBlock Message(string text) => new() { Text = Shown(text), TextWrapping = TextWrapping.Wrap, MaxWidth = 500 };

    private static TextBlock Hint(string text)
    {
        var hint = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new(0, 8, 0, 4) };
        hint.Bind(TextBlock.ForegroundProperty, hint.GetResourceObservable("TextFillColorSecondaryBrush"));
        return hint;
    }

    // Text vom Server oder von der Platte: ohne Steuerzeichen und nie unbegrenzt lang.
    private static string Shown(string text)
    {
        var visible = Format.VisibleText(text);
        return visible.Length > MostShown ? visible[..MostShown] + "…" : visible;
    }
}
