using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// Deletes the folders with downloads and unpacked packages that a run or a check left behind because Windows or DYDUŚ stopped in
/// the middle of it: up to 4 GB each for a graphics driver. A run that ends normally deletes its own.
/// </summary>
public static class WorkCleanup
{
    /// <summary>
    /// WHY a day: another DYDUŚ (the command line) may be working in one, and what a check unpacked stays as long as its results
    /// are on the screen. One with an open file is left alone at any age, for example while NVIDIA's setup still runs from it.
    /// </summary>
    private static readonly TimeSpan _minimumAge = TimeSpan.FromDays(1);

    /// <returns>How many folders were deleted.</returns>
    /// <exception cref="UnauthorizedAccessException">The work folder can't be trusted.</exception>
    /// <exception cref="IOException">The work folder can't be read.</exception>
    public static int Run() => Directory.Exists(Path.Combine(SecureDirectory.Root, "work"))
        ? Run(SecureDirectory.Ensure("work"), SecureDirectory.IsAdminOnly)
        : 0;

    /// <param name="allowed">WHY only what nobody else can change: see <see cref="PortableCleanup.Run"/>.</param>
    internal static int Run(DirectoryInfo work, Func<DirectoryInfo, bool> allowed) => PortableCleanup.DeleteCopies(work, except: null, allowed, _minimumAge);
}
