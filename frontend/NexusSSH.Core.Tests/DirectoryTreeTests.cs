using NexusSSH.Core.Mock;
using NexusSSH.Core.ViewModels;

namespace NexusSSH.Core.Tests;

/// <summary>Der Baum der Verzeichnisse neben der Dateiliste: lädt nach, folgt der Liste, kostet ausgeblendet nichts.</summary>
public sealed class DirectoryTreeTests
{
    private readonly MockRemoteFileSystem _files = new MockRemoteFileSystem("/var/www")
        .File("/var/www/html/index.html", 100, hoursAgo: 1)
        .File("/var/www/.git/HEAD", 10, hoursAgo: 1)
        .File("/var/www/nginx.conf", 200, hoursAgo: 2)
        .File("/var/log/syslog", 300, hoursAgo: 3)
        .File("/etc/hosts", 10, hoursAgo: 4);

    private async Task<SftpBrowserViewModel> OpenAsync(bool showTree = true, bool showHidden = true)
    {
        var browser = new SftpBrowserViewModel(_files) { ShowTree = showTree, ShowHidden = showHidden };
        await browser.LoadAsync();
        return browser;
    }

    private static DirectoryNode Root(SftpBrowserViewModel browser) => Assert.Single(browser.TreeRoots);

    private static IEnumerable<string> Names(DirectoryNode node) => node.Children.Select(child => child.Name);

    private static DirectoryNode Child(DirectoryNode node, string name) => node.Children.Single(child => child.Name == name);

    [Fact]
    public async Task The_tree_opens_down_to_the_shown_directory_and_marks_it()
    {
        var browser = await OpenAsync();

        var root = Root(browser);
        Assert.Equal("/", root.DisplayName);
        Assert.True(root.IsExpanded);
        Assert.Equal(["etc", "var"], Names(root));
        var var = Child(root, "var");
        Assert.True(var.IsExpanded);
        Assert.Equal(["log", "www"], Names(var));

        // Was die Liste über das angezeigte Verzeichnis weiß, kennt auch der Baum – ohne eigene Anfrage.
        var www = Child(var, "www");
        Assert.Same(www, browser.CurrentNode);
        Assert.Equal("/var/www", www.Path);
        Assert.Equal([".git", "html"], Names(www));
        Assert.False(www.HasUnrealizedChildren);
        Assert.Equal(["/var/www", "/", "/var"], _files.Listed);

        // Noch nicht aufgeklappte Knoten zeigen einen Pfeil, auch wenn sie leer sein könnten.
        Assert.True(Child(root, "etc").HasUnrealizedChildren);
    }

    [Fact]
    public async Task Expanding_a_node_loads_its_directories_once()
    {
        var browser = await OpenAsync();
        var etc = Child(Root(browser), "etc");

        await browser.ExpandAsync(etc);
        await browser.ExpandAsync(etc);

        Assert.Empty(etc.Children);
        Assert.False(etc.HasUnrealizedChildren);
        Assert.Single(_files.Listed, path => path == "/etc");
    }

    [Fact]
    public async Task Choosing_a_node_shows_its_directory_and_the_tree_follows_the_list()
    {
        var browser = await OpenAsync();
        var log = Child(Child(Root(browser), "var"), "log");

        await browser.OpenNodeAsync(log);
        Assert.Equal("/var/log", browser.CurrentPath);
        Assert.Same(log, browser.CurrentNode);

        await browser.NavigateToAsync("/etc");
        Assert.Same(Child(Root(browser), "etc"), browser.CurrentNode);

        await browser.GoBackCommand.ExecuteAsync(null);
        Assert.Same(log, browser.CurrentNode);
    }

    [Fact]
    public async Task A_hidden_tree_asks_the_server_for_nothing()
    {
        var browser = await OpenAsync(showTree: false);
        await browser.NavigateToAsync("/var/www/html");

        Assert.Equal(["/var/www", "/var/www/html"], _files.Listed);
        Assert.Null(browser.CurrentNode);

        // Eingeblendet holt er nach, was fehlt.
        browser.ShowTree = true;
        await Task.Yield();
        Assert.Equal("/var/www/html", browser.CurrentNode?.Path);
    }

    [Fact]
    public async Task Hidden_directories_follow_the_setting_but_the_way_to_the_shown_one_stays()
    {
        var browser = await OpenAsync(showHidden: false);
        var www = browser.CurrentNode!;
        Assert.Equal(["html"], Names(www));

        await browser.NavigateToAsync("/var/www/.git");
        Assert.Equal("/var/www/.git", browser.CurrentNode?.Path);
        Assert.Contains(".git", Names(www));

        browser.ShowHidden = true;
        Assert.Equal([".git", "html"], Names(www));
        browser.ShowHidden = false;
        await Task.Yield();
        Assert.Equal("/var/www/.git", browser.CurrentNode?.Path);
    }

    [Fact]
    public async Task A_directory_on_the_way_that_cannot_be_listed_still_leads_on()
    {
        _files.Denied.Add("/var");
        var browser = await OpenAsync();

        var var = Child(Root(browser), "var");
        Assert.Equal(["www"], Names(var));
        Assert.False(var.HasUnrealizedChildren);
        Assert.Equal("/var/www", browser.CurrentNode?.Path);
        Assert.False(browser.HasError, "der Baum meldet keine Fehler, die niemand ausgelöst hat");

        // Wer selbst ein Verzeichnis aufklappt, das sich nicht auflisten lässt, erfährt es.
        _files.Denied.Add("/etc");
        await browser.ExpandAsync(Child(Root(browser), "etc"));
        Assert.True(browser.HasError);
    }

