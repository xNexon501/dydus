using System.Text.RegularExpressions;
using System.Xml.Linq;
using Dydus.Sources;

namespace Dydus.Engine.Tests;

/// <summary>
/// The app's texts, read from their files. WHY here: the app itself has no tests, and a missing text shows its key ("Source_Busy") to
/// the user, only on the day the rare thing it is for happens.
/// </summary>
public partial class AppStringsTests
{
    private static readonly Lazy<IReadOnlyDictionary<string, string>> _english = new(() => Read("en-US"));
    private static readonly Lazy<IReadOnlyDictionary<string, string>> _polish = new(() => Read("pl-PL"));

    private static Dictionary<string, string> Read(string language)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Dydus.slnx")))
        {
            root = root.Parent;
        }

        string file = Path.Combine(root?.FullName ?? throw new DirectoryNotFoundException("Repo root not found."), "src", "Dydus.App", "Strings", language, "Resources.resw");
        return XDocument.Load(file).Root!.Elements("data").ToDictionary(d => (string)d.Attribute("name")!, d => (string)d.Element("value")!);
    }

    [Fact]
    public void BothLanguagesHaveTheSameTextsWithTheSamePlaceholders()
    {
        Assert.Equal(_english.Value.Keys.Order(StringComparer.Ordinal), _polish.Value.Keys.Order(StringComparer.Ordinal));
        Assert.All(_english.Value, e => Assert.Equal(Placeholders(e.Value), Placeholders(_polish.Value[e.Key])));
    }

    private static IEnumerable<string> Placeholders(string text) => Placeholder().Matches(text).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal);

    [Fact]
    public void EveryKindOfProblemHasItsTexts()
    {
        string[] keys =
        [
            .. Enum.GetNames<SourceProblem>().SelectMany(p => (string[])[$"Answer_{p}", $"Step_{p}"]),
            .. Enum.GetNames<ErrorCause>().Select(c => $"Cause_{c}"),
            .. Enum.GetValues<InstallReason>()
                .Where(r => r is not (InstallReason.None or InstallReason.Cancelled or InstallReason.NoRestorePoint or InstallReason.DeviceProblem))
                .Select(r => $"Reason_{r}"),
        ];

        Assert.All(keys, k => Assert.True(_english.Value.ContainsKey(k), k));
    }

    [Fact]
    public void NoLongDashes() =>
        Assert.All(_english.Value.Concat(_polish.Value), t => Assert.False(t.Value.Contains('\u2013', StringComparison.Ordinal) || t.Value.Contains('\u2014', StringComparison.Ordinal), t.Key));

    [GeneratedRegex(@"\{\d+")]
    private static partial Regex Placeholder();
}
