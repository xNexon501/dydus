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

/// <summary>AMD Software from a package, checked and ready to go in.</summary>
/// <param name="MsiPath">In an admin-only folder.</param>
/// <param name="ProductCode">Belongs to this very version.</param>
/// <param name="Runtime">What the app needs from Microsoft; null when AMD's installer does not have it.</param>
internal sealed record AmdApp(string MsiPath, string ProductCode, VisualCppPackage? Runtime);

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
    /// <param name="folder">An admin-only folder that stays until the install.</param>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static Func<bool?> Installer(string packageDirectory, IReadOnlyList<string> files, string folder, string? internalBuild, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        try
        {
            var app = Unpack(packageDirectory, files, folder, internalBuild, ct);
            return () => Install(app, folder, progress);
        }
        catch (Exception ex) when (GpuOptionRun.IsExpected(ex))
        {
            string why = ex.Message;
            return () => throw new IOException(why);
        }
    }

    /// <summary>Takes the app's MSI out of AMD's unpacked package and checks it.</summary>
    /// <param name="files">The package's files, relative to <paramref name="packageDirectory"/>.</param>
    /// <param name="folder">An admin-only folder; a new one is made in it.</param>
    /// <param name="internalBuild">The release of the package.</param>
    /// <exception cref="PackageVerificationException">It is not there, not signed by AMD, or not of this release.</exception>
    /// <exception cref="IOException">Unpacking failed for a local reason (e.g. the disk is full).</exception>
    internal static AmdApp Unpack(string packageDirectory, IReadOnlyList<string> files, string folder, string? internalBuild, CancellationToken ct)
    {
        string file = files.FirstOrDefault(f => AmdDriverPackage.IsAppInstaller(f.Replace('\\', '/')))
            ?? throw new PackageVerificationException("this release of AMD's package does not have AMD Software");
        string installer = Path.Combine(packageDirectory, file);
        using var pin = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        RequireAmd(installer);
        string target = Directory.CreateDirectory(Path.Combine(folder, "app")).FullName;
        string? found = null, code = null, problem = null;
        foreach (string msi in NsisArchive.ExtractStartingWith(pin, _msiStart, target, ".msi", ct))
        {
            // WHY the signature first: what an MSI says about itself counts only then. WHY one with another signature is passed
            // over and not an error: recording and the VR add-on are in there too, and AMD signs some of them under another name.
            if (SignerProblem(msi) is { } unsigned)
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

            (found, code) = found is null
                ? (msi, properties.GetValueOrDefault("ProductCode"))
                : throw new PackageVerificationException("AMD's package has AMD Software twice");
        }

        return found is null ? throw new PackageVerificationException(problem ?? $"{AmdDriverPackage.AppInstallerName} has no AMD Software in it")
            : Guid.TryParseExact(code, "B", out _) ? new AmdApp(found, code!, UnpackRuntime(pin, folder, ct))
            : throw new PackageVerificationException("AMD Software names no product code");
    }

    private static VisualCppPackage? UnpackRuntime(FileStream installer, string folder, CancellationToken ct)
    {
        string target = Directory.CreateDirectory(Path.Combine(folder, "runtime")).FullName;
        var programs = NsisArchive.ExtractStartingWith(installer, _programStart, target, ".exe", ct);
        var runtime = VisualCppRuntime.Find(programs);
        foreach (string other in programs.Where(p => p != runtime?.Path))
        {
            File.Delete(other);
        }

        return runtime;
    }

    /// <summary>Installs the app; an older version is uninstalled first. Needs an elevated process.</summary>
    /// <param name="temp">An admin-only folder.</param>
    /// <returns>Whether Windows has to restart to finish it; null when this very version is there already.</returns>
    /// <exception cref="PackageVerificationException">The MSI changed since it was checked.</exception>
    /// <exception cref="IOException">It did not go in, or AMD's own setup installed it meanwhile.</exception>
    private static bool? Install(AmdApp app, string temp, IProgress<UpdateEvent>? progress)
    {
        if (Read() == AmdAppState.MakersSetup)
        {
            throw new IOException("AMD's own setup has installed AMD Software, so it stays as it is");
        }

        var installed = Installed(app.ProductCode);
        if (installed.Contains(app.ProductCode, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        using var pin = new FileStream(app.MsiPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        RequireAmd(app.MsiPath);

        // WHY before anything is uninstalled: without it the new version would not work, and the old one would be gone.
        bool restart = VisualCppRuntime.Ensure(app.Runtime, temp, progress);

        // WHY by hand: AMD's MSI refuses to go in over another version (seen in a VM), or does not look for one.
        foreach (string old in installed)
        {
            restart |= Uninstall(old, app.ProductCode, temp);
        }

        restart |= Run(["/i", app.MsiPath], temp, installed.Count > 0 ? "AMD Software was not installed, and the older version is gone" : "AMD Software was not installed");
        if (!Installed(app.ProductCode).Contains(app.ProductCode, StringComparer.OrdinalIgnoreCase))
        {
            throw new IOException("AMD's installer reported success, but AMD Software is not installed");
        }

        // WHY: the MSI writes the autostart entry of noise suppression also on a PC where that part is disabled.
        PartAutostart.RemoveDead();
        return restart;
    }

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
        try
        {
            bool restart = false;
            foreach (string product in Installed(null))
            {
                restart |= Uninstall(product, replacedBy: null, temp.FullName);
            }

            RemoveLeftovers();
            return restart;
        }
        finally
        {
            try
            {
                temp.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It stays: only administrators can open it, and it is all but empty.
            }
        }
    }

    /// <summary>The product codes of the installed versions.</summary>
    /// <param name="next">The one that is to go in.</param>
    /// <exception cref="IOException">One of them is installed for a user alone; <see cref="MsiProduct"/> says why that is refused.</exception>
    private static List<string> Installed(string? next)
    {
        var products = Msi.FindProducts(AmdDriverPackage.AppUpgradeCode);
        return products.Any(p => p.ForUser) || (next is not null && Msi.IsForUser(next))
            ? throw new IOException("a copy of AMD Software is installed for one user alone; uninstall it in Windows Settings, Installed apps, first")
            : [.. products.Select(p => p.Code)];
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

        static void Quietly(Action action)
        {
            try
            {
                action();
            }
#pragma warning disable CA1031 // WHY every exception: three services with errors of their own, and none of them may turn the uninstall into a failure.
            catch (Exception)
#pragma warning restore CA1031
            {
                // It stays.
            }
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
        string[] arguments = replacedBy is null ? ["/x", product] : ["/x", product, $"UPGRADINGPRODUCTCODE={replacedBy}"];
        bool restart = Run(arguments, temp, "AMD Software was not uninstalled");
        return Installed(null).Contains(product, StringComparer.OrdinalIgnoreCase)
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
            null => throw new IOException($"{failed}: Windows Installer is still at it after {_timeout.TotalMinutes:0} minutes"),
            { } code => throw new IOException($"{failed}: Windows Installer ended with code {code}"),
        };
    }

    private static void RequireAmd(string path)
    {
        if (SignerProblem(path) is { } problem)
        {
            throw new PackageVerificationException(problem);
        }
    }

    /// <summary>Why the file does not count as AMD's, or null.</summary>
    private static string? SignerProblem(string path)
    {
        var check = SignatureVerifier.VerifyFile(path);
        string? problem = check.IsTrusted ? ExpectedSigner.Amd.Mismatch(check.Chain) : check.Describe();
        return problem is null ? null : $"{Path.GetFileName(path)} was refused: {problem}";
    }
}
