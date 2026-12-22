namespace Dydus.Core.Background;

/// <summary>What came of an update of DYDUŚ itself, said once at the next start.</summary>
/// <param name="Version">The version that runs now when it went in, else the one that did not.</param>
public sealed record AppUpdateOutcome(AppVersion Version, bool Installed);

/// <summary>When the app speaks about a newer DYDUŚ.</summary>
public static class AppUpdateRule
{
    /// <summary>Whether the results show the line about <paramref name="latest"/>.</summary>
    /// <param name="closed">The version whose line the user closed (<see cref="Settings.AppSettings.ClosedRelease"/>).</param>
    public static bool ShowsLine(AppVersion latest, AppVersion running, string? closed)
    {
        ArgumentNullException.ThrowIfNull(latest);
        ArgumentNullException.ThrowIfNull(running);
        return latest.IsNewerThan(running) && (AppVersion.Parse(closed) is not { } old || latest.IsNewerThan(old));
    }

    /// <summary>
    /// What came of the update that was started before this start; null when none was. WHY by the running version: the installer
    /// works after the app closed, so nobody else can tell.
    /// </summary>
    /// <param name="updatingTo"><see cref="Settings.AppSettings.UpdatingTo"/>.</param>
    public static AppUpdateOutcome? Outcome(string? updatingTo, AppVersion running)
    {
        ArgumentNullException.ThrowIfNull(running);
        return AppVersion.Parse(updatingTo) is not { } target ? null
            : running >= target ? new AppUpdateOutcome(running, Installed: true)
            : new AppUpdateOutcome(target, Installed: false);
    }
}
