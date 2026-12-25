using Dydus.Engine;
using Dydus.Sources;

namespace Dydus.App;

/// <summary>What the user reads when a source gave nothing: who it was, whose fault it is as far as the error tells, and what helps.</summary>
internal static class SourceText
{
    /// <summary>For the results: one line, and a row for each source to unfold. Null when all of them answered.</summary>
    public static (Fault Line, IReadOnlyList<FaultRow> Rows)? Failed(CheckRun run) => run.Failures.Count == 0
        ? null
        : (new Fault(Title(run.Failures), Strings.Get("Sources_Body")),
            [.. run.Failures.Select(f => new FaultRow(f.Devices > 0 ? Strings.Format("Source_Devices", f.Source, f.Devices) : f.Source, Why(f, run.InternetWorks), f.Technical))]);

    // WHY only the number of more than two: with the names the line would not fit, and they are in the rows.
    private static string Title(IReadOnlyList<SourceFailure> failures) => failures.Count > 2
        ? Strings.Format("Sources_TitleMany", failures.Count)
        : Strings.Format("Sources_Title", string.Join(", ", failures.Select(f => f.Source)));

    // WHY only when another source answered: that proves the PC's connection. Windows' own opinion can be wrong.
    private static string Why(SourceFailure failure, bool internetWorks) => failure.Problem == SourceProblem.NoAnswer && internetWorks
        ? Strings.Get("Sources_InternetWorks")
        : Fault.Because(ErrorCauses.Of(failure.Problem));

    /// <summary>For one source that was asked by itself: a graphics card's maker, GitHub.</summary>
    /// <param name="mayHaveInternet">What Windows says, when no other source was asked.</param>
    public static string Answer(SourceFailure failure, bool mayHaveInternet = true) =>
        failure.Problem == SourceProblem.NoAnswer && !mayHaveInternet
            ? Strings.Get("Answer_NoInternet")
            : Strings.Format($"Answer_{failure.Problem}", failure.Source);

    /// <summary>For the line of a step of the check.</summary>
    public static string Short(SourceProblem problem) => Strings.Get($"Step_{problem}");
}
