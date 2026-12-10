using NexusSSH.Core.Localization;

namespace NexusSSH.Core.ViewModels;

// Ob sich Passwörter speichern lassen. Unter Windows immer; unter Linux hängt es am Schlüsselbund des Desktops.
public sealed partial class ShellViewModel
{
    /// <summary>Ob gespeicherte Passwörter das Programmende überstehen.</summary>
    public bool SecretsPersistent => _backend.SecretsPersistent;

    /// <summary>Warum „Passwort speichern“ abgeschaltet ist; <c>null</c>, solange es das nicht ist.</summary>
    public string? SecretsNotKept => SecretsPersistent ? null : L.Get("SecretsNotKept");

    private void OnSecretsPersistentChanged()
    {
        OnPropertyChanged(nameof(SecretsPersistent));
        OnPropertyChanged(nameof(SecretsNotKept));
    }
}
