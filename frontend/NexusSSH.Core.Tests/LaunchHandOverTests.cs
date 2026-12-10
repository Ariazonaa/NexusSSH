using System.Buffers.Binary;
using System.Text;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

/// <summary>Was ein zweiter Start der laufenden App schickt: nur, was auch auf der Kommandozeile gälte, und nie mehr als die Grenze.</summary>
public sealed class LaunchHandOverTests
{
    private static bool RoundTrip(IReadOnlyList<string> arguments, out LaunchRequest? request)
    {
        var message = LaunchHandOver.Encode(arguments);
        Assert.NotNull(message);
        var length = LaunchHandOver.Length(message.AsSpan(0, 4));
        Assert.Equal(message.Length - 4, length);
        return LaunchHandOver.Read(message.AsSpan(4), out request);
    }

    [Fact]
    public void A_link_arrives_as_the_same_target()
    {
        Assert.True(RoundTrip(["ssh://deploy@build.example:2222"], out var request));

        Assert.Equal(new QuickTarget("deploy", "build.example", 2222), request!.Target);
        Assert.True(request.FromLink);
    }

    [Fact]
    public void A_start_without_arguments_only_asks_the_app_to_show_itself()
    {
        Assert.True(RoundTrip([], out var request));
        Assert.Null(request);
    }

    [Fact]
    public void Switches_alone_ask_for_nothing()
    {
        Assert.False(RoundTrip(["--no-activate"], out var request));
        Assert.Null(request);
    }

    [Fact]
    public void A_line_break_inside_an_argument_smuggles_no_open_switch_in()
    {
        // Auf der Kommandozeile ist das ein Schalter, den die App nicht kennt – drüben darf daraus kein `--open` werden, das ohne Frage
        // einen gespeicherten Server öffnet.
        Assert.Null(LaunchRequest.FromArguments(["-x\n--open\nweb01"]));

        Assert.False(RoundTrip(["-x\n--open\nweb01"], out var request));
        Assert.Null(request);
    }

    [Fact]
    public void The_jump_list_switch_still_arrives()
    {
        Assert.True(RoundTrip(["--open", "web01"], out var request));
        Assert.Equal("web01", request!.ProfileId);
    }

    [Fact]
    public void A_message_over_the_limit_is_neither_sent_nor_read()
    {
        Assert.Null(LaunchHandOver.Encode([new string('a', LaunchHandOver.MaxBytes) + "@build.example"]));

        var head = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(head, LaunchHandOver.MaxBytes + 1);
        Assert.Null(LaunchHandOver.Length(head));
        BinaryPrimitives.WriteInt32LittleEndian(head, -1);
        Assert.Null(LaunchHandOver.Length(head));
        BinaryPrimitives.WriteInt32LittleEndian(head, LaunchHandOver.MaxBytes);
        Assert.Equal(LaunchHandOver.MaxBytes, LaunchHandOver.Length(head));
    }

    [Fact]
    public void Broken_text_and_too_many_arguments_ask_for_nothing()
    {
        Assert.False(LaunchHandOver.Read([0xC3, 0x28], out _));

        // Vorneweg das (leere) Zeichen des Desktops für diesen Start.
        var many = "\0" + string.Join('\0', Enumerable.Repeat("--x", (LaunchRequest.MaxArguments * 2) + 1)) + "\0deploy@build.example";
        Assert.False(LaunchHandOver.Read(Encoding.UTF8.GetBytes(many), out _));
    }

    // --- Das Zeichen, mit dem der Desktop den Start verfolgt (DESKTOP_STARTUP_ID, XDG_ACTIVATION_TOKEN) ---

    [Fact]
    public void The_startup_token_travels_with_the_arguments()
    {
        const string Token = "gnome-shell/NexusSSH/2481-3-host_TIME123456";
        var message = LaunchHandOver.Encode(["ssh://deploy@build.example"], Token)!;

        Assert.True(LaunchHandOver.Read(message.AsSpan(4), out var request, out var token));
        Assert.Equal(Token, token);
        Assert.Equal("build.example", request!.Target!.Host);
    }

    [Fact]
    public void A_start_without_arguments_still_hands_over_its_token()
    {
        var message = LaunchHandOver.Encode([], "kwin-7f3a")!;

        Assert.True(LaunchHandOver.Read(message.AsSpan(4), out var request, out var token));
        Assert.Null(request);
        Assert.Equal("kwin-7f3a", token);
    }

    // Auch wenn die Argumente nichts verlangen: Der Desktop soll erfahren, dass der Start angekommen ist.
    [Fact]
    public void The_token_arrives_even_when_the_arguments_ask_for_nothing()
    {
        var message = LaunchHandOver.Encode(["--no-activate"], "kwin-7f3a")!;

        Assert.False(LaunchHandOver.Read(message.AsSpan(4), out _, out var token));
        Assert.Equal("kwin-7f3a", token);
    }

    // Das Zeichen geht in eine Nachricht an den X-Server ("remove: ID=…"): Leerzeichen, Anführungszeichen und Rückstriche würden dort
    // maskiert, Steuerzeichen und Nicht-ASCII haben dort nichts zu suchen.
    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("a\"b")]
    [InlineData("a\\b")]
    [InlineData("a\nb")]
    [InlineData("ä")]
    public void A_strange_token_is_dropped_but_the_start_counts(string strange)
    {
        Assert.Null(LaunchHandOver.StartupToken(strange));

        var message = LaunchHandOver.Encode(["--open", "web01"], strange)!;
        Assert.True(LaunchHandOver.Read(message.AsSpan(4), out var request, out var token));
        Assert.Null(token);
        Assert.Equal("web01", request!.ProfileId);
    }

    [Fact]
    public void A_token_over_its_limit_is_dropped()
    {
        Assert.Equal("x", LaunchHandOver.StartupToken("x"));
        Assert.NotNull(LaunchHandOver.StartupToken(new string('x', LaunchHandOver.MaxTokenLength)));
        Assert.Null(LaunchHandOver.StartupToken(new string('x', LaunchHandOver.MaxTokenLength + 1)));
    }

    [Fact]
    public void Under_linux_the_case_of_the_data_folder_counts()
    {
        Assert.NotEqual(LaunchHandOver.Key("/home/a/Data", SystemKind.Linux), LaunchHandOver.Key("/home/a/data", SystemKind.Linux));
        Assert.Equal(LaunchHandOver.Key(@"C:\Users\a\Data", SystemKind.Windows), LaunchHandOver.Key(@"c:\users\a\data", SystemKind.Windows));
        Assert.Equal(LaunchHandOver.Key("/home/a/Data", SystemKind.Linux), LaunchHandOver.Key("/home/a/Data", SystemKind.Linux));
        Assert.Matches("^[0-9a-f]{24}$", LaunchHandOver.Key("/home/a/Data", SystemKind.Linux));
    }

    [Fact]
    public void A_trailing_separator_names_the_same_data_folder()
    {
        Assert.Equal(LaunchHandOver.Key("/home/a/data", SystemKind.Linux), LaunchHandOver.Key("/home/a/data/", SystemKind.Linux));
        Assert.Equal(LaunchHandOver.Key(@"C:\Users\a\data", SystemKind.Windows), LaunchHandOver.Key(@"C:\Users\a\data\", SystemKind.Windows));
        Assert.NotEqual(LaunchHandOver.Key("/", SystemKind.Linux), LaunchHandOver.Key("/home", SystemKind.Linux));
    }
}
