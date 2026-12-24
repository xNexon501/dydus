using System.Xml;
using System.Xml.Linq;
using Dydus.Core.Gpu;
using Dydus.Windows;
using Dydus.Windows.Trust;
using Microsoft.Win32;

namespace Dydus.Engine;

/// <summary>AMD Software (the app) in Windows.</summary>
internal enum AmdAppState
{
    None,

    /// <summary>The app alone, as DYDUŚ installs it.</summary>
    Alone,

    /// <summary>AMD's own setup brought it, with recording and the rest.</summary>
    MakersSetup,
}

/// <summary>What came of an install of AMD Software that did not fail.</summary>
internal enum AmdAppResult
{
    Installed,
    RestartNeeded,

    /// <summary>This very version is there already.</summary>
    SameIsThere,

    /// <summary>A newer one is there and stays: another AMD card in the PC has a newer driver.</summary>
    NewerIsThere,
}

/// <summary>An installer did not end in time and still works, so its files must stay.</summary>
internal sealed class InstallerStillRunsException(string message) : IOException(message)
{
    /// <summary><paramref name="install"/>, with a call of <paramref name="keepFiles"/> when its installer still runs.</summary>
    public static Func<AmdAppResult> Watch(Func<AmdAppResult> install, Action keepFiles) => () =>
    {
        try
        {
            return install();
        }
        catch (InstallerStillRunsException)
        {
            keepFiles();
            throw;
        }
    };
}

/// <summary>AMD Software from a package, checked and ready to go in.</summary>
/// <param name="MsiPath">In an admin-only folder.</param>
/// <param name="ProductCode">Belongs to this very version.</param>
/// <param name="Version">The app's version; null when the MSI names none that can be compared.</param>
/// <param name="Runtime">What the app needs from Microsoft; null when AMD's installer does not have it.</param>
/// <param name="AcceptRevocationOffline">See <see cref="AmdSoftware.Installer"/>.</param>
internal sealed record AmdApp(string MsiPath, string ProductCode, Version? Version, VisualCppPackage? Runtime, bool AcceptRevocationOffline = false);

/// <summary>
/// AMD's app with the card's settings, from its own MSI in AMD's driver package. WHY the MSI and not the installer around it:
/// that one also brings recording and the VR add-on. AMD's telemetry (AUEP) is in neither. The MSI makes the app's logon task,
/// its shortcuts and its registry keys itself. Its uninstall leaves some of that behind (<see cref="RemoveLeftovers"/>).
/// </summary>
internal static class AmdSoftware
{
    /// <summary>The entry AMD's own setup makes in the list of installed programs ("AMD Software").</summary>
    private const string SetupKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AMD Catalyst Install Manager";

    private const int Success = 0;
    private const int AlreadyRunning = 1618;
    private const int RestartStarted = 1641;
    private const int RestartNeeded = 3010;

    /// <summary>WHY so long: the install alone took 75 s in a VM, and a slow disk takes a multiple of that.</summary>
    private static readonly TimeSpan _timeout = TimeSpan.FromMinutes(10);

    /// <summary>The first bytes of an MSI (an OLE compound file).</summary>
    private static readonly byte[] _msiStart = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private static readonly byte[] _programStart = "MZ"u8.ToArray();

    /// <summary>The app's logon task, in the root folder of Task Scheduler.</summary>
    private const string TaskName = "StartCN";

    /// <summary>The app's package for Explorer's context menu.</summary>
    private const string MenuPackage = "AdvancedMicroDevicesInc-RSXCM_v2es6h43hjn86";

    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AMD", "CNext");

    /// <summary>What the logon task starts.</summary>
    private static string Starter => Path.Combine(Folder, "CNext", "cncmd.exe");

    /// <summary>
    /// Removes a package from Windows by its family name (<see cref="GpuOptionRun.UsePackageRemover"/>). WHY from the app: the calls belong to the Windows SDK's
    /// projection, 25 MB that only the app has. Null (the command line): the package stays.
    /// </summary>
    internal static Action<string>? RemovePackage { get; set; }

    /// <exception cref="System.ComponentModel.Win32Exception">Windows Installer could not say.</exception>
    public static AmdAppState Read()
    {
        if (Msi.FindProducts(AmdDriverPackage.AppUpgradeCode).All(p => p.ForUser))
        {
            return AmdAppState.None;
        }

        using var setup = Registry.LocalMachine.OpenSubKey(SetupKey);
        return setup is null ? AmdAppState.Alone : AmdAppState.MakersSetup;
    }

