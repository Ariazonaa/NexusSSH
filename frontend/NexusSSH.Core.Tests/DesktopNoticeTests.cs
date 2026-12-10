using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

/// <summary>Ein Hinweis des Desktops zeigt Text vom Server als Text: kein Markup, kein Link, keine Steuerzeichen, begrenzt.</summary>
public sealed class DesktopNoticeTests
{
    private const char Joiner = '⁠';

    private static string Plain(string text) => text.Replace(Joiner.ToString(), string.Empty, StringComparison.Ordinal);

    [Fact]
    public void Markup_from_a_server_arrives_masked_where_the_service_reads_markup()
    {
        const string Evil = "<b>fett</b> <a href=\"file:///etc/passwd\">hier</a> &amp; <img src=x>";

        var body = DesktopNotice.Body(Evil, markup: true);

        Assert.DoesNotContain('<', body);
        Assert.DoesNotContain('>', body);
        Assert.Equal(
            "&lt;b&gt;fett&lt;/b&gt; &lt;a href=\"file:///etc/passwd\"&gt;hier&lt;/a&gt; &amp;amp; &lt;img src=x&gt;",
            Plain(body));
    }

    [Fact]
    public void Without_markup_the_text_stays_as_it_is()
        => Assert.Equal("<b>a & b</b>", Plain(DesktopNotice.Body("<b>a & b</b>", markup: false)));

    // Manche Dienste machen aus einer Adresse im Text selbst einen Link (GNOME Shell: Schema://, www., name.tld/). Ein Zeichen ohne
    // Breite vor jedem Punkt und Schrägstrich lässt den Text, wie er aussieht, und nimmt ihnen das Muster.
    [Theory]
    [InlineData("siehe https://evil.example/x")]
    [InlineData("www.evil.example")]
    [InlineData("evil.example/path")]
    [InlineData("smb://nas/share")]
    [InlineData("mailto:root@evil.example")]
    public void An_address_in_the_text_does_not_become_a_link(string text)
    {
        foreach (var shown in new[] { DesktopNotice.Body(text, markup: true), DesktopNotice.Body(text, markup: false), DesktopNotice.Summary(text) })
        {
            // dunst sucht auch nach mailto: und nach Adressen mit @.
            Assert.DoesNotContain("mailto:", shown, StringComparison.Ordinal);
            Assert.DoesNotMatch("[a-z0-9]@[a-z0-9]", shown);
            Assert.DoesNotContain("://", shown, StringComparison.Ordinal);
            Assert.DoesNotContain("www.", shown, StringComparison.Ordinal);
            Assert.DoesNotMatch(@"[a-z0-9]\.[a-z]", shown);
            Assert.Equal(text, Plain(shown));
        }
    }

    [Fact]
    public void Control_characters_and_turned_writing_are_gone()
    {
        var shown = Plain(DesktopNotice.Summary("ok\u001b[31m‮txt.exe\u0007"));
        Assert.Equal("ok[31mtxt.exe", shown);

        Assert.Equal("ab", Plain(DesktopNotice.Body("a\u0007b", markup: false)));
    }

    [Fact]
    public void The_summary_is_one_line_and_the_body_keeps_a_few()
    {
        Assert.DoesNotContain('\n', DesktopNotice.Summary("eins\nzwei"));
        Assert.Equal("eins zwei", Plain(DesktopNotice.Summary("eins\nzwei")));

        var body = Plain(DesktopNotice.Body("1\n2\n3\n4\n5\n6", markup: false));
        Assert.Equal(["1", "2", "3", "4"], body.Split('\n'));
    }

    [Fact]
    public void Long_text_is_cut()
    {
        var summary = Plain(DesktopNotice.Summary(new string('x', 10_000)));
        var body = Plain(DesktopNotice.Body(new string('y', 100_000), markup: true));

        Assert.True(summary.Length <= DesktopNotice.MaxSummary, summary.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.EndsWith("…", summary, StringComparison.Ordinal);
        Assert.True(body.Length <= DesktopNotice.MaxBody, body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.EndsWith("…", body, StringComparison.Ordinal);
    }

    // Gekürzt wird vor dem Maskieren: Sonst bliebe von „&lt;“ ein halbes „&l“ stehen, das der Dienst als kaputtes Markup verwirft.
    [Fact]
    public void Cutting_never_breaks_a_masked_character()
    {
        var body = Plain(DesktopNotice.Body(new string('<', 1000), markup: true));

        Assert.Matches("^(&lt;)+…$", body);
    }
}
