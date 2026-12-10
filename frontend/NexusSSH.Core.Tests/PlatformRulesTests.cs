using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;
using NexusSSH.Core.Settings;
using NexusSSH.Core.Terminals;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Regeln je System, die kein Text sind: Editor und Programme, Schriften, Zwischenablage, Ordner. Das System kommt als
/// Wert, Systemaufrufe als Funktion – beide Zweige laufen auf jedem Rechner.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class PlatformRulesTests
{
    private static string? Nothing(string name) => null;

    private static string? Never(string name) => throw new InvalidOperationException("looked for " + name);

    // Schriften

    [Fact]
    public void Each_system_has_its_own_terminal_fonts_and_its_own_default()
    {
        Assert.Equal(["Cascadia Mono", "Cascadia Code", "Consolas", "Lucida Console", "Courier New"], TerminalThemes.FontsOf(SystemKind.Windows));
        Assert.Equal(
            ["DejaVu Sans Mono", "Noto Sans Mono", "Liberation Mono", "Ubuntu Mono", "JetBrains Mono", "Fira Code"],
            TerminalThemes.FontsOf(SystemKind.Linux));

        Assert.Equal("Cascadia Mono", TerminalThemes.Font("a, url(http://example.org)", SystemKind.Windows));
        Assert.Equal("DejaVu Sans Mono", TerminalThemes.Font("a, url(http://example.org)", SystemKind.Linux));
        Assert.Equal("DejaVu Sans Mono", TerminalThemes.Font(null, SystemKind.Linux));
    }

    [Fact]
    public void The_list_for_the_settings_is_one_real_list_of_the_running_system()
    {
        Assert.Same(TerminalThemes.FontsOf(HostSystem.Current), TerminalThemes.Fonts);
        Assert.Same(TerminalThemes.Fonts, TerminalThemes.Fonts);
        Assert.All([SystemKind.Windows, SystemKind.Linux], system => Assert.IsType<List<string>>(TerminalThemes.FontsOf(system)));
        Assert.Equal(TerminalThemes.Fonts[0], new AppSettings().TerminalFont);
    }

    [Theory]
    [InlineData("Cascadia Mono", SystemKind.Linux)]
    [InlineData("DejaVu Sans Mono", SystemKind.Windows)]
    public void A_font_taken_along_from_the_other_system_stays_and_falls_back_to_a_monospaced_one(string font, SystemKind system)
    {
        Assert.Equal(font, TerminalThemes.Font(font, system));
        Assert.Equal(font, new AppSettings { TerminalFont = font }.Sanitize().TerminalFont);

        // Fehlt sie auf dem Rechner, greift die Festbreitenschrift dahinter – in der Seite und in der Zwischenablage.
        var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sources", "App", "Assets", "terminal", "terminal.js"));
        Assert.Contains("""fontFamily = `"${message.fontFamily}", "Cascadia Mono", Consolas, monospace`""", page, StringComparison.Ordinal);
        Assert.Contains($"font-family:'{font}',Consolas,monospace", RichCopy.Html([new("x", null, null, false, false, false)], font, 14, "#cccccc", "#000000"), StringComparison.Ordinal);
    }

    // Zwischenablage

    [Fact]
    public void Html_for_the_clipboard_has_the_head_of_windows_only_there()
    {
        const string Fragment = "<div>漢字 ä</div>";

        Assert.StartsWith("Version:0.9\r\nStartHTML:", Encoding.UTF8.GetString(RichCopy.ClipboardHtml(Fragment, SystemKind.Windows)), StringComparison.Ordinal);
        Assert.Equal(
            "<html><head><meta charset=\"utf-8\"></head><body>" + Fragment + "</body></html>",
            Encoding.UTF8.GetString(RichCopy.ClipboardHtml(Fragment, SystemKind.Linux)));
    }

    // Ordner

    // Wohin geholte Dateien kommen, prüft AppStartRulesTests.

    [Fact]
    public void The_data_folder_is_an_absolute_path_even_where_its_parent_does_not_exist_yet()
    {
        Assert.Equal(Environment.SpecialFolderOption.None, AppDataLocation.FolderOption(SystemKind.Windows));
        Assert.Equal(Environment.SpecialFolderOption.DoNotVerify, AppDataLocation.FolderOption(SystemKind.Linux));
        Assert.True(Path.IsPathFullyQualified(AppDataLocation.Root));
    }

    // Programme suchen

    [Fact]
    public void A_program_is_looked_up_only_in_absolute_folders_of_the_path()
    {
        var asked = new List<string>();
        bool Record(string path)
        {
            asked.Add(path);
            return false;
        }

        // Leer, „.“, „..“ und alles Relative meinen den aktuellen Ordner – der darf den Editor nicht stellen.
        Assert.Null(ProgramFinder.OnPath("kate", ":.:..:bin:./bin:~/bin:/usr/local/bin/::/usr/bin:", Record));
        Assert.Equal(["/usr/local/bin/kate", "/usr/bin/kate"], asked);

        Assert.Equal("/b/kate", ProgramFinder.OnPath("kate", "/a:/b:/c", path => path is "/b/kate" or "/c/kate"));
        Assert.Equal("/kate", ProgramFinder.OnPath("kate", "/", path => path == "/kate"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../kate")]
    [InlineData("./kate")]
    [InlineData("sub/kate")]
    [InlineData("/usr/bin/kate")]
    [InlineData("ka\0te")]
    public void What_is_not_a_bare_name_is_not_looked_up(string name)
        => Assert.Null(ProgramFinder.OnPath(name, "/usr/bin", _ => true));

    [Fact]
    public void Without_a_path_nothing_is_found()
    {
        Assert.Null(ProgramFinder.OnPath("kate", null, _ => true));
        Assert.Null(ProgramFinder.OnPath("kate", string.Empty, _ => true));
    }

    [Fact]
    public void What_is_not_there_and_a_folder_are_no_programs()
    {
        using var folder = new TempFolder();
        var file = Path.Combine(folder.Path, "editor");
        Assert.False(ProgramFinder.IsProgram(file));
        Assert.False(ProgramFinder.IsProgram(folder.Path));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_program_is_a_file_that_may_be_run_and_a_link_is_what_it_leads_to()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Das Ausführen-Recht und Verweise für jeden gibt es nur unter Unix");

        using var folder = new TempFolder();
        var file = Path.Combine(folder.Path, "editor");
        File.WriteAllText(file, "#!/bin/sh\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var link = Path.Combine(folder.Path, "link");
        File.CreateSymbolicLink(link, file);
        var second = Path.Combine(folder.Path, "second");
        File.CreateSymbolicLink(second, link);
        Assert.False(ProgramFinder.IsProgram(file));
        Assert.False(ProgramFinder.IsProgram(second));

        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.True(ProgramFinder.IsProgram(file));
        Assert.True(ProgramFinder.IsProgram(second));

        File.Delete(file);
        Assert.False(ProgramFinder.IsProgram(second));
    }

    // Editor

    [Fact]
    public void Windows_without_an_editor_chosen_takes_its_own_and_looks_nowhere()
    {
        Assert.Equal("notepad.exe", EditorChoice.Editor(null, SystemKind.Windows, Never));
        Assert.Equal("notepad.exe", EditorChoice.Editor(" ", SystemKind.Windows, Never));
        Assert.Equal(@"C:\tools\edit.exe", EditorChoice.Editor(@"C:\tools\edit.exe", SystemKind.Windows, Never));
        Assert.Equal("code", EditorChoice.Editor("code", SystemKind.Windows, Never));
        Assert.Equal(@"tools\edit.exe", EditorChoice.Editor(@"tools\edit.exe", SystemKind.Windows, Never));
    }

    [Fact]
    public void Linux_takes_the_first_known_editor_it_finds_in_the_order_of_the_list()
    {
        var asked = new List<string>();
        string? Find(string name)
        {
            asked.Add(name);
            return name is "kwrite" or "gedit" ? "/usr/bin/" + name : null;
        }

        Assert.Equal("/usr/bin/kwrite", EditorChoice.Editor(string.Empty, SystemKind.Linux, Find));
        Assert.Equal(["gnome-text-editor", "kate", "kwrite"], asked);
        Assert.Equal(["gnome-text-editor", "kate", "kwrite", "mousepad", "xed", "gedit"], EditorChoice.LinuxEditors);
        Assert.Null(EditorChoice.Editor(null, SystemKind.Linux, Nothing));
    }

    [Fact]
    public void Linux_starts_a_chosen_editor_by_its_full_path_or_by_a_name_on_the_path_but_nothing_relative()
    {
        Assert.Equal("/opt/zed/bin/zed", EditorChoice.Editor(" /opt/zed/bin/zed ", SystemKind.Linux, Never));
        Assert.Equal("/usr/bin/code", EditorChoice.Editor("code", SystemKind.Linux, name => "/usr/bin/" + name));
        Assert.Null(EditorChoice.Editor("code", SystemKind.Linux, Nothing));

        // Die Suche kennt nur bloße Namen; was am aktuellen Ordner hinge, kommt nicht durch.
        static string? OnPath(string name) => ProgramFinder.OnPath(name, "/usr/bin", _ => true);
        Assert.Null(EditorChoice.Editor("./code", SystemKind.Linux, OnPath));
        Assert.Null(EditorChoice.Editor("bin/code", SystemKind.Linux, OnPath));
    }

    [Theory]
    [InlineData(SystemKind.Linux, "", "/usr/bin/gnome-text-editor")]
    [InlineData(SystemKind.Linux, "code", "/usr/bin/code")]
    [InlineData(SystemKind.Windows, "", "notepad.exe")]
    [InlineData(SystemKind.Windows, "code", "code")]
    public void The_file_is_one_argument_of_the_editor_and_never_started_itself(SystemKind system, string chosen, string program)
    {
        using var folder = new TempFolder();

        // Was eine Shell läse, ist hier ein Name wie jeder andere.
        var file = Path.Combine(folder.Path, "a b;$(touch x)&.desktop");
        File.WriteAllText(file, "x");
        var started = new List<ProcessStartInfo>();
        bool Start(ProcessStartInfo info)
        {
            started.Add(info);
            return true;
        }

        var host = new ProcessEditorHost(() => chosen, null, system, name => "/usr/bin/" + name, Start);

        Assert.True(host.HasEditor);
        Assert.True(host.Launch(file));
        var info = Assert.Single(started);
        Assert.Equal((program, false, string.Empty), (info.FileName, info.UseShellExecute, info.Arguments));
        Assert.Equal([file], info.ArgumentList);
    }

    [Fact]
    public void Linux_without_any_editor_starts_nothing()
    {
        using var folder = new TempFolder();
        var file = Path.Combine(folder.Path, "server.conf");
        File.WriteAllText(file, "x");
        var host = new ProcessEditorHost(() => string.Empty, null, SystemKind.Linux, Nothing, _ => throw new InvalidOperationException("started"));

        Assert.False(host.HasEditor);
        Assert.False(host.Launch(file));

        // Unter Windows gibt es immer einen; und wer einen eingestellt hat, hat einen – auch wenn er nicht startet.
        Assert.True(new ProcessEditorHost(() => string.Empty, null, SystemKind.Windows, Never).HasEditor);
        var chosen = new ProcessEditorHost(() => "code", null, SystemKind.Linux, Nothing, _ => throw new InvalidOperationException("started"));
        Assert.True(chosen.HasEditor);
        Assert.False(chosen.Launch(file));
    }

    [Fact]
    public void An_editor_that_fails_to_start_is_no_editor_that_started()
    {
        using var folder = new TempFolder();
        var file = Path.Combine(folder.Path, "x.txt");
        File.WriteAllText(file, "x");

        Assert.False(new ProcessEditorHost(() => "/opt/x", null, SystemKind.Linux, Never, _ => throw new System.ComponentModel.Win32Exception(13)).Launch(file));
        Assert.False(new ProcessEditorHost(() => "/opt/x", null, SystemKind.Linux, Never, _ => false).Launch(file));
    }

    [Fact]
    public void The_program_for_comparing_is_looked_up_like_the_editor_and_gets_both_files_as_arguments()
    {
        var started = new List<ProcessStartInfo>();
        bool Start(ProcessStartInfo info)
        {
            started.Add(info);
            return true;
        }

        Assert.Equal(CompareOutcome.Started, new ProcessEditorHost(() => "x", () => "meld", SystemKind.Linux, name => "/usr/bin/" + name, Start).Compare("/a b", "/c&d"));
        Assert.Equal(CompareOutcome.Started, new ProcessEditorHost(() => "x", () => "/opt/code", SystemKind.Linux, Never, Start).Compare("/a", "/b"));
        Assert.Equal(CompareOutcome.Started, new ProcessEditorHost(() => "x", () => "WinMergeU", SystemKind.Windows, Never, Start).Compare("a", "b"));
        Assert.Equal(["/usr/bin/meld", "/opt/code", "WinMergeU"], started.Select(info => info.FileName));
        Assert.Equal(["/a b", "/c&d"], started[0].ArgumentList);
        Assert.Equal(["--diff", "/a", "/b"], started[1].ArgumentList);
        Assert.All(started, info => Assert.Equal((false, string.Empty), (info.UseShellExecute, info.Arguments)));

        Assert.Equal(CompareOutcome.Failed, new ProcessEditorHost(() => "x", () => "meld", SystemKind.Linux, Nothing, Start).Compare("/a", "/b"));
        Assert.Equal(3, started.Count);
    }

    [Fact]
    public void Without_an_editor_nothing_is_fetched_and_the_user_is_told_why()
    {
        L.Init(AppLanguage.English);
        using var folder = new TempFolder();
        var host = new FakeEditorHost { HasEditor = false };
        var backend = new MockBackend();
        using var shell = new ViewModels.ShellViewModel(backend, new ImmediateDispatcher(), new AppSettings(), new FakePrompts(), host, folder.Path);
        var session = shell.OpenSession(shell.Profiles[0]);
        session.Start();
        var before = backend.Transfers.Items.Count;

        shell.EditRemoteFile(session, new RemoteEntry("app.conf", false, 10, DateTimeOffset.MinValue), "/etc/app.conf");

        Assert.Equal(before, backend.Transfers.Items.Count);
        Assert.Empty(host.Launched);
        Assert.Contains(shell.Problems, entry => entry.Text.StartsWith("app.conf cannot be edited: no editor is set and none was found", StringComparison.Ordinal));
    }

    // Weg zum Server

    [Fact]
    public void The_route_is_traced_with_the_tool_of_the_system()
    {
        Assert.Equal(("tracert", "web01"), (RouteTrace.Command("web01", SystemKind.Windows).Program, RouteTrace.Command("web01", SystemKind.Windows).Arguments[^1]));
        Assert.Equal(("traceroute", "web01"), (RouteTrace.Command("web01", SystemKind.Linux).Program, RouteTrace.Command("web01", SystemKind.Linux).Arguments[^1]));
    }

    [Fact]
    public void Without_the_tool_on_the_path_the_trace_on_linux_starts_nothing_and_says_so()
    {
        string? failure = "unset";
        using var running = RouteTrace.Start("web01", _ => { }, reason => failure = reason, SystemKind.Linux, Nothing);

        Assert.Equal("traceroute is not installed", failure);
    }
}
