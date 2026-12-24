namespace Dydus.Cli;

/// <summary>
/// What the command line's exit code says; <c>dydus --help</c> and the README list them, so scripts rely on them: 0 done or nothing
/// to do, 1 wrong use, 2 could not start, 3 something failed or could not be checked, 4 not elevated, 130 cancelled.
/// </summary>
internal static class ExitCodes
{
    /// <summary>
    /// Everything went well, and Windows has to restart to finish it. WHY 3010: <c>ERROR_SUCCESS_REBOOT_REQUIRED</c>, which Windows
    /// Installer ends with in the same case, so deployment tools already know it.
    /// </summary>
    public const int RestartNeeded = 3010;

    /// <summary><paramref name="exitCode"/>, or <see cref="RestartNeeded"/> when all went well. WHY a failure stays one: it needs a look, a restart does not mend it.</summary>
    public static int With(int exitCode, bool restart) => exitCode == 0 && restart ? RestartNeeded : exitCode;
}
