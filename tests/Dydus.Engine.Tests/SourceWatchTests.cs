using System.Net;
using System.Text.Json;
using Dydus.Sources;
using static Dydus.Engine.Tests.SourceWatch;

namespace Dydus.Engine.Tests;

/// <summary>The weekly look at the driver sources (<see cref="SourceWatch"/>), and what it says about what it finds.</summary>
public class SourceWatchTests(ITestOutputHelper output)
{
    private static readonly HashSet<string> _none = [];

    /// <summary>
    /// The one test that uses the network, and no normal run starts it. The workflow "Source watch" does once a week. By hand:
    /// <code>dotnet run --project tests/Dydus.Engine.Tests -- -explicit only -method "*EverySource*" -showLiveOutput</code>
    /// SOURCE_WATCH_REPORT: a file for the report. SOURCE_WATCH_REFUSING: the sources that are known to turn away the machine it runs
    /// on, separated by semicolons.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task EverySource_AnswersAsExpected()
    {
        HashSet<string> refusing = [.. (Environment.GetEnvironmentVariable("SOURCE_WATCH_REFUSING") ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
        Assert.Subset(All.Select(p => p.Source).ToHashSet(), refusing);
        string? file = Environment.GetEnvironmentVariable("SOURCE_WATCH_REPORT");

        // WHY so long: a server that is being restarted or renewed is no news. By hand nobody wants to wait for that.
        var pause = string.IsNullOrEmpty(file) ? TimeSpan.Zero : TimeSpan.FromMinutes(15);
        var answers = await AskAsync(All, refusing, pause, output.WriteLine, TestContext.Current.CancellationToken);

        string report = Report(answers, refusing);
        foreach (string line in report.Split('\n'))
        {
            // One by one: xUnit writes a line break inside a text as "\n".
            output.WriteLine(line);
        }

        if (!string.IsNullOrEmpty(file))
        {
            await File.WriteAllTextAsync(file, report, TestContext.Current.CancellationToken);
        }

        Assert.False(answers.Any(a => NeedsALook(a, refusing)), "Not every source answered as expected, see the report above.");
    }

    [Fact]
    public void VerdictOf_TellsARefusalFromAChange()
    {
        Assert.Equal(Verdict.NoAnswer, VerdictOf(new SourceException("403") { Status = HttpStatusCode.Forbidden }));
        Assert.Equal(Verdict.NoAnswer, VerdictOf(new SourceException("503") { Status = HttpStatusCode.ServiceUnavailable }));
        Assert.Equal(Verdict.NoAnswer, VerdictOf(new SourceBusyException("slow down")));
        Assert.Equal(Verdict.NoAnswer, VerdictOf(new SourceException("failed", new HttpRequestException(HttpRequestError.NameResolutionError))));
        Assert.Equal(Verdict.NoAnswer, VerdictOf(new OperationCanceledException()));

        Assert.Equal(Verdict.Changed, VerdictOf(new SourceException("404") { Status = HttpStatusCode.NotFound }));
        Assert.Equal(Verdict.Changed, VerdictOf(new SourceException("wrapped", new SourceException("400") { Status = HttpStatusCode.BadRequest })));
        Assert.Equal(Verdict.Changed, VerdictOf(new SourceException("no such table on the page")));
        Assert.Equal(Verdict.Changed, VerdictOf(new SourceException("not JSON", new JsonException())));
        Assert.Equal(Verdict.Changed, VerdictOf(new InvalidOperationException("a fault of the app")));
    }

    [Fact]
    public async Task Ask_AsksOnlyThoseWithAProblemAgain()
    {
        int good = 0, shaky = 0, broken = 0, refused = 0;
        Probe[] probes =
        [
            new("Good", "", (_, _) => Task.FromResult($"{++good}")),
            new("Shaky", "", (_, _) => ++shaky == 1 ? throw new SourceException("later") { Status = HttpStatusCode.BadGateway } : Task.FromResult("here")),
            new("Broken", "", (_, _) => throw new SourceException($"try {++broken}")),
            new("Refused", "", (_, _) => throw new SourceException($"{++refused}") { Status = HttpStatusCode.Forbidden }),
        ];

        var answers = await AskAsync(probes, new HashSet<string> { "Refused" }, TimeSpan.Zero, _ => { }, TestContext.Current.CancellationToken);

        Assert.Equal([Verdict.Good, Verdict.Good, Verdict.Changed, Verdict.NoAnswer], answers.Select(a => a.Verdict));
        Assert.Equal((1, 2, 2, 1), (good, shaky, broken, refused));
        Assert.Equal("try 2", answers[2].Text);
    }

    [Fact]
    public void Report_FirstLineNamesTheSources()
    {
        Answer[] answers =
        [
            new("NVIDIA", "a card", Verdict.Good, "610.47", TimeSpan.FromSeconds(1.25)),
            new("Dell", "a laptop", Verdict.NoAnswer, "Dell answered 403", TimeSpan.Zero),
            new("HP", "a board", Verdict.Changed, "no such file", TimeSpan.Zero),
        ];

        Assert.StartsWith("Need a look: Dell; HP\n", Report(answers, _none), StringComparison.Ordinal);

        string known = Report(answers, new HashSet<string> { "Dell" });
        Assert.StartsWith("Need a look: HP\n", known, StringComparison.Ordinal);
        Assert.Contains("| Dell | a laptop | no answer, as known | 0.0 |", known, StringComparison.Ordinal);
        Assert.StartsWith("All driver sources answer as expected.\n", Report(answers[..1], _none), StringComparison.Ordinal);
    }

    /// <summary>What a server answers ends up in a public issue.</summary>
    [Fact]
    public void Report_TextFromOutsideStaysText()
    {
        string report = Report([new("HP", "a board", Verdict.Changed, "` @somebody\n# title | <img>" + new string('x', 1000), TimeSpan.Zero)], _none);

        string line = Assert.Single(report.Split('\n'), l => l.Contains("@somebody", StringComparison.Ordinal));
        Assert.StartsWith("- **HP** (a board): `' @somebody # title / <img>xxx", line, StringComparison.Ordinal);
        Assert.EndsWith("xxx...`", line, StringComparison.Ordinal);
        Assert.Equal(2, line.Count(c => c == '`'));
        Assert.True(line.Length < 500);
    }
}
