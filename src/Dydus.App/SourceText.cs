using Dydus.Engine;
using Dydus.Sources;

namespace Dydus.App;

/// <summary>
/// What the user reads when a source gave nothing: who it was, whose fault it is as far as the error tells, and what helps. WHY not
/// the error itself: it is a technical English text, which the log has.
/// </summary>
internal static class SourceText
{
    /// <summary>For the results: a line per kind of problem, however many sources have it, and a last one with what it means.</summary>
    public static IEnumerable<string> Warnings(CheckRun run)
    {
        foreach (var kind in run.Failures.GroupBy(f => f.Problem))
        {
            string names = string.Join(", ", kind.Select(f => f.Devices > 0 ? Strings.Format("Source_Devices", f.Source, f.Devices) : f.Source));
            string text = Strings.Format($"Source_{kind.Key}", names);

            // WHY only when another one answered: that proves the PC's connection. Windows' own opinion can be wrong.
            yield return kind.Key == SourceProblem.NoAnswer
                ? $"{text} {Strings.Get(run.InternetWorks ? "Source_InternetWorks" : "Source_CheckInternet")}"
                : text;
        }

        if (run.Failures.Count > 0)
        {
            yield return Strings.Get("Source_Missing");
        }
    }

    /// <summary>For one source that was asked by itself: a graphics card's maker, GitHub.</summary>
    /// <param name="mayHaveInternet">What Windows says, when no other source was asked.</param>
    public static string Answer(SourceFailure failure, bool mayHaveInternet = true) =>
        failure.Problem == SourceProblem.NoAnswer && !mayHaveInternet
            ? Strings.Get("Answer_NoInternet")
            : Strings.Format($"Answer_{failure.Problem}", failure.Source);

    /// <summary>For the line of a step of the check.</summary>
    public static string Short(SourceProblem problem) => Strings.Get($"Step_{problem}");
}
