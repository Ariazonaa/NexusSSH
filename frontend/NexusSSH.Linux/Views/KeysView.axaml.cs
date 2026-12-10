using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Models;
using NexusSSH.Core.ViewModels;
using NexusSSH.Linux.Dialogs;

namespace NexusSSH.Linux.Views;

/// <summary>Die eigenen Schlüsseldateien. Gelesen wird die Liste, wenn die Seite aufgeht (<see cref="ShellViewModel.HomePage"/>) – hier nur gezeigt.</summary>
public sealed partial class KeysView : UserControl
{
    private readonly ShellViewModel _shell;
    private readonly DialogService _dialogs;

    internal KeysView(ShellViewModel shell, DialogService dialogs)
    {
        InitializeComponent();
        (_shell, _dialogs) = (shell, dialogs);
        DataContext = shell;
        RefreshKeysButton.Click += (_, _) => shell.LoadKeyFiles();
        AddHandler(Button.ClickEvent, OnClicked);
        ManagePages.KeepFocus(this, KeysList, () => FocusFirst());
        shell.KeyFiles.CollectionChanged += OnKeysChanged;
        ShowKeys();
    }

    // Nach dem Dialog steht der Fokus wieder auf der Seite – auch, wenn die Zeile fort ist, aus der er kam.
    private async Task AfterAsync(Task dialog)
    {
        try
        {
            await dialog;
        }
        finally
        {
            ManagePages.Refocus(this, FocusFirst);
        }
    }

    /// <summary>Der erste Knopf des ersten Schlüssels, sonst „Neu einlesen“.</summary>
    internal bool FocusFirst()
        => ManagePages.FocusFirst(this, KeysList.ContainerFromIndex(0)?.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.IsEffectivelyVisible), RefreshKeysButton);

    internal void Release() => _shell.KeyFiles.CollectionChanged -= OnKeysChanged;

    private void OnKeysChanged(object? sender, NotifyCollectionChangedEventArgs e) => ShowKeys();

    private void ShowKeys()
    {
        var any = _shell.KeyFiles.Count > 0;
        NoKeysText.IsVisible = !any;
        KeysList.IsVisible = any;
    }

    private void OnClicked(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { Tag: KeyFile key } button)
        {
            return;
        }

        e.Handled = true;
        switch (button.Name)
        {
            case "KeyCopy":
                _ = CopyAsync(key);
                break;

            case "KeyPassphrase" when ManagePages.Owner(this) is { } window:
                _ = AfterAsync(_dialogs.ChangeKeyPassphraseAsync(window, key, (passphrase, next) => _shell.ChangeKeyPassphraseAsync(key, passphrase, next)));
                break;

            case "KeyConvert" when ManagePages.Owner(this) is { } window:
                _ = AfterAsync(_dialogs.ConvertKeyAsync(window, key, (passphrase, name) => _shell.ConvertKeyAsync(key, passphrase, name)));
                break;
        }
    }

    // Nur der öffentliche Teil – die Zeile, die in authorized_keys eines Servers gehört.
    private async Task CopyAsync(KeyFile key)
    {
        if (key.PublicKey.Length > 0 && await ManagePages.CopyAsync(this, key.PublicKey))
        {
            _shell.Log(L.Get("LogKeyPublicCopied", key.Name));
        }
    }
}
