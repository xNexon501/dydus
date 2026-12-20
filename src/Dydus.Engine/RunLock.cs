using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// The machine-wide lock every run that installs drivers or writes the history takes (update, rollback, from the
/// CLI or the app). WHY: two runs would install at the same time, double the catalog request rate, and each would
/// save its own copy of the history over the other's.
/// </summary>
public static class RunLock
{
    /// <summary>
    /// An exclusively opened lock file in the admin-only work folder, or null when another run holds it. While it is
    /// held Windows does not go to sleep (<see cref="KeepAwake"/>): every download and install runs under it.
    /// A lock file and not a Mutex: a Mutex must be released by the thread that took it, and a run continues on
    /// other threads after each await.
    /// </summary>
    public static IDisposable? TryTake()
    {
        string path = Path.Combine(SecureDirectory.Ensure("work").FullName, "update.lock");
        FileStream file;
        try
        {
            file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            return null;
        }

        return new Held(file, KeepAwake.Start("DYDUŚ is installing or changing drivers"));
    }

    private sealed class Held(FileStream file, KeepAwake? awake) : IDisposable
    {
        public void Dispose()
        {
            awake?.Dispose();
            file.Dispose();
        }
    }
}
