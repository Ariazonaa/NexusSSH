using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Die Quellen der Linux-Oberfläche (<c>.axaml</c>): gleiche Farbnamen wie unter Windows, jede Farbe in jeder Fassung, in
/// den Ansichten weder Farben noch Texte noch Schriften, nur kompilierte Bindungen.
/// </summary>
public sealed class LinuxXamlTests
{
    private static readonly string Sources = Path.Combine(AppContext.BaseDirectory, "Sources");

    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static Dictionary<string, List<string>> Dictionaries(string file)
        => XDocument.Load(Path.Combine(Sources, file)).Descendants()
            .Where(element => element.Name.LocalName == "ResourceDictionary.ThemeDictionaries")
            .Elements()
            .ToDictionary(
                dictionary => dictionary.Attribute(X + "Key")!.Value,
                dictionary => dictionary.Elements().Where(entry => entry.Name.LocalName == "SolidColorBrush").Select(entry => entry.Attribute(X + "Key")!.Value).ToList());

    [Fact]
    public void Each_look_has_every_colour()
    {
        var looks = Dictionaries(Path.Combine("Linux", "Themes", "Colors.axaml"));

        Assert.Equal(4, looks.Count);
        Assert.All(looks.Values, keys => Assert.Equal(looks["Dark"].Order(), keys.Order()));
    }

    [Fact]
    public void Each_colour_of_windows_exists_under_its_name_and_looks_the_same_in_the_dark()
    {
        var windows = Brushes(Path.Combine("App", "App.xaml"), "Default");
        var linux = Brushes(Path.Combine("Linux", "Themes", "Colors.axaml"), "Dark");

        Assert.Empty(windows.Keys.Except(linux.Keys));

        // Der Akzent: Unter Windows setzt ihn der Code in diesen Pinsel, hier folgt er der Ressource.
        Assert.All(
            windows.Where(brush => brush.Key is not ("DraftAccentBrush" or "DraftAccentHoverBrush" or "OnDraftAccentBrush" or "CheckMarkBrush")),
            brush => Assert.Equal(brush.Value, linux[brush.Key]));

        // Was unter Windows in jeder Fassung gleich ist, gilt hier in der dunklen.
        var always = XDocument.Load(Path.Combine(Sources, "App", "App.xaml")).Descendants()
            .Where(entry => entry.Name.LocalName == "SolidColorBrush" && entry.Parent!.Attribute(X + "Key") is null && entry.Attribute("Color")!.Value.StartsWith('#'))
            .ToDictionary(entry => entry.Attribute(X + "Key")!.Value, entry => entry.Attribute("Color")!.Value);
        Assert.Contains("StatusOnlineBrush", always.Keys);
        Assert.All(always, brush => Assert.Equal(brush.Value, linux[brush.Key]));

        static Dictionary<string, string> Brushes(string file, string theme)
            => XDocument.Load(Path.Combine(Sources, file)).Descendants()
                .Where(element => element.Name.LocalName == "ResourceDictionary.ThemeDictionaries")
                .Elements()
                .First(dictionary => dictionary.Attribute(X + "Key")!.Value == theme)
                .Elements()
                .Where(entry => entry.Name.LocalName == "SolidColorBrush")
                .ToDictionary(entry => entry.Attribute(X + "Key")!.Value, entry => entry.Attribute("Color")!.Value);
    }

