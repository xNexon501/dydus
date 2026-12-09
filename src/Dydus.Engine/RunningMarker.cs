namespace Dydus.Engine;

/// <summary>
/// Named mutexes that exist while a DYDUŚ app or CLI process runs. The installer waits until they are gone before it
/// replaces or removes the program files. WHY mutexes and not the installer's file-in-use check: the portable app runs
/// from its own extraction folder, not from the files the installer replaces, so only a name shows it is running; and
/// the installer must never close the app or CLI in the middle of a driver install.
/// </summary>
public static class RunningMarker
{
    /// <summary>The name in this session. The installer checks this and <see cref="GlobalName"/>; keep both in step with it.</summary>
    public const string Name = "DydusRunning";

    /// <summary>The name seen from every session (another user's installer, fast user switching).</summary>
    public const string GlobalName = @"Global\" + Name;

    private static readonly List<Mutex> _held = [];

    /// <summary>
    /// Creates (or opens) both mutexes and keeps them until the process ends. Never throws: a name it can't create
    /// only means an installer will not wait for this process.
    /// </summary>
    public static void Hold()
    {
        foreach (string name in new[] { Name, GlobalName })
        {
            try
            {
                // Not owned: an installer only checks that the name exists, and the handle closes when the process ends.
                _held.Add(new Mutex(initiallyOwned: false, name));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                // WHY ignored: a Global name needs SeCreateGlobalPrivilege (a non-elevated CLI may lack it), and another
                // process may have taken the name with a DACL that shuts us out.
            }
        }
    }
}
