using System.Diagnostics;
using Dydus.Core.Gpu;
using Dydus.Windows;
using Dydus.Windows.Trust;
using Microsoft.Win32;

namespace Dydus.Engine;

/// <summary>Microsoft's Visual C++ runtime went in, because AMD Software needs it.</summary>
public sealed record VisualCppInstalled(string Version) : UpdateEvent;

/// <summary>The runtime's installer from a package, checked.</summary>
internal sealed record VisualCppPackage(string Path, Version Version);

/// <summary>
/// Microsoft's Visual C++ runtime (x64), which AMD puts into the installer of AMD Software. WHY needed: on a fresh Windows (seen in
/// a VM) the app's MSI goes in without it, but the app does not start and gets no logon task. It is never uninstalled again:
/// other programs use it too.
/// </summary>
internal static class VisualCppRuntime
{
    private const string Key = @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64";
    private const string FileName = "VC_redist.x64.exe";
    private const int NewerIsThere = 1638;
    private const int RestartStarted = 1641;
    private const int RestartNeeded = 3010;

    private static readonly TimeSpan _timeout = TimeSpan.FromMinutes(5);

    /// <summary>The runtime's installer among <paramref name="programs"/>, or null. Their names say nothing, so each is looked into.</summary>
    /// <param name="acceptRevocationOffline">See <see cref="SignatureVerifier.VerifyFile"/>.</param>
    public static VisualCppPackage? Find(IEnumerable<string> programs, bool acceptRevocationOffline)
    {
        foreach (string program in programs)
        {
            // WHY the signature first: what a file says about itself counts only then.
            if (Problem(program, acceptRevocationOffline) is null
                && FileVersionInfo.GetVersionInfo(program) is var info
                && string.Equals(info.OriginalFilename, FileName, StringComparison.OrdinalIgnoreCase)
                && VisualCppVersion.Parse(info.FileVersion) is { } version)
            {
                return new VisualCppPackage(program, version);
            }
        }

        return null;
    }

    /// <summary>Installs the runtime when there is none, or an older one. Needs an elevated process.</summary>
    /// <param name="package">Null when AMD's installer has none.</param>
    /// <param name="temp">An admin-only folder.</param>
    /// <param name="acceptRevocationOffline">See <see cref="SignatureVerifier.VerifyFile"/>.</param>
    /// <returns>Whether Windows has to restart to finish it.</returns>
    /// <exception cref="PackageVerificationException">The file changed since it was checked.</exception>
    /// <exception cref="IOException">It did not go in.</exception>
    public static bool Ensure(VisualCppPackage? package, string temp, bool acceptRevocationOffline, IProgress<UpdateEvent>? progress)
    {
        var installed = Installed();
        if (package is null)
        {
            return installed is null ? throw new IOException("AMD Software needs Microsoft's Visual C++ runtime (x64), which is not in this package; install it from Microsoft first") : false;
        }

        if (!VisualCppVersion.IsNeeded(installed, package.Version))
        {
            return false;
        }

        using var pin = new FileStream(package.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Problem(package.Path, acceptRevocationOffline) is { } problem)
        {
            throw new PackageVerificationException(problem);
        }

        var run = InstallerProcess.RunAsync(package.Path, ["/install", "/quiet", "/norestart"], temp, _timeout).GetAwaiter().GetResult();
        if (run.TimedOut)
        {
            throw new InstallerStillRunsException("The installer of Microsoft's Visual C++ runtime, which AMD Software needs, is still running");
        }

        if (run.ExitCode == NewerIsThere)
        {
            return false;
        }

        if (run.ExitCode is not (0 or RestartStarted or RestartNeeded))
        {
            throw new IOException($"Microsoft's Visual C++ runtime, which AMD Software needs, was not installed: code {run.ExitCode}");
        }

        progress?.Report(new VisualCppInstalled(package.Version.ToString(3)));
        return run.ExitCode is RestartStarted or RestartNeeded;
    }

    private static Version? Installed()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Key);
        return key?.GetValue("Installed") is 1 ? VisualCppVersion.Parse(key.GetValue("Version") as string) : null;
    }

    private static string? Problem(string path, bool acceptRevocationOffline)
    {
        var check = SignatureVerifier.VerifyFile(path, acceptRevocationOffline);
        string? problem = check.IsTrusted ? ExpectedSigner.Microsoft.Mismatch(check.Chain) : check.Describe();
        return problem is null ? null : $"{Path.GetFileName(path)} was refused: {problem}";
    }
}
