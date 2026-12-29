using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Dydus.Core;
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
    private static readonly Lazy<IReadOnlyDictionary<string, string>> _russian = new(() => Read("ru-RU"));

    /// <summary>The endings of a text that comes in one form per <see cref="PluralForm"/>.</summary>
    private static readonly string[] _forms = [.. Enum.GetNames<PluralForm>().Select(f => "_" + f)];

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

    private static IReadOnlyDictionary<string, string> In(string language) => (language switch { "pl" => _polish, "ru" => _russian, _ => _english }).Value;

    [Theory]
    [InlineData("pl")]
    [InlineData("ru")]
    public void EveryLanguageHasTheSameTextsWithTheSamePlaceholders(string language)
    {
        var texts = In(language);
        Assert.Equal(_english.Value.Keys.Order(StringComparer.Ordinal), texts.Keys.Order(StringComparer.Ordinal));
        Assert.All(_english.Value, e =>
        {
            // WHY not the English form for 1 itself: it says "1 driver" without a placeholder, and in Russian that form is also for 21.
            string like = language == "ru" && IsForOne(e.Key) ? _english.Value[ManyOf(e.Key)] : e.Value;
            Assert.Equal(Placeholders(like), Placeholders(texts[e.Key]));
        });
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    [InlineData("ru")]
    public void TheFileSaysWhichLanguageItIs(string language) => Assert.Equal(language, In(language)["Plural_Rule"]);

    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    [InlineData("ru")]
    public void ATextWithANumberHasEveryForm(string language)
    {
        var texts = In(language);
        var counted = texts.Keys.Where(IsForOne).Select(k => k[..^"_One".Length]).ToList();

        Assert.NotEmpty(counted);
        Assert.All(counted, k => Assert.All(_forms, f => Assert.False(string.IsNullOrWhiteSpace(texts.GetValueOrDefault(k + f)), k + f)));
    }

    [Fact]
    public void Russian_TheFormForOneShowsTheNumber() =>
        Assert.All(_russian.Value.Where(t => IsForOne(t.Key)), t => Assert.Contains("{0}", t.Value, StringComparison.Ordinal));

    [Theory]
    [InlineData(1, "1 обновление")]
    [InlineData(3, "3 обновления")]
    [InlineData(11, "11 обновлений")]
    [InlineData(21, "21 обновление")]
    [InlineData(24, "24 обновления")]
    [InlineData(25, "25 обновлений")]
    public void Russian_TheWordFollowsTheNumber(int number, string expected) =>
        Assert.Equal(expected, string.Format(CultureInfo.InvariantCulture, _russian.Value[$"Results_UpdateCount_{Plurals.Of(number, "ru")}"], number));

    /// <summary>A text left in English by mistake, or a Latin letter that only looks like a Cyrillic one inside a word.</summary>
    [Fact]
    public void Russian_IsInCyrillic()
    {
        Assert.All(_russian.Value, t => Assert.False(MixedWord().IsMatch(t.Value), $"{t.Key}: {MixedWord().Match(t.Value).Value}"));
        Assert.All(
            _russian.Value.Where(t => _english.Value[t.Key] == t.Value && _polish.Value[t.Key] != t.Value),
            t => Assert.Fail($"{t.Key} is still in English: {t.Value}"));
    }

    private static bool IsForOne(string key) => key.EndsWith("_One", StringComparison.Ordinal);

    private static string ManyOf(string key) => key[..^"_One".Length] + "_Many";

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
        Assert.All(_english.Value.Concat(_polish.Value).Concat(_russian.Value), t => Assert.False(t.Value.Contains('\u2013', StringComparison.Ordinal) || t.Value.Contains('\u2014', StringComparison.Ordinal), t.Key));

    [GeneratedRegex(@"\{\d+")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"[A-Za-z]\p{IsCyrillic}|\p{IsCyrillic}[A-Za-z]")]
    private static partial Regex MixedWord();
}
