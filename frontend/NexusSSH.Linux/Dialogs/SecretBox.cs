using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;

namespace NexusSSH.Linux.Dialogs;

/// <summary>
/// Ein Feld für etwas, das niemand mitlesen soll. Es geht an keine Eingabemethode (sie böte an, was getippt wird, und merkte es
/// sich; tote Tasten und AltGr gehen ohne sie), in keine Zwischenablage und in keine Liste zum Rückgängigmachen – und nicht auf den
/// Bus für Barrierefreiheit: Das Feld von Avalonia nennt dort seinen Text, auch den verdeckten, jedem Programm, das zuhört.
/// </summary>
internal sealed class SecretBox : TextBox
{
    /// <summary>Was statt eines Zeichens zu sehen ist.</summary>
    public const char Mask = '●';

    public SecretBox()
    {
        PasswordChar = Mask;
        IsUndoEnabled = false;
        MaxLength = 16 * 1024;
        InputMethod.SetIsInputMethodEnabled(this, false);
        TextInputOptions.SetContentType(this, TextInputContentType.Password);
        TextInputOptions.SetIsSensitive(this, true);
        TextInputOptions.SetShowSuggestions(this, false);
        TextInputOptions.SetAutoCapitalization(this, false);
    }

    protected override Type StyleKeyOverride => typeof(TextBox);

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private static string Masked(string? text) => new(Mask, text?.Length ?? 0);

    private sealed class Peer : ControlAutomationPeer, IValueProvider
    {
        private readonly SecretBox _box;

        public Peer(SecretBox box)
            : base(box)
        {
            _box = box;
            box.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextProperty)
                {
                    RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, Masked(e.OldValue as string), Masked(e.NewValue as string));
                }
            };
        }

        public bool IsReadOnly => _box.IsReadOnly;

        public string Value => Masked(_box.Text);

        public void SetValue(string? value) => _box.Text = value;

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;
    }
}