    [Fact]
    public async Task A_new_folder_appears_in_the_tree_without_reloading_it()
    {
        var browser = await OpenAsync();
        var www = browser.CurrentNode!;
        www.Children[1].IsExpanded = true;

        Assert.True(await browser.CreateFolderAsync("backup"));

        Assert.Equal([".git", "backup", "html"], Names(www));
        Assert.True(Child(www, "html").IsExpanded, "vorhandene Knoten bleiben, wie sie waren");
    }

    [Fact]
    public async Task Another_connection_starts_a_new_tree()
    {
        var browser = await OpenAsync();
        var before = Root(browser);

        browser.Attach(new MockRemoteFileSystem("/srv").File("/srv/data/a.txt", 1, hoursAgo: 1));
        Assert.NotSame(before, Root(browser));
        Assert.Null(browser.CurrentNode);

        await browser.LoadAsync();
        Assert.Equal("/srv", browser.CurrentNode?.Path);
        Assert.Equal(["data"], Names(browser.CurrentNode!));
    }

    // Unter Linux ist der Baum eine Liste: jede Zeile ein Knoten, der zu sehen ist (alles darüber aufgeklappt), eingerückt nach seiner Tiefe.
    [Fact]
    public async Task The_rows_are_what_is_expanded_in_order_and_indented_by_depth()
    {
        var browser = await OpenAsync();

        var rows = DirectoryTreeRows.Of(browser.TreeRoots);

        // Das angezeigte Verzeichnis ist gewählt, nicht aufgeklappt.
        Assert.Equal(["/ 0", "etc 1", "var 1", "log 2", "www 2"], rows.Select(row => $"{row.Node.DisplayName} {row.Depth}"));
        Assert.IsType<List<DirectoryTreeRow>>(rows);
        Assert.Equal("etc", rows[1].ToString());
        Child(Child(Root(browser), "var"), "www").IsExpanded = true;
        rows = DirectoryTreeRows.Of(browser.TreeRoots);
        Assert.Equal(["/ 0", "etc 1", "var 1", "log 2", "www 2", ".git 3", "html 3"], rows.Select(row => $"{row.Node.DisplayName} {row.Depth}"));

        // Ein Pfeil, solange Unbekanntes darunter liegen kann; ein geladener Ordner ohne Unterordner hat keinen.
        Assert.Equal([true, true, true, true, true, true, true], rows.Select(row => row.HasArrow));
        await browser.ExpandAsync(Child(Child(Child(Root(browser), "var"), "www"), "html"));
        Assert.False(DirectoryTreeRows.Of(browser.TreeRoots)[6].HasArrow);

        // Zugeklappt verschwindet, was darunter liegt.
        Child(Root(browser), "var").IsExpanded = false;
        Assert.Equal(["/", "etc", "var"], DirectoryTreeRows.Of(browser.TreeRoots).Select(row => row.Node.DisplayName));
    }

    // Die Pfeiltasten wie in jedem Baum: rechts klappt auf und geht dann hinein, links klappt zu und geht dann zum Elternknoten.
    [Fact]
    public async Task The_arrow_keys_expand_enter_collapse_and_leave()
    {
        var browser = await OpenAsync();
        var rows = DirectoryTreeRows.Of(browser.TreeRoots);
        int Index(string name) => rows.ToList().FindIndex(row => row.Node.DisplayName == name);

        Assert.Equal(TreeStep.Expand, DirectoryTreeRows.Step(rows, Index("etc"), right: true));
        Assert.Equal(TreeStep.Child, DirectoryTreeRows.Step(rows, Index("var"), right: true));
        Assert.Equal(TreeStep.Collapse, DirectoryTreeRows.Step(rows, Index("var"), right: false));
        Assert.Equal(TreeStep.Parent, DirectoryTreeRows.Step(rows, Index("etc"), right: false));
        Assert.Equal(TreeStep.None, DirectoryTreeRows.Step(rows, -1, right: true));

        // Aufgeklappt, aber noch nicht geladen: Darunter steht noch nichts, rechts geht nicht in den nächsten Ordner daneben.
        Child(Root(browser), "etc").IsExpanded = true;
        Assert.Equal(TreeStep.None, DirectoryTreeRows.Step(DirectoryTreeRows.Of(browser.TreeRoots), Index("etc"), right: true));
        Child(Root(browser), "etc").IsExpanded = false;
        Assert.Equal(TreeStep.None, DirectoryTreeRows.Step(rows, rows.Count, right: false));

        // Die Wurzel hat keinen Elternknoten, ein Knoten ohne Unterordner nichts zum Aufklappen.
        Root(browser).IsExpanded = false;
        rows = DirectoryTreeRows.Of(browser.TreeRoots);
        Assert.Equal(TreeStep.None, DirectoryTreeRows.Step(rows, 0, right: false));
        await browser.ExpandAsync(Child(Child(Child(Root(browser), "var"), "www"), "html"));
        Root(browser).IsExpanded = true;
        Child(Child(Root(browser), "var"), "www").IsExpanded = true;
        rows = DirectoryTreeRows.Of(browser.TreeRoots);
        Assert.True(Index("html") > 0);
        Assert.Equal(TreeStep.None, DirectoryTreeRows.Step(rows, Index("html"), right: true));
        Assert.Equal(TreeStep.Parent, DirectoryTreeRows.Step(rows, Index("html"), right: false));

        // Der Elternknoten ist die nächste Zeile darüber, die eine Ebene höher steht.
        Assert.Equal(Index("www"), DirectoryTreeRows.Parent(rows, Index("html")));
        Assert.Equal(Index("var"), DirectoryTreeRows.Parent(rows, Index("www")));
        Assert.Null(DirectoryTreeRows.Parent(rows, 0));
    }
}
