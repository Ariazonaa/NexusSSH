namespace NexusSSH.Linux.Interop;

/// <summary>
/// ibus und tote Tasten in den Feldern der App (X11). Avalonia gibt jede Taste zuerst der eingebauten Methode von Xlib und erst dann
/// der Eingabemethode über D-Bus. Fragt es ibus, öffnet es Xlib ohne Eingabemethode (<c>@im=none</c>) – Xlib setzt dann aber aus
/// seiner Compose-Tabelle selbst zusammen: Aus „^“ und „a“ macht es „â“ und reicht es als Taste ohne Code und ohne Zeichen weiter,
/// ibus sieht nur diese, meldet sie als erledigt, und Avalonia verwirft sie samt Text (Avalonia #18596, #23155; aus
/// <c>xâéàx</c> wird <c>xx</c>). Bekommt Xlib beim Öffnen eine leere Tabelle (<c>XCOMPOSEFILE=/dev/null</c>), setzt es nichts
/// zusammen, die tote Taste geht roh an ibus, und ibus setzt sie zusammen wie in jedem anderen Programm – samt Compose-Folgen und
/// Eingabemethoden wie Pinyin (im Debian-Gast unter Xfce: <c>xâéàx © 你好</c> in einem Textfeld).
/// <para>
/// Die Tabelle liest libX11 einmal, wenn Avalonia die Plattform einrichtet (<c>XOpenIM</c>). Die Variable gilt deshalb nur so lange
/// (<see cref="QuietCompose"/>) und ist danach wieder, wie sie war – sonst erbten sie die Shell im lokalen Terminal und alles, was
/// sie startet. fcitx hat den Fehler nicht und bleibt, wie es ist.
/// </para>
/// </summary>
internal static class AvaloniaIme
{
    private const string Ibus = "ibus";
    private const string ComposeFile = "XCOMPOSEFILE";

    // Was Avalonia über D-Bus kennt (X11DBusImeHelper).
    private static readonly string[] Known = ["fcitx", "fcitx5", Ibus];

    /// <summary>Ob Xlib für das Einrichten eine leere Compose-Tabelle bekommt: nur, wenn Avalonia ibus fragen wird.</summary>
    /// <param name="environment">Liest eine Variable der Umgebung.</param>
    internal static bool QuietsCompose(Func<string, string?> environment) => Chosen(environment) == Ibus;

    /// <summary>
    /// Gibt Xlib bis zum <see cref="IDisposable.Dispose"/> eine leere Compose-Tabelle, wenn Avalonia ibus fragen wird; sonst
    /// geschieht nichts. Vor dem Einrichten der Plattform rufen, danach freigeben.
    /// </summary>
    /// <param name="environment">Liest eine Variable der Umgebung.</param>
    public static IDisposable QuietCompose(Func<string, string?> environment)
    {
        if (!QuietsCompose(environment))
        {
            return new Restore(null, quiet: false);
        }

        var before = NativeEnvironment.Get(ComposeFile);
        NativeEnvironment.Set(ComposeFile, "/dev/null");
        return new Restore(before, quiet: true);
    }

    /// <summary>Was Avalonia 12 über D-Bus nähme, in seiner Reihenfolge; <c>null</c>: keine.</summary>
    internal static string? Chosen(Func<string, string?> environment)
    {
        foreach (var name in (string[])["AVALONIA_IM_MODULE", "GTK_IM_MODULE", "QT_IM_MODULE"])
        {
            var value = environment(name);
            if (value == "none")
            {
                return null;
            }

            if (value is not null && Known.Contains(value))
            {
                return value;
            }
        }

        // XMODIFIERS=@im=ibus, auch mit weiteren Angaben dahinter (@im=ibus@…).
        if (environment("XMODIFIERS") is { } modifiers && modifiers.IndexOf("@im=", StringComparison.Ordinal) is var at and >= 0)
        {
            var rest = modifiers[(at + "@im=".Length)..];
            var name = rest.IndexOf('@', StringComparison.Ordinal) is var end and >= 0 ? rest[..end] : rest;
            return Known.Contains(name) ? name : null;
        }

        return null;
    }

    // Stellt die Variable wieder her, wie libc sie vorher hatte; einmal.
    private sealed class Restore(string? before, bool quiet) : IDisposable
    {
        private bool _done = !quiet;

        public void Dispose()
        {
            if (_done)
            {
                return;
            }

            _done = true;
            if (before is null)
            {
                NativeEnvironment.Clear(ComposeFile);
            }
            else
            {
                NativeEnvironment.Set(ComposeFile, before);
            }
        }
    }
}
