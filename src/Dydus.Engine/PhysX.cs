using Dydus.Windows;
using Dydus.Windows.Trust;
using Microsoft.Win32;

namespace Dydus.Engine;

/// <summary>
/// NVIDIA's PhysX as a driver package installs it: a program of its own in Windows' list of apps, with NVIDIA's own
/// uninstaller. Seen in a VM with 621.47 (PhysX 9.26.0904): there is no MSI, the uninstaller is a function of NVIDIA's
/// installer library, and with <c>-silent</c> it takes a second, deletes the files, registry keys and its <c>PATH</c> entry,
/// and leaves the display and the HDMI audio driver alone. A PhysX that an old game brought (an MSI) is not this one and
/// is never touched.
/// </summary>
internal static class PhysX
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{B2FE1952-0186-46C3-BAEC-A80AA35AC5B8}_Display.PhysX";

    /// <summary>NVIDIA's exit code for "done, Windows has to restart".</summary>
    private const int RestartNeeded = 1;

    private static readonly TimeSpan _timeout = TimeSpan.FromMinutes(3);

    public static bool IsInstalled()
    {
        using var key = Registry.LocalMachine.OpenSubKey(UninstallKey);
        return key is not null;
    }

    /// <summary>Runs NVIDIA's uninstaller. Needs an elevated process.</summary>
    /// <returns>Whether Windows has to restart to finish it.</returns>
    /// <exception cref="PackageVerificationException">The uninstaller is not signed by NVIDIA.</exception>
    /// <exception cref="IOException">It is missing, or PhysX is still there after it.</exception>
    public static bool Uninstall()
    {
        // WHY not the command in the registry: only this one library is known, and its signature is checked right here.
        string library = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "Installer2", "InstallerCore", "NVI2.DLL");
        if (!File.Exists(library))
        {
            throw new IOException("NVIDIA's uninstaller is not there; remove PhysX in Windows Settings, Installed apps");
        }

        var check = SignatureVerifier.VerifyFile(library, acceptRevocationOffline: true);
        if (!check.IsTrusted || ExpectedSigner.Nvidia.Mismatch(check.Chain) is not null)
        {
            throw new PackageVerificationException($"NVIDIA's uninstaller was refused: {(check.IsTrusted ? ExpectedSigner.Nvidia.Mismatch(check.Chain) : check.Describe())}");
        }

        var temp = SecureDirectory.CreateUnique("work");
        bool stillRuns = false;
        try
        {
            // The library is 32-bit, so it needs the 32-bit rundll32.
            string rundll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "rundll32.exe");

            // WHY the comma with the function: quoted together with the path, rundll32 finds neither and waits in an error box (seen in a VM).
            var run = InstallerProcess.RunAsync(rundll, [library, ",UninstallPackage", "Display.PhysX", "-silent"], temp.FullName, _timeout).GetAwaiter().GetResult();
            stillRuns = run.TimedOut;

            // WHY the list of apps decides and not the exit code: rundll32 also ends with 0 when it could not start the function.
            return IsInstalled()
                ? throw new IOException(run.TimedOut ? "NVIDIA's uninstaller is still running" : $"PhysX is still installed, NVIDIA's uninstaller ended with code 0x{run.ExitCode:X8}")
                : run.ExitCode == RestartNeeded;
        }
        finally
        {
            // WHY kept then: it still works with its files there.
            if (!stillRuns)
            {
                DeleteWork(temp);
            }
        }
    }

    /// <summary>WHY several tries: a helper of the uninstaller keeps its log in the folder open for a moment after the end (seen in a VM).</summary>
    private static void DeleteWork(DirectoryInfo folder)
    {
        for (int tries = 1; ; tries++)
        {
            try
            {
                folder.Delete(recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (tries == 10)
                {
                    // It stays: only administrators can open it, and it holds a small log.
                    return;
                }

                Thread.Sleep(500);
            }
        }
    }
}
