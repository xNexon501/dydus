using Dydus.Core.DriverPackages;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Windows;

namespace Dydus.Engine.Tests;

/// <summary>
/// Removing one package. Uninstalling a device that is not connected can't be undone, so pinned here: a package a
/// device uses is never removed, no device is uninstalled for a package that is kept, and a failure names the
/// devices already uninstalled.
/// </summary>
public class StoreCleanerTests
{
    private static readonly StorePackage _package = new()
    {
        PublishedName = "oem8.inf",
        OriginalName = "mouse.inf",
        Inf = DriverInf.FromFile(InfFile.Parse("""
            [Version]
            Signature = "$WINDOWS NT$"
            Class     = Mouse
            Provider  = Contoso
            DriverVer = 01/15/2025,1.0.0.0
            """)),
        Size = 1000,
    };

    private static Device Using(string id, string inf = "oem8.inf") => new()
    {
        InstanceId = id,
        FriendlyName = id,
        Driver = new InstalledDriver { Version = "1.0.0.0", InfPath = inf },
    };

    private static CleanupCandidate NotConnectedOnly(params Device[] devices) => new(_package, CleanupReason.NotConnectedOnly, null, devices);

    /// <summary>Fake Windows: what each scan returns, uninstall and store answers, and every call in order.</summary>
    private sealed class FakeWindows
    {
        public List<Device> Present { get; init; } = [];

        public List<Device> NotPresent { get; init; } = [];

        public List<string> Log { get; } = [];

        public HashSet<string> UninstallFails { get; init; } = [];

        public bool RemoveSucceeds { get; init; } = true;

        /// <summary>Runs after each uninstall (e.g. a device plugged in meanwhile).</summary>
        public Action<string>? AfterUninstall { get; init; }

        public CleanupCalls Calls => new(
            () =>
            {
                Log.Add("scan");
                return ([.. Present], [.. NotPresent]);
            },
            id =>
            {
                Log.Add($"uninstall {id}");
                if (UninstallFails.Contains(id))
                {
                    return new DeviceActionResult(false, false, "Access is denied.");
                }

                NotPresent.RemoveAll(d => d.InstanceId == id);
                AfterUninstall?.Invoke(id);
                return new DeviceActionResult(true, id.EndsWith("reboot", StringComparison.Ordinal), null);
            },
            name =>
            {
                Log.Add($"remove {name}");
                return RemoveSucceeds ? (true, null) : (false, "The INF is in use.");
            });
    }

    [Fact]
    public void OlderVersion_NoDeviceUsesIt_Removed()
    {
        var windows = new FakeWindows { Present = [Using("USB\\1", inf: "oem9.inf")] };

        var (removal, restart) = StoreCleaner.RemoveOne(new CleanupCandidate(_package, CleanupReason.OlderVersion, null, []), windows.Calls);

        Assert.Equal(PackageRemovalResult.Removed, removal.Result);
        Assert.False(restart);
        Assert.Equal(["scan", "scan", "remove oem8.inf"], windows.Log);
    }

    [Fact]
    public void ConnectedDeviceUsesIt_Kept_NothingUninstalled()
    {
        var windows = new FakeWindows { Present = [Using("USB\\plugged")], NotPresent = [Using("USB\\gone")] };

        var (removal, _) = StoreCleaner.RemoveOne(NotConnectedOnly(Using("USB\\gone")), windows.Calls);

        Assert.Equal(PackageRemovalResult.InUse, removal.Result);
        Assert.Equal("USB\\plugged", removal.Message);
        Assert.Equal(["scan"], windows.Log);
    }

    [Fact]
    public void ADeviceWhoseDriverWindowsDoesNotTell_KeepsThePackage()
    {
        var windows = new FakeWindows { Present = [new Device { InstanceId = "USB\\silent", FriendlyName = "USB\\silent", DriverUnread = true }] };

        var (removal, _) = StoreCleaner.RemoveOne(new CleanupCandidate(_package, CleanupReason.OlderVersion, null, []), windows.Calls);

        Assert.Equal(PackageRemovalResult.InUse, removal.Result);
        Assert.Equal(["scan"], windows.Log);
    }

    [Fact]
    public void ExtensionInfAppliedToAConnectedDevice_Kept()
    {
        var extended = Using("USB\\ext", inf: "oem1.inf") with { ExtensionConfigurations = ["oem8.inf:USB\\VID_1038&PID_1722,DeviceExtension_Install,11/18/2025,1.0.17.0"] };
        var windows = new FakeWindows { Present = [extended] };

        var (removal, _) = StoreCleaner.RemoveOne(new CleanupCandidate(_package, CleanupReason.OlderVersion, null, []), windows.Calls);

        Assert.Equal(PackageRemovalResult.InUse, removal.Result);
        Assert.DoesNotContain("remove oem8.inf", windows.Log);
    }

