namespace Dydus.Core;

/// <summary>
/// Every read and write of DYDUŚ's files in the user's profile (<c>%LOCALAPPDATA%\Dydus</c>) goes through
/// <see cref="Run"/>. WHY: the app and the CLI usually run elevated, and the user (or malware running as the user) can
/// replace a folder in the profile with a link, e.g. to <c>System32</c>. A write with the admin token would follow it.
/// The elevated entry points install a runner that does the work with the logged-on user's own rights, so Windows
/// refuses what the user couldn't do either. Without one (the notifier, tests) the work runs as the process.
/// </summary>
public static class UserProfile
{
    private static Action<Action> _runner = static work => work();

    /// <summary>Sets how profile work runs; called once at startup by the elevated entry points.</summary>
    public static void UseRunner(Action<Action> runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
    }

    /// <summary>Runs <paramref name="work"/> on files in the user's profile, synchronously, on this thread.</summary>
    /// <exception cref="UnauthorizedAccessException">The runner can't act as the user (e.g. no shell running).</exception>
    public static void Run(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        _runner(work);
    }

    /// <inheritdoc cref="Run(Action)"/>
    public static T Run<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        T result = default!;
        _runner(() => result = work());
        return result;
    }
}
