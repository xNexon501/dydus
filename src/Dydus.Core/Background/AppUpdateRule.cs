using Dydus.Core.Logging;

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

    /// <summary>
    /// How the log of an update or an install of DYDUŚ ends, said by the first start after it; null when this start can't tell.
    /// </summary>
    /// <param name="kind"><see cref="LogKind.AppUpdate"/> or <see cref="LogKind.AppInstall"/>.</param>
    /// <param name="outcome">What came of an update (<see cref="Outcome"/>).</param>
    /// <param name="before">The version that started the installer.</param>
    /// <param name="installedApp">This start is the installed app, not a portable one.</param>
    public static (LogResult Result, string Text)? Ending(LogKind kind, AppUpdateOutcome? outcome, AppVersion? before, AppVersion running, bool installedApp)
    {
        ArgumentNullException.ThrowIfNull(running);
        if (kind == LogKind.AppUpdate)
        {
            return outcome is null ? null
                : outcome.Installed ? (LogResult.Succeeded, $"{ProductInfo.Name} {running} was opened, the update went in")
                : (LogResult.Failed, $"{ProductInfo.Name} {running} was opened, the update to {outcome.Version} did not go in");
        }

        // WHY the version too: an older installed app was there before and says nothing about this install. The installer opens
        // the installed app at its end, so a portable one that opens first means it never got there.
        return installedApp && (before is null || running >= before)
            ? (LogResult.Succeeded, $"the installed {ProductInfo.Name} {running} was opened")
            : (LogResult.Failed, $"the {(installedApp ? "installed" : "portable")} {ProductInfo.Name} {running} was opened, not the one that was to be installed");
    }
}