    [Fact]
    public void UnlistedNotConnectedDeviceUsesIt_Kept_NothingUninstalled()
    {
        var windows = new FakeWindows { NotPresent = [Using("USB\\listed"), Using("USB\\unlisted")] };

        var (removal, _) = StoreCleaner.RemoveOne(NotConnectedOnly(Using("USB\\listed")), windows.Calls);

        Assert.Equal(PackageRemovalResult.InUse, removal.Result);
        Assert.Equal("USB\\unlisted", removal.Message);
        Assert.DoesNotContain(windows.Log, c => c.StartsWith("uninstall", StringComparison.Ordinal));
    }

    [Fact]
    public void NotConnectedOnly_DevicesUninstalledFirst_ThenRemoved_RestartPassedOn()
    {
        var windows = new FakeWindows { NotPresent = [Using("USB\\a"), Using("USB\\b-reboot")] };

        var (removal, restart) = StoreCleaner.RemoveOne(NotConnectedOnly(Using("USB\\a"), Using("USB\\b-reboot")), windows.Calls);

        Assert.Equal(PackageRemovalResult.Removed, removal.Result);
        Assert.True(restart);
        Assert.Equal(["scan", "uninstall USB\\a", "uninstall USB\\b-reboot", "scan", "remove oem8.inf"], windows.Log);
    }

    [Fact]
    public void UninstallFails_PackageKept_MessageNamesTheDevicesAlreadyUninstalled()
    {
        var windows = new FakeWindows { NotPresent = [Using("USB\\a"), Using("USB\\b")], UninstallFails = ["USB\\b"] };

        var (removal, _) = StoreCleaner.RemoveOne(NotConnectedOnly(Using("USB\\a"), Using("USB\\b")), windows.Calls);

        Assert.Equal(PackageRemovalResult.Failed, removal.Result);
        Assert.Equal("the device that is not connected (USB\\b) could not be uninstalled: Access is denied. Already uninstalled: USB\\a.", removal.Message);
        Assert.DoesNotContain("remove oem8.inf", windows.Log);
    }

    [Fact]
    public void DevicePluggedInWhileUninstalling_PackageKept()
    {
        var present = new List<Device>();
        var windows = new FakeWindows
        {
            Present = present,
            NotPresent = [Using("USB\\a")],
            AfterUninstall = _ => present.Add(Using("USB\\new")),
        };

        var (removal, _) = StoreCleaner.RemoveOne(NotConnectedOnly(Using("USB\\a")), windows.Calls);

        Assert.Equal(PackageRemovalResult.InUse, removal.Result);
        Assert.Equal("USB\\new", removal.Message);
        Assert.DoesNotContain("remove oem8.inf", windows.Log);
    }

    [Fact]
    public void UninstalledDeviceStillListedUntilRestart_DoesNotCountAsAUser()
    {
        // WHY: when Windows needs a restart to finish an uninstall, the device can still be listed until then.
        var still = Using("USB\\a-reboot");
        var calls = new FakeWindows { NotPresent = [still] }.Calls with { UninstallNotPresent = _ => new DeviceActionResult(true, true, null) };

        var (removal, restart) = StoreCleaner.RemoveOne(NotConnectedOnly(still), calls);

        Assert.Equal(PackageRemovalResult.Removed, removal.Result);
        Assert.True(restart);
    }

    [Fact]
    public void WindowsKeptThePackage_NoUser_Failed_WithWindowsError()
    {
        var windows = new FakeWindows { RemoveSucceeds = false };

        var (removal, _) = StoreCleaner.RemoveOne(new CleanupCandidate(_package, CleanupReason.OlderVersion, null, []), windows.Calls);

        Assert.Equal(PackageRemovalResult.Failed, removal.Result);
        Assert.Equal("The INF is in use.", removal.Message);
    }

    [Fact]
    public void ScanFails_Failed_NoException()
    {
        var calls = new FakeWindows().Calls with { ScanWithNotPresent = () => throw new System.ComponentModel.Win32Exception(5, "Access is denied.") };

        var (removal, _) = StoreCleaner.RemoveOne(new CleanupCandidate(_package, CleanupReason.OlderVersion, null, []), calls);

        Assert.Equal(PackageRemovalResult.Failed, removal.Result);
        Assert.Equal("Access is denied.", removal.Message);
    }
}