    [Fact]
    public void In_high_contrast_the_controls_have_the_colours_of_the_surfaces()
    {
        foreach (var look in (string[])["ContrastDark", "ContrastLight"])
        {
            var palette = Look("Colors.axaml", look).Elements().Where(entry => entry.Name.LocalName == "Color").Select(entry => entry.Value).ToList();
            Assert.Equal(7, palette.Count);
            Assert.All(
                Look("Contrast.axaml", look).Elements(),
                brush => Assert.Contains(brush.Attribute("Color")!.Value, palette));
        }

        Assert.Equal(Keys("ContrastDark"), Keys("ContrastLight"));

        static IEnumerable<string> Keys(string look) => Look("Contrast.axaml", look).Elements().Select(brush => brush.Attribute(X + "Key")!.Value).Order();

        static XElement Look(string file, string look)
            => XDocument.Load(Path.Combine(Sources, "Linux", "Themes", file)).Descendants()
                .Single(element => element.Name.LocalName == "ResourceDictionary" && element.Attribute(X + "Key")?.Value.Contains(look, StringComparison.Ordinal) == true);
    }

    private static IEnumerable<(string File, XElement Element)> Elements()
    {
        var files = Directory.GetFiles(Path.Combine(Sources, "Linux"), "*.axaml", SearchOption.AllDirectories);
        Assert.Contains(files, file => file.EndsWith("MainWindow.axaml", StringComparison.Ordinal));
        return files.SelectMany(file => XDocument.Load(file).Descendants().Select(element => (Path.GetRelativePath(Sources, file), element)));
    }

    private static IEnumerable<(string File, XElement Element, XAttribute Attribute)> Attributes()
        => Elements().SelectMany(use => use.Element.Attributes().Select(attribute => (use.File, use.Element, attribute)));

    [Fact]
    public void A_view_names_no_colour_of_its_own()
    {
        var found = Attributes()
            .Where(use => !use.File.Contains("Themes", StringComparison.Ordinal))
            .Where(use => Regex.IsMatch(use.Attribute.Value, "^#[0-9A-Fa-f]{3,8}$")
                || (Regex.IsMatch(use.Attribute.Name.LocalName, "(Background|Foreground|Brush|Fill|Stroke|Color)$")
                    && !use.Attribute.Value.StartsWith('{')
                    && use.Attribute.Value is not "Transparent"))
            .Select(use => $"{use.File}: {use.Attribute}");

        Assert.Empty(found);
    }

    [Fact]
    public void No_view_contains_a_text_of_its_own()
    {
        string[] texts = ["Text", "Content", "Header", "Title", "ToolTip.Tip", "AutomationProperties.Name", "AutomationProperties.HelpText", "PlaceholderText", "Watermark"];
        var found = Attributes()
            .Where(use => texts.Contains(use.Attribute.Name.LocalName) && !use.Attribute.Value.StartsWith('{'))
            .Select(use => $"{use.File}: {use.Attribute}")
            .Concat(Directory.GetFiles(Path.Combine(Sources, "Linux"), "*.axaml", SearchOption.AllDirectories)
                .Where(file => !file.Contains("Themes", StringComparison.Ordinal))
                .SelectMany(file => XDocument.Load(file).DescendantNodes().OfType<XText>().Where(text => !string.IsNullOrWhiteSpace(text.Value)).Select(text => $"{Path.GetFileName(file)}: {text.Value.Trim()}")));

        Assert.Empty(found);
    }

    [Fact]
    public void Only_the_terminal_and_what_is_compared_letter_by_letter_have_a_font_of_their_own()
        => Assert.Empty(Attributes()
            .Where(use => (use.Attribute.Name.LocalName == "FontFamily" && use.Attribute.Value != "{StaticResource MonoFont}") || use.Attribute.Value == "FontFamily")
            .Select(use => use.File));

    [Fact]
    public void Bindings_are_compiled_everywhere()
    {
        Assert.DoesNotContain(Attributes(), use => use.Attribute.Value.StartsWith("{ReflectionBinding", StringComparison.Ordinal));
        Assert.DoesNotContain(Attributes(), use => use.Attribute.Name.LocalName == "CompileBindings" && use.Attribute.Value != "True");
        Assert.All(
            Elements().Where(use => use.Element.Name.LocalName == "DataTemplate").Select(use => use.Element),
            template => Assert.NotNull(template.Attribute(X + "DataType")));
    }
}
