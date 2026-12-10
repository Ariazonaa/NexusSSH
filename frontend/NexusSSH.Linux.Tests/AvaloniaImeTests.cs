using NexusSSH.Linux.Interop;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Fragt Avalonia ibus über D-Bus, bekommt Xlib beim Einrichten eine leere Compose-Tabelle – sonst setzte Xlib tote Tasten selbst
/// zusammen, und Avalonia verlöre sie (<see cref="AvaloniaIme"/>). Nur so lange, danach ist die Variable wieder, wie sie war. Die
/// Umgebung für die Wahl ist nachgestellt, nie die des Rechners.
/// </summary>
public sealed class AvaloniaImeTests
{
    private const string ComposeFile = "XCOMPOSEFILE";

    // "NAME=wert;NAME=wert"
    private static Func<string, string?> Environment(string set)
    {
        var pairs = set.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
        return name => pairs.GetValueOrDefault(name);
    }

    [Theory]
    // GNOME (Wayland und X11): nur XMODIFIERS.
    [InlineData("XMODIFIERS=@im=ibus")]
    // Xfce mit im-config: alle drei.
    [InlineData("XMODIFIERS=@im=ibus;GTK_IM_MODULE=ibus;QT_IM_MODULE=ibus")]
    [InlineData("XMODIFIERS=@im=ibus@foo")]
    // xim kennt Avalonia über D-Bus nicht und nimmt dann XMODIFIERS.
    [InlineData("GTK_IM_MODULE=xim;XMODIFIERS=@im=ibus")]
    [InlineData("GTK_IM_MODULE=ibus")]
    [InlineData("AVALONIA_IM_MODULE=ibus;XMODIFIERS=@im=ibus")]
    // Die Sprache spielt keine Rolle mehr: Tote Tasten und Pinyin gehen beide.
    [InlineData("LANG=zh_CN.UTF-8;XMODIFIERS=@im=ibus")]
    [InlineData("LANG=de_DE.UTF-8;XMODIFIERS=@im=ibus")]
    public void With_ibus_Xlib_composes_nothing_while_Avalonia_starts(string set)
    {
        Assert.Equal("ibus", AvaloniaIme.Chosen(Environment(set)));
        Assert.True(AvaloniaIme.QuietsCompose(Environment(set)));
    }

    [Theory]
    // sway ohne Eingabemethode.
    [InlineData("")]
    [InlineData("XMODIFIERS=@im=fcitx;GTK_IM_MODULE=fcitx")]
    [InlineData("QT_IM_MODULE=fcitx5;XMODIFIERS=@im=ibus")]
    [InlineData("GTK_IM_MODULE=none;XMODIFIERS=@im=ibus")]
    [InlineData("XMODIFIERS=@im=SCIM")]
    public void Everything_else_stays_as_Xlib_and_Avalonia_choose(string set)
        => Assert.False(AvaloniaIme.QuietsCompose(Environment(set)));

    [Fact]
    public void The_variable_is_as_before_afterwards_and_only_libc_sees_it_meanwhile()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var before = NativeEnvironment.Get(ComposeFile);
        try
        {
            NativeEnvironment.Set(ComposeFile, "/home/nx/.XCompose");
            using (AvaloniaIme.QuietCompose(Environment("XMODIFIERS=@im=ibus")))
            {
                Assert.Equal("/dev/null", NativeEnvironment.Get(ComposeFile));
            }

            Assert.Equal("/home/nx/.XCompose", NativeEnvironment.Get(ComposeFile));

            NativeEnvironment.Clear(ComposeFile);
            var compose = AvaloniaIme.QuietCompose(Environment("GTK_IM_MODULE=ibus"));
            Assert.Equal("/dev/null", NativeEnvironment.Get(ComposeFile));
            compose.Dispose();
            compose.Dispose();
            Assert.Null(NativeEnvironment.Get(ComposeFile));

            // Ohne ibus bleibt sie unberührt.
            using (AvaloniaIme.QuietCompose(Environment("XMODIFIERS=@im=fcitx")))
            {
                Assert.Null(NativeEnvironment.Get(ComposeFile));
            }
        }
        finally
        {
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