    /// <summary>
    /// The install of the app from AMD's unpacked package (<see cref="GpuOptionCalls.InstallApp"/>). Unpacks and checks it now, so
    /// that the install itself does not wait for that. WHY no exception for an app that can't be used: the driver and the other
    /// options don't need it, so only its own install fails.
    /// </summary>
    /// <param name="folder">A new folder in an admin-only one; made here, and it stays until the install. Gone again when the app can't be used.</param>
    /// <param name="acceptRevocationOffline">The package came from a folder, and this PC may have no internet; see <see cref="SignatureVerifier.VerifyFile"/>.</param>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static Func<AmdAppResult> Installer(string packageDirectory, IReadOnlyList<string> files, string folder, string? internalBuild, IProgress<UpdateEvent>? progress, CancellationToken ct, bool acceptRevocationOffline = false)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var app = Unpack(packageDirectory, files, folder, internalBuild, acceptRevocationOffline, ct);
            return () => Install(app, folder, progress);
        }
        catch (Exception ex) when (GpuOptionRun.IsExpected(ex))
        {
            // WHY: half of it can be 200 MB, and the driver and its backup still need the disk.
            Quietly(() => Directory.Delete(folder, recursive: true));
            string why = ex.Message;
            return () => throw new IOException(why);
        }
    }

    /// <summary>Takes the app's MSI out of AMD's unpacked package and checks it.</summary>
    /// <param name="files">The package's files, relative to <paramref name="packageDirectory"/>.</param>
    /// <param name="folder">An admin-only folder; new ones are made in it.</param>
    /// <param name="internalBuild">The release of the package.</param>
    /// <exception cref="PackageVerificationException">It is not there, not signed by AMD, or not of this release.</exception>
    /// <exception cref="IOException">Unpacking failed for a local reason (e.g. the disk is full).</exception>
    private static AmdApp Unpack(string packageDirectory, IReadOnlyList<string> files, string folder, string? internalBuild, bool acceptRevocationOffline, CancellationToken ct)
    {
        string file = files.FirstOrDefault(f => AmdDriverPackage.IsAppInstaller(f.Replace('\\', '/')))
            ?? throw new PackageVerificationException("this release of AMD's package does not have AMD Software");
        string installer = Path.Combine(packageDirectory, file);
        using var pin = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        RequireAmd(installer, acceptRevocationOffline);
        string target = Directory.CreateDirectory(Path.Combine(folder, "app")).FullName;
        string? found = null, code = null, version = null, problem = null;
        foreach (string msi in NsisArchive.ExtractStartingWith(pin, _msiStart, target, ".msi", ct))
        {
            // WHY the signature first: what an MSI says about itself counts only then. WHY one with another signature is passed
            // over and not an error: recording and the VR add-on are in there too, and AMD signs some of them under another name.
            if (SignerProblem(msi, acceptRevocationOffline) is { } unsigned)
            {
                problem ??= unsigned;
                File.Delete(msi);
                continue;
            }

            var properties = Msi.ReadProperties(msi);
            if (AmdDriverPackage.AppMismatch(properties, internalBuild) is { } mismatch)
            {
                // The reason that counts is the one about the app itself.
                bool isApp = string.Equals(properties.GetValueOrDefault("UpgradeCode"), AmdDriverPackage.AppUpgradeCode, StringComparison.OrdinalIgnoreCase);
                problem = isApp ? mismatch : problem ?? mismatch;
                File.Delete(msi);
                continue;
            }

            (found, code, version) = found is null
                ? (msi, properties.GetValueOrDefault("ProductCode"), properties.GetValueOrDefault("ProductVersion"))
                : throw new PackageVerificationException("AMD's package has AMD Software twice");
        }

        return found is null ? throw new PackageVerificationException(problem ?? $"{AmdDriverPackage.AppInstallerName} has no AMD Software in it")
            : Guid.TryParseExact(code, "B", out _) ? new AmdApp(found, code!, ParseVersion(version), UnpackRuntime(pin, folder, acceptRevocationOffline, ct), acceptRevocationOffline)
            : throw new PackageVerificationException("AMD Software names no product code");
    }

    private static VisualCppPackage? UnpackRuntime(FileStream installer, string folder, bool acceptRevocationOffline, CancellationToken ct)
    {
        string target = Directory.CreateDirectory(Path.Combine(folder, "runtime")).FullName;
        var programs = NsisArchive.ExtractStartingWith(installer, _programStart, target, ".exe", ct);
        var runtime = VisualCppRuntime.Find(programs, acceptRevocationOffline);
        foreach (string other in programs.Where(p => p != runtime?.Path))
        {
            File.Delete(other);
        }

        return runtime;
    }

    private static Version? ParseVersion(string? text) => Version.TryParse(text, out var version) ? version : null;

    /// <summary>Installs the app; an older version is uninstalled first. Needs an elevated process.</summary>
    /// <param name="temp">An admin-only folder.</param>
    /// <exception cref="PackageVerificationException">The MSI changed since it was checked.</exception>
    /// <exception cref="IOException">It did not go in, or AMD's own setup installed it meanwhile.</exception>
    private static AmdAppResult Install(AmdApp app, string temp, IProgress<UpdateEvent>? progress)
    {
        if (Read() == AmdAppState.MakersSetup)
        {
            throw new IOException("AMD's own setup has installed AMD Software, so it stays as it is");
        }

        var installed = Installed(app.ProductCode);
        if (installed.Any(p => Same(p, app.ProductCode)))
        {
            return AmdAppResult.SameIsThere;
        }

        if (installed.Any(p => ParseVersion(p.Version) is { } there && there > app.Version))
        {
            return AmdAppResult.NewerIsThere;
        }

        using var pin = new FileStream(app.MsiPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        RequireAmd(app.MsiPath, app.AcceptRevocationOffline);

        // WHY before anything is uninstalled: without it the new version would not work, and the old one would be gone.
        bool restart = VisualCppRuntime.Ensure(app.Runtime, temp, app.AcceptRevocationOffline, progress);

        // WHY by hand: AMD's MSI refuses to go in over another version (seen in a VM), or does not look for one.
        foreach (var old in installed)
        {
            restart |= Uninstall(old.Code, app.ProductCode, temp);
        }

        // WHY asked again: the steps before took minutes, and a program without administrator rights could have used them.
        _ = Installed(app.ProductCode);
        restart |= Run(["/i", app.MsiPath], temp, installed.Count > 0 ? "AMD Software was not installed, and the older version is gone" : "AMD Software was not installed");
        if (!Installed(app.ProductCode).Any(p => Same(p, app.ProductCode)))
        {
            throw new IOException("AMD's installer reported success, but AMD Software is not installed");
        }

        // WHY: the MSI writes the autostart entry of noise suppression also on a PC where that part is disabled.
        PartAutostart.RemoveDead();
        return restart ? AmdAppResult.RestartNeeded : AmdAppResult.Installed;
    }

    private static bool Same(MsiProduct product, string code) => string.Equals(product.Code, code, StringComparison.OrdinalIgnoreCase);

    /// <summary>Uninstalls the app. Needs an elevated process.</summary>
    /// <returns>Whether Windows has to restart to finish it.</returns>
    /// <exception cref="IOException">It is still there, or AMD's own setup has installed it.</exception>
    public static bool Uninstall()
    {
        if (Read() == AmdAppState.MakersSetup)
        {
            throw new IOException("AMD's own setup has installed AMD Software; uninstall it in Windows Settings, Installed apps");
        }

        var temp = SecureDirectory.CreateUnique("work");
        bool stillRuns = false;
        try
        {
            bool restart = false;
            foreach (var product in Installed(null))
            {
                restart |= Uninstall(product.Code, replacedBy: null, temp.FullName);
            }

            RemoveLeftovers();
            return restart;
        }
        catch (InstallerStillRunsException)
        {
            stillRuns = true;
            throw;
        }
        finally
        {
            // WHY kept then: it still works with its files there. Else it may stay too: only administrators can open it, and it is all but empty.
            if (!stillRuns)
            {
                Quietly(() => temp.Delete(recursive: true));
            }
        }
    }

    /// <summary>The installed versions.</summary>
    /// <param name="next">The one that is to go in.</param>
    /// <exception cref="IOException">One of them is installed for a user alone; <see cref="MsiProduct"/> says why that is refused.</exception>
    private static IReadOnlyList<MsiProduct> Installed(string? next)
    {
        var products = Msi.FindProducts(AmdDriverPackage.AppUpgradeCode);
        return products.Any(p => p.ForUser) || (next is not null && Msi.IsForUser(next))
            ? throw new IOException("a copy of AMD Software is installed for one user alone; uninstall it in Windows Settings, Installed apps, first")
            : products;
    }

    /// <summary>
    /// What AMD's MSI leaves behind (seen in a VM with two releases): the logon task that starts a missing program, the entry in
    /// Explorer's context menu, and empty folders. Never throws: the app is gone, and what stays does no harm.
    /// </summary>
    private static void RemoveLeftovers()
    {
        // WHY asked: AMD's own setup may use another program there.
        if (File.Exists(Starter))
        {
            return;
        }

        Quietly(() =>
        {
            if (ScheduledTask.FindInRoot(TaskName) is { } task && StartsOnly(task.Xml, Starter))
            {
                ScheduledTask.DeleteFromRoot(TaskName);
            }
        });
        Quietly(() => RemovePackage?.Invoke(MenuPackage));
        Quietly(() =>
        {
            var folder = new DirectoryInfo(Folder);
            DeleteEmpty(folder);

            // WHY only when nothing at all is left in it: AMD's other programs have their folders there.
            if (folder.Parent is { Exists: true } amd && !amd.Attributes.HasFlag(FileAttributes.ReparsePoint) && !amd.EnumerateFileSystemInfos().Any())
            {
                amd.Delete(recursive: false);
            }
        });

    }

    private static void Quietly(Action action)
    {
        try
        {
            action();
        }
#pragma warning disable CA1031 // WHY every exception: cleaning up asks services with errors of their own, and none of them may turn what was done into a failure.
        catch (Exception)
#pragma warning restore CA1031
        {
            // It stays.
        }
    }

    /// <summary>Whether a task does nothing but start this program. WHY checked: another program may have a task of the same name.</summary>
    internal static bool StartsOnly(string taskXml, string program)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 };
        using var reader = XmlReader.Create(new StringReader(taskXml), settings);

        // WHY the double backslash: a release writes its folder with one at the end and then adds another (26.20.31.05).
        static string? Program(XElement exec) =>
            exec.Elements().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value.Trim().Trim('"').Replace(@"\\", @"\", StringComparison.Ordinal);

        var actions = XDocument.Load(reader).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Actions")?.Elements().ToList() ?? [];
        return actions is [{ Name.LocalName: "Exec" } only]
            && string.Equals(Program(only), program, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Deletes a folder that has only empty folders in it. WHY never with a file: whatever is left is not known to be the app's.</summary>
    internal static void DeleteEmpty(DirectoryInfo folder)
    {
        if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return;
        }

        foreach (var inner in folder.GetDirectories())
        {
            DeleteEmpty(inner);
        }

        if (!folder.EnumerateFileSystemInfos().Any())
        {
            folder.Delete(recursive: false);
        }
    }

    /// <param name="replacedBy">The product code of the version that goes in next. WHY told: AMD's MSI then keeps the user's settings.</param>
    private static bool Uninstall(string product, string? replacedBy, string temp)
    {
        // WHY asked again right before: Windows Installer picks a copy that a program of the user registered meanwhile.
        if (!Installed(replacedBy).Any(p => Same(p, product)))
        {
            return false;
        }

        string[] arguments = replacedBy is null ? ["/x", product] : ["/x", product, $"UPGRADINGPRODUCTCODE={replacedBy}"];
        bool restart = Run(arguments, temp, "AMD Software was not uninstalled");
        return Installed(null).Any(p => Same(p, product))
            ? throw new IOException("AMD's installer reported success, but AMD Software is still installed")
            : restart;
    }

    private static bool Run(IReadOnlyList<string> arguments, string temp, string failed)
    {
        string msiexec = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        var run = InstallerProcess.RunAsync(msiexec, [.. arguments, "/qn", "REBOOT=ReallySuppress"], temp, _timeout).GetAwaiter().GetResult();
        return run.ExitCode switch
        {
            Success => false,
            RestartNeeded or RestartStarted => true,
            AlreadyRunning => throw new IOException($"{failed}: another program is being installed, try again after it"),
            null => throw new InstallerStillRunsException($"{failed}: Windows Installer is still at it after {_timeout.TotalMinutes:0} minutes"),
            { } code => throw new IOException($"{failed}: Windows Installer ended with code {code}"),
        };
    }

    private static void RequireAmd(string path, bool acceptRevocationOffline)
    {
        if (SignerProblem(path, acceptRevocationOffline) is { } problem)
        {
            throw new PackageVerificationException(problem);
        }
    }

    /// <summary>Why the file does not count as AMD's, or null.</summary>
    private static string? SignerProblem(string path, bool acceptRevocationOffline)
    {
        var check = SignatureVerifier.VerifyFile(path, acceptRevocationOffline);
        string? problem = check.IsTrusted ? ExpectedSigner.Amd.Mismatch(check.Chain) : check.Describe();
        return problem is null ? null : $"{Path.GetFileName(path)} was refused: {problem}";
    }
}
