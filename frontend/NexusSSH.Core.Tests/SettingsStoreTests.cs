using System.Runtime.Versioning;
using NexusSSH.Core.Localization;
using NexusSSH.Core.Settings;

namespace NexusSSH.Core.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "nexusssh-tests-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "nested", "settings.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void A_missing_file_yields_the_defaults()
    {
        var settings = new SettingsStore(FilePath).Load();

        Assert.Equal(AppLanguage.Auto, settings.Language);
        Assert.Equal(AppSettings.DefaultSftpWidth, settings.SftpWidth);
        Assert.False(settings.ShowBottomPanel);
    }

    [Fact]
    public void Saved_settings_come_back_unchanged()
    {
        var store = new SettingsStore(FilePath);
        store.Save(new AppSettings
        {
            Language = AppLanguage.German,
            SftpWidth = 412.5,
            InspectorWidth = 200,
            BottomHeight = 333,
            ShowSnippets = false,
            WindowWidth = 1600,
            WindowHeight = 1000,
        });

        var loaded = store.Load();

        Assert.Equal(AppLanguage.German, loaded.Language);
        Assert.Equal(412.5, loaded.SftpWidth);
        Assert.Equal(200, loaded.InspectorWidth);
        Assert.Equal(333, loaded.BottomHeight);
        Assert.False(loaded.ShowSnippets);
        Assert.Null(loaded.ShowInspector);
        Assert.True(loaded.ShowSftp);
        Assert.Equal((1600, 1000), (loaded.WindowWidth, loaded.WindowHeight));
        Assert.False(File.Exists(FilePath + ".tmp"));
    }

    [Fact]
    public void Snippets_sorting_editor_and_folders_survive_a_restart()
    {
        var store = new SettingsStore(FilePath);
        store.Save(new AppSettings
        {
            ShowHiddenFiles = false,
            LastDownloadFolder = @"D:\downloads",
            ProfileSort = ProfileSort.Recent,
            EditorPath = @"C:\Program Files\Notepad++\notepad++.exe",
            Snippets = [new Snippet("logs", "journalctl -fu nginx\nexit", true), new Snippet("sudo", "sudo ", false)],
        });

        var loaded = store.Load();

        Assert.False(loaded.ShowHiddenFiles);
        Assert.Equal(@"D:\downloads", loaded.LastDownloadFolder);
        Assert.Equal(ProfileSort.Recent, loaded.ProfileSort);
        Assert.Equal(@"C:\Program Files\Notepad++\notepad++.exe", loaded.EditorPath);
        Assert.Equal([new Snippet("logs", "journalctl -fu nginx\nexit", true), new Snippet("sudo", "sudo ", false)], loaded.Snippets);
        Assert.Contains("\"ProfileSort\": \"Recent\"", File.ReadAllText(FilePath));
    }

    [Fact]
    public void Settings_written_by_an_older_version_get_the_new_defaults()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, """{"Language":"German","SftpWidth":300}""");

        var settings = new SettingsStore(FilePath).Load();

        Assert.True(settings.ShowHiddenFiles);
        Assert.Equal(ProfileSort.Saved, settings.ProfileSort);
        Assert.Equal(string.Empty, settings.EditorPath);
        Assert.Equal(string.Empty, settings.LastDownloadFolder);
        Assert.Empty(settings.Snippets);
    }

    [Fact]
    public void Broken_values_for_the_new_settings_are_repaired()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(
            FilePath,
            """{"ProfileSort":9,"EditorPath":null,"LastDownloadFolder":null,"Snippets":[{"Name":"ok","Text":"ls","Run":true},{"Name":"","Text":"x","Run":true},{"Name":"no text","Text":null,"Run":false},null]}""");

        var settings = new SettingsStore(FilePath).Load();

        Assert.Equal(ProfileSort.Saved, settings.ProfileSort);
        Assert.Equal(string.Empty, settings.EditorPath);
        Assert.Equal(string.Empty, settings.LastDownloadFolder);
        Assert.Equal([new Snippet("ok", "ls", true)], settings.Snippets);

        File.WriteAllText(FilePath, """{"Snippets":null}""");
        Assert.Empty(new SettingsStore(FilePath).Load().Snippets);
    }

    [Fact]
    public void The_language_is_stored_by_name()
    {
        var store = new SettingsStore(FilePath);
        store.Save(new AppSettings { Language = AppLanguage.English });

        Assert.Contains("\"Language\": \"English\"", File.ReadAllText(FilePath));
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("")]
    [InlineData("""{"SftpWidth":"wide"}""")]
    [InlineData("""{"Language":"Klingon"}""")]
    public void A_broken_file_yields_the_defaults(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);

        var settings = new SettingsStore(FilePath).Load();

        Assert.Equal(AppSettings.DefaultSftpWidth, settings.SftpWidth);
        Assert.Equal(AppLanguage.Auto, settings.Language);
    }

    [Fact]
    public void Out_of_range_values_are_pulled_back()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, """{"SftpWidth":5,"InspectorWidth":99999,"BottomHeight":-1,"WindowWidth":10,"WindowHeight":10,"Language":7}""");

        var settings = new SettingsStore(FilePath).Load();

        Assert.Equal(AppSettings.MinPaneSize, settings.SftpWidth);
        Assert.Equal(AppSettings.MaxPaneSize, settings.InspectorWidth);
        Assert.Equal(AppSettings.MinPaneSize, settings.BottomHeight);
        Assert.Equal((900, 560), (settings.WindowWidth, settings.WindowHeight));
        Assert.Equal(AppLanguage.Auto, settings.Language);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void Who_saw_the_server_info_sees_the_snippets_where_it_stood(string inspector, bool snippets)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, $$"""{"ShowInspector":{{inspector}},"InspectorWidth":300}""");

        var store = new SettingsStore(FilePath);
        var settings = store.Load();
        Assert.Equal(snippets, settings.ShowSnippets);
        Assert.Null(settings.ShowInspector);
        Assert.Equal(300, settings.InspectorWidth);

        // Übernommen ist übernommen: Der alte Schalter wird nicht mehr geschrieben.
        store.Save(settings);
        Assert.DoesNotContain("ShowInspector", File.ReadAllText(FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public void A_fresh_installation_shows_the_snippets_at_the_width_of_the_draft()
    {
        var settings = new AppSettings().Sanitize();
        Assert.True(settings.ShowSnippets);
        Assert.Equal((300, 280), (settings.SftpWidth, settings.InspectorWidth));
    }

    // Eine Datei, die da ist und sich nicht lesen lässt: Befehle, Farbschemata und Kürzel wären beim ersten Speichern weg.

    private string[] Aside() => Directory.GetFiles(Path.GetDirectoryName(FilePath)!, "settings.json.unreadable-*").Order(StringComparer.Ordinal).ToArray();

    private void Put(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("""{"Theme":"Blau"}""")]
    [InlineData("""{"SftpWidth":"wide"}""")]
    [InlineData("""{"Snippets":[{"Name":"ok","Text":"ls","Run":true}]""")]
    public void A_file_that_cannot_be_read_is_put_aside_before_anything_is_written(string content)
    {
        Put(content);
        var store = new SettingsStore(FilePath, keepUnreadable: true);
        Assert.Equal(AppSettings.DefaultSftpWidth, store.Load().SftpWidth);
        Assert.True(store.Unreadable);

        // Vor dem Speichern geschieht nichts.
        Assert.Empty(Aside());
        Assert.Equal(content, File.ReadAllText(FilePath));

        store.Save(new AppSettings { SftpWidth = 333 });
        var kept = Assert.Single(Aside());
        Assert.EndsWith("settings.json.unreadable-1", kept, StringComparison.Ordinal);
        Assert.Equal(content, File.ReadAllText(kept));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(kept));
        }

        // Einmal: Ab hier ist die Datei die eigene.
        Assert.False(store.Unreadable);
        store.Save(new AppSettings { SftpWidth = 334 });
        Assert.Single(Aside());
        Assert.Equal(334, new SettingsStore(FilePath, keepUnreadable: true).Load().SftpWidth);
    }

    [Fact]
    public void What_was_put_aside_before_is_never_overwritten()
    {
        Put("first");
        File.WriteAllText(FilePath + ".unreadable-1", "older");
        File.WriteAllText(FilePath + ".unreadable-3", "older still");
        foreach (var content in (string[])["first", "second", "third"])
        {
            Put(content);
            var store = new SettingsStore(FilePath, keepUnreadable: true);
            store.Load();
            store.Save(new AppSettings());
        }

        Assert.Equal(["older", "first", "older still", "second", "third"], Aside().Select(File.ReadAllText));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Language":"German","SftpWidth":300}""")]
    [InlineData("""{"Theme":42}""")]
    [InlineData("""{"Theme":"System","NobodyKnowsThis":{"a":[1,2]},"Language":"German"}""")]
    public void A_file_that_can_be_read_stays_where_it_is(string content)
    {
        Put(content);
        var store = new SettingsStore(FilePath, keepUnreadable: true);
        Assert.True(Enum.IsDefined(store.Load().Theme));
        Assert.False(store.Unreadable);

        store.Save(new AppSettings());
        Assert.Empty(Aside());
    }

    // Felder einer neueren Version (oder von Hand eingetragen) überleben Laden und erneutes Speichern.
    [Fact]
    public void Unknown_fields_survive_load_and_save()
    {
        Put("""
            {
              "Language": "German",
              "FutureFlag": true,
              "FutureNested": { "items": [1, "two"], "note": "keep" }
            }
            """);
        var store = new SettingsStore(FilePath, keepUnreadable: true);

        var loaded = store.Load();
        loaded.SftpWidth = 412;
        store.Save(loaded);

        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(FilePath));
        var root = document.RootElement;
        Assert.Equal(412, root.GetProperty("SftpWidth").GetDouble());
        Assert.True(root.GetProperty("FutureFlag").GetBoolean());
        var nested = root.GetProperty("FutureNested");
        Assert.Equal("keep", nested.GetProperty("note").GetString());
        Assert.Equal(2, nested.GetProperty("items").GetArrayLength());
        Assert.Equal("two", nested.GetProperty("items")[1].GetString());
    }

    [Fact]
    public void A_file_that_was_repaired_in_the_meantime_is_not_put_aside()
    {
        Put("this is not json");
        var store = new SettingsStore(FilePath, keepUnreadable: true);
        store.Load();
        Assert.True(store.Unreadable);

        Put("{}");
        store.Load();
        Assert.False(store.Unreadable);
        store.Save(new AppSettings());
        Assert.Empty(Aside());
    }

    [Fact]
    public void A_file_that_is_not_there_is_not_unreadable()
    {
        var store = new SettingsStore(FilePath, keepUnreadable: true);
        store.Load();
        Assert.False(store.Unreadable);

        store.Save(new AppSettings());
        Assert.Empty(Aside());
    }

    [Fact]
    public void What_cannot_be_put_aside_is_not_overwritten_either()
    {
        // Ein Ordner, wo die Datei hingehört: da, nicht zu lesen und keine Datei. Auch root schreibt hier nichts darüber.
        Directory.CreateDirectory(FilePath);
        var store = new SettingsStore(FilePath, keepUnreadable: true);
        store.Load();
        Assert.True(store.Unreadable);

        Assert.ThrowsAny<IOException>(() => store.Save(new AppSettings()));
        Assert.True(Directory.Exists(FilePath));
        Assert.True(store.Unreadable);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_link_that_leads_nowhere_is_kept_and_the_target_of_one_keeps_its_rights()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Verweise und Rechte gibt es so nur unter Unix");

        Put("x");
        File.Delete(FilePath);
        var target = Path.Combine(_directory, "elsewhere.json");
        File.CreateSymbolicLink(FilePath, target);
        var store = new SettingsStore(FilePath, keepUnreadable: true);
        store.Load();
        Assert.True(store.Unreadable);
        store.Save(new AppSettings());
        Assert.Equal(target, new FileInfo(FilePath + ".unreadable-1").LinkTarget);

        File.Delete(FilePath);
        File.WriteAllText(target, "not json");
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        File.CreateSymbolicLink(FilePath, target);
        store.Load();
        store.Save(new AppSettings());
        Assert.Equal(target, new FileInfo(FilePath + ".unreadable-2").LinkTarget);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(target));
        Assert.Equal("not json", File.ReadAllText(target));
    }

    [Fact]
    public void Without_being_asked_for_it_nothing_is_put_aside()
    {
        // So ruft die Windows-App: wie bisher.
        Put("this is not json");
        var store = new SettingsStore(FilePath);
        store.Load();
        Assert.False(store.Unreadable);

        store.Save(new AppSettings());
        Assert.Empty(Aside());
        Assert.StartsWith("{", File.ReadAllText(FilePath), StringComparison.Ordinal);
    }

    /// <summary>Etwa eine Datei, die root gehört: umbenennen geht (der Ordner ist der eigene), die Rechte setzen nicht.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rights_that_cannot_be_set_do_not_cost_the_settings_of_this_session(bool denied)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Rechte einer Datei gibt es so nur unter Unix");

        Put("this is not json");
        var store = new SettingsStore(FilePath, keepUnreadable: true)
        {
            MakePrivate = _ => throw (denied ? new UnauthorizedAccessException("not yours") : new IOException("no rights here")),
        };
        store.Load();
        store.Save(new AppSettings { SftpWidth = 333 });

        Assert.Equal(333, new SettingsStore(FilePath).Load().SftpWidth);
        Assert.Equal("this is not json", File.ReadAllText(Assert.Single(Aside())));
        Assert.Matches("not yours|no rights here", store.NotPrivate?.Message);
        Assert.False(store.Unreadable);

        // Beim nächsten Speichern ist davon nichts mehr übrig.
        store.Save(new AppSettings());
        Assert.Null(store.NotPrivate);
    }

    [Fact]
    public void Rights_that_were_set_are_no_problem()
    {
        Put("this is not json");
        var store = new SettingsStore(FilePath, keepUnreadable: true);
        store.Load();
        store.Save(new AppSettings());
        Assert.Null(store.NotPrivate);
    }

    /// <summary>Voller Datenträger oder Absturz: Es bleibt die alte Datei oder eine ganze neue, nie keine.</summary>
    [Fact]
    public void Nothing_is_put_aside_before_the_new_file_is_written()
    {
        Put("this is not json");
        var store = new SettingsStore(FilePath, keepUnreadable: true);
        store.Load();

        // Auch root kann an die Stelle eines Ordners keine Datei schreiben.
        Directory.CreateDirectory(FilePath + ".tmp");
        Assert.ThrowsAny<Exception>(() => store.Save(new AppSettings()));
        Assert.Equal("this is not json", File.ReadAllText(FilePath));
        Assert.Empty(Aside());
        Assert.True(store.Unreadable);

        Directory.Delete(FilePath + ".tmp");
        store.Save(new AppSettings { SftpWidth = 333 });
        Assert.Single(Aside());
        Assert.Equal(333, store.Load().SftpWidth);
    }

    [Fact]
    public void While_it_is_put_aside_the_new_file_lies_ready_next_to_it()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "der Haken hängt am Setzen der Rechte, und die gibt es nur unter Unix");

        Put("this is not json");
        string? ready = null;
        var store = new SettingsStore(FilePath, keepUnreadable: true);
        store.MakePrivate = _ => ready = File.ReadAllText(FilePath + ".tmp");
        store.Load();
        store.Save(new AppSettings { SftpWidth = 333 });

        Assert.Contains("333", ready, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("folder")]
    [InlineData("link")]
    public void What_was_removed_while_the_app_runs_needs_no_putting_aside(string what)
    {
        Assert.SkipWhen(what == "link" && OperatingSystem.IsWindows(), "Verweise gibt es so nur unter Unix");

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        switch (what)
        {
            case "file": File.WriteAllText(FilePath, "this is not json"); break;
            case "folder": Directory.CreateDirectory(FilePath); break;
            default: File.CreateSymbolicLink(FilePath, Path.Combine(_directory, "nowhere.json")); break;
        }

        var store = new SettingsStore(FilePath, keepUnreadable: true);
        store.Load();
        Assert.True(store.Unreadable);
        if (what == "folder")
        {
            Directory.Delete(FilePath);
        }
        else
        {
            File.Delete(FilePath);
        }

        store.Save(new AppSettings { SftpWidth = 333 });
        Assert.False(store.Unreadable);
        Assert.Empty(Aside());
        Assert.Equal(333, store.Load().SftpWidth);
    }
}
