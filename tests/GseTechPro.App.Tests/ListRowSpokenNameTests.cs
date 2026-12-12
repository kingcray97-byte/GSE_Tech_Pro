using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using GseTechPro.App.ViewModels;
using GseTechPro.Core.Models;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>
/// A list row with no name of its own is read out by a screen reader as its ToString(). A record's built-in
/// ToString() is a dump of every property, and a class's is its type name, so every row type needs its own.
/// </summary>
public sealed class ListRowSpokenNameTests
{
    [Fact]
    public void EverySelectableListRow_HasASpokenName()
    {
        var xaml = File.ReadAllText(MainWindowXamlPath());
        var rowTypes = new HashSet<string>();
        foreach (Match list in Regex.Matches(xaml, @"<(ListView|GridView|ComboBox)\s.*?</\1>", RegexOptions.Singleline))
        {
            var template = Regex.Match(list.Value, @"<DataTemplate x:DataType=""(?:\w+:)?(\w+)""");
            // GridView buttons carry their name on the template's root element instead.
            if (template.Success && !list.Value.Contains("AutomationProperties.Name=\"{x:Bind"))
                rowTypes.Add(template.Groups[1].Value);
        }

        Assert.Contains(nameof(OnboardTestRow), rowTypes);
        var types = typeof(MainShellViewModel).Assembly.GetTypes().Concat(typeof(Asset).Assembly.GetTypes()).ToLookup(t => t.Name);
        var silent = rowTypes.Where(name => !types[name].Any(HasOwnToString)).ToList();
        Assert.True(silent.Count == 0, "Override ToString() with a short spoken name on: " + string.Join(", ", silent));
    }

    [Fact]
    public void Rows_SayWhatTheyShow()
    {
        Assert.Equal("Cooling fan, Actuator test",
            new OnboardTestRow("id", "Cooling fan", "Actuator test", "", "", "", "Package", "").ToString());
        Assert.Equal("Onboard Test", new SidebarItem("OemOnboardTest", "Onboard Test", "").ToString());
        Assert.Equal("GSE-1, Equipment, InService", new Asset { AssetNumber = "GSE-1" }.ToString());
    }

    private static bool HasOwnToString(Type type)
    {
        var method = type.GetMethod(nameof(ToString), Type.EmptyTypes)!;
        return method.DeclaringType != typeof(object) && !method.IsDefined(typeof(CompilerGeneratedAttribute), false);
    }

    private static string MainWindowXamlPath([CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "GseTechPro.App", "MainWindow.xaml");
}
