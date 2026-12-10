using Avalonia.Headless.XUnit;
using Avalonia.Logging;

namespace NexusSSH.Linux.Tests;

/// <summary>Der Selbsttest der ausgelieferten Fassung, hier über den Beispieldaten und ohne Bildschirm.</summary>
public sealed class SelfTestTests
{
    // Bis der Lauf fertig ist; jeder Schritt arbeitet ab, was ansteht, und zeichnet einmal.
    private static string? Exercise(WindowStage stage, string scratch)
    {
        var test = new SelfTest(stage.Window, stage.Shell, stage.Test.Dialogs, scratch, () =>
        {
            stage.Run();
            return Task.CompletedTask;
        });
        var run = test.ExerciseAsync();
        for (var tries = 0; tries < 5000 && !run.IsCompleted; tries++)
        {
            stage.Run();

            // Manches läuft in echter Zeit (der Weg der KI über einen Socket); die Schleife wartet dann mit.
            Thread.Sleep(1);
        }

        Assert.True(run.IsCompleted, "the self test did not finish");
        return run.Result;
    }

    [AvaloniaFact]
    public void The_self_test_goes_through_every_page_area_and_dialog_and_finds_nothing_wrong()
    {
        using var stage = new WindowStage(tabs: 1);
        var session = stage.Connect(stage.Shell.Sessions[0]);
        using var scratch = new TempFolder();

        // Wie in der App: Auch keine Bindung klagt.
        var bindings = new BindingErrors();
        Logger.Sink = bindings;
        try
        {
            Assert.Null(Exercise(stage, scratch.Path));
        }
        finally
        {
            Logger.Sink = null;
        }

        Assert.True(bindings.First is null, $"{bindings.Count}: {bindings.First}");

        // Danach steht alles wie vorher: kein Dialog offen, nichts im Protokoll, dieselbe Sitzung vorn, die Einstellungen zu.
        Assert.Null(stage.Test.Dialogs.Current);
        Assert.Equal(0, stage.Test.Log.Count);
        Assert.Same(session, stage.Shell.ActiveSession);
        Assert.False(stage.Shell.IsSettingsOpen);
        Assert.False(stage.Shell.IsDualFiles);
        Assert.Single(stage.Shell.Sessions);
    }

    [AvaloniaFact]
    public void A_dialog_that_does_not_open_is_named()
    {
        using var stage = new WindowStage(tabs: 1);
        stage.Connect(stage.Shell.Sessions[0]);
        using var scratch = new TempFolder();

        // Nach dem Ende geht keiner mehr auf.
        stage.Test.Dialogs.End();

        Assert.StartsWith("dialog ", Exercise(stage, scratch.Path), StringComparison.Ordinal);
    }

    [Fact]
    public void A_binding_that_fails_is_a_problem_and_other_talk_is_not()
    {
        var errors = new BindingErrors();
        Assert.True(errors.IsEnabled(LogEventLevel.Warning, LogArea.Binding));
        Assert.False(errors.IsEnabled(LogEventLevel.Information, LogArea.Binding));

        errors.Log(LogEventLevel.Information, LogArea.Binding, null, "fine");
        errors.Log(LogEventLevel.Warning, LogArea.Layout, null, "layout");

        // Ein Pfad ohne Wert bekommt seinen Ersatz; Avalonia sagt es trotzdem.
        errors.Log(LogEventLevel.Warning, LogArea.Binding, null, "An error occurred binding {Property} to {Expression} at {ExpressionErrorPoint}: {Message}", "Width", "ActiveSession.Inspector.CpuPercent", "ActiveSession", "Value is null.");
        Assert.Null(errors.First);
        Assert.Equal(0, errors.Count);
        Assert.Equal(1, errors.Excused);

        errors.Log(LogEventLevel.Warning, LogArea.Binding, null, "Error in binding to {Target}: {Message}", "TextBlock.Text", "no such property");
        errors.Log(LogEventLevel.Error, LogArea.Property, null, "second");
        Assert.Equal("Binding: Error in binding to TextBlock.Text: no such property", errors.First);
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public void Only_the_paths_through_the_active_session_may_be_empty()
    {
        var errors = new BindingErrors();
        errors.Log(LogEventLevel.Warning, LogArea.Binding, null, "An error occurred binding {Property} to {Expression} at {ExpressionErrorPoint}: {Message}", "Text", "Files.CurrentPath", "Files", "Value is null.");
        Assert.Equal("Binding: An error occurred binding Text to Files.CurrentPath at Files: Value is null.", errors.First);
        Assert.Equal(0, errors.Excused);
    }

    // Was den Selbsttest beendet, bevor er sein Ergebnis hat (das Fenster von außen geschlossen, SIGTERM), ist kein Bestehen.
    [Theory]
    [InlineData(false, null, 0, 0)]
    [InlineData(false, null, 2, 0)]
    [InlineData(true, null, 0, SelfTest.Failed)]
    [InlineData(true, 0, 0, 0)]
    [InlineData(true, 0, 1, SelfTest.Failed)]
    [InlineData(true, SelfTest.Failed, 0, SelfTest.Failed)]
    public void A_self_test_that_ends_without_its_result_fails(bool unattended, int? result, int logged, int code)
        => Assert.Equal(code, SelfTest.EndCode(unattended, result, logged));

    [Theory]
    [InlineData(null, 0, 0)]
    [InlineData("the palette is empty", 0, SelfTest.Failed)]
    [InlineData(null, 1, SelfTest.Failed)]
    public void The_exit_code_is_that_of_windows(string? problem, int logged, int code)
        => Assert.Equal(code, SelfTest.ExitCode(problem, logged));

    // Die Spur des Fokus behält ihr Ende, von jedem Thread aus; ins Protokoll kommt sie nur, wenn der Selbsttest etwas fand.
    [Fact]
    public async Task The_focus_trail_keeps_its_last_lines_and_is_told_only_after_a_finding()
    {
        var tail = new TraceTail(3);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(thread => Task.Run(() =>
        {
            for (var line = 0; line < 50; line++)
            {
                tail.Add($"t{thread} {line}");
            }
        })));
        tail.Add("wish App");
        tail.Add("at Page");

        var lines = tail.Text.Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.EndsWith(" wish App", lines[1], StringComparison.Ordinal);
        Assert.EndsWith(" at Page", lines[2], StringComparison.Ordinal);

        using var folder = new TempFolder();
        var log = new Core.Services.AppLog(Path.Combine(folder.Path, "app.log"));
        SelfTest.TellTrail(log, 0);
        Assert.Equal(0, log.Count);
    }
}
