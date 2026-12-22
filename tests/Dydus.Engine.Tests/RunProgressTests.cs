using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Sources.Download;
using Dydus.Windows;

namespace Dydus.Engine.Tests;

/// <summary>The numbers a run shows are measured ones: bytes, drivers that are done, and the time each thing took.</summary>
public class RunProgressTests
{
    private const long Mb = 1024 * 1024;

    private sealed class Clock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Pass(double seconds) => _ticks += (long)(seconds * TimeSpan.TicksPerSecond);
    }

    private readonly Clock _clock = new();

    private static DeviceUpdateCheck Item(int n, long? megabytes, string? package = null)
    {
        var device = new Device { InstanceId = $"PCI\\{n}", FriendlyName = $"Device {n}" };
        var candidate = new DriverCandidate
        {
            Source = "Microsoft Update Catalog",
            Id = package ?? $"package {n}",
            Title = "Driver",
            Version = new DriverVersion(2, 0, 0, 0),
            Date = new DateOnly(2026, 1, 1),
            SizeBytes = megabytes * Mb,
        };
        return new DeviceUpdateCheck(device, UpdateStatus.UpdateAvailable, new DriverOffer(candidate, "PCI\\X", 0), ManualOnly: false, Rejected: []);
    }

    private static CardPlan Card(string id, long megabytes)
    {
        var offer = new GpuDriverOffer { Vendor = GpuVendor.Amd, Channel = GpuChannel.Whql, Title = "Adrenalin", Version = "26.12.1", Date = new DateOnly(2026, 12, 1), SizeBytes = megabytes * Mb };
        return new CardPlan(new GpuCheck(new GpuDevice(new Device { InstanceId = id }, new PciDeviceId(0x1002, 0x747E, null, null, null)), GpuChannel.Whql, offer, GpuUpdateState.UpdateAvailable, null, null, null), []);
    }

    private RunProgress Run(params DeviceUpdateCheck[] plan) => new(plan, [], time: _clock);

    private static DownloadStarted Started(int row) => new(row, 1, new Device { InstanceId = "X" });

    private static DownloadProgressed Bytes(int row, long megabytes, long? of) => new(row, new DownloadProgress(megabytes * Mb, of * Mb));

    private static DownloadFinished Finished(int row, long megabytes, bool shared = false) =>
        new(row, new PackageDownload(new Uri("https://catalog.s.download.windowsupdate.com/a.cab"), "a.cab", null, null), megabytes * Mb, shared);

    private static PackageVerified Verified(int row) => new(row, "a.inf", "Microsoft");

    private static InstallStarted Installing(int row) => new(row, 1, new Device { InstanceId = "X" }, new DriverVersion(2, 0, 0, 0));

    private static EntryRecorded Entry(int row, string? option = null) => new(row, new HistoryEntry(
        $"{row}", DateTimeOffset.UnixEpoch, "X", "Device", "X", new HistoryDriver(null, null, null, null), new HistoryDriver("2.0.0.0", null, null, null), null, "Test", InstallResult.Installed, null, null)
    {
        Option = option is null ? null : new HistoryOption(option, []),
    });

    private static TimeSpan Time(RunTimes times, RunActivity activity) => times.Parts.FirstOrDefault(p => p.Activity == activity).Time;

    [Fact]
    public void Download_CountsTheBytesOfAllFiles_AndHalfOfTheBar()
    {
        var run = Run(Item(0, 100), Item(1, 300));
        run.Add(Started(0));
        run.Add(Started(1));
        run.Add(Bytes(0, 100, 100));
        run.Add(Bytes(1, 100, 300));

        var now = run.Read();
        Assert.Equal(200 * Mb, now.Bytes);
        Assert.Equal(400 * Mb, now.TotalBytes);
        Assert.Equal(0.25, now.Share, 3);
        Assert.Equal((0, 2), (now.Done, now.Count));

        run.Add(Finished(0, 100));
        run.Add(Entry(0));
        Assert.Equal(0.5, run.Read().Share, 3);
        run.Add(Finished(1, 300));
        run.Add(Entry(1));
        Assert.Equal(1, run.Read().Share, 3);
    }

    [Fact]
    public void Total_IsNotNamedWhileASizeIsUnknown()
    {
        var run = Run(Item(0, 100), Item(1, null));
        run.Add(Started(0));
        run.Add(Started(1));
        run.Add(Bytes(0, 50, 100));
        Assert.Null(run.Read().TotalBytes);

        run.Add(Bytes(1, 1, 20));
        Assert.Equal(120 * Mb, run.Read().TotalBytes);
    }

    /// <summary>Windows Update names no sizes: a small file that is done must not look like half of the run.</summary>
    [Fact]
    public void Bar_GoesByFilesWhileASizeIsUnknown()
    {
        var run = Run(Item(0, null), Item(1, null), Item(2, null), Item(3, null));
        Assert.Equal(0, run.Read().Share, 3);
        run.Add(Started(0));
        run.Add(Finished(0, 2));
        Assert.Equal(0.125, run.Read().Share, 3);

        // The lookups are back, and with them the sizes: by bytes it would be less, and the bar stays where it is.
        for (int row = 1; row < 4; row++)
        {
            run.Add(new DownloadQueued(row, 100 * Mb));
        }

        var now = run.Read();
        Assert.Equal(302 * Mb, now.TotalBytes);
        Assert.Equal(0.125, now.Share, 3);
    }

    [Fact]
    public void Lookup_EndsWhenTheFileIsKnown_NotWhenItHasAFreePlace()
    {
        var run = Run(Item(0, null));
        run.Add(new LookupStarted(0));
        _clock.Pass(3);
        run.Add(new DownloadQueued(0, 5 * Mb));
        _clock.Pass(4);
        run.Add(Started(0));

        var times = run.Times();
        Assert.Equal(TimeSpan.FromSeconds(3), Time(times, RunActivity.Lookup));
        Assert.Equal(TimeSpan.FromSeconds(4), times.Idle);
    }

    [Fact]
    public void Question_CountsFromTheMomentItIsAsked()
    {
        var run = Run(Item(0, 1));
        run.Add(new RestorePointStarted());
        _clock.Pass(1);
        run.Add(new RestorePointOff(ByPolicy: false));
        run.Add(Started(0));
        _clock.Pass(10);
        run.Add(Finished(0, 1));
        run.Add(new VerifyStarted(0));
        run.Add(Verified(0));
        run.Add(new RestorePointAsked());
        Assert.Equal(RunPhase.RestorePoint, run.Read().Phase);
        _clock.Pass(7);
        run.Add(new RestorePointSkipped());

        var times = run.Times();
        Assert.Equal(TimeSpan.FromSeconds(7), Time(times, RunActivity.Question));
        Assert.Equal(TimeSpan.FromSeconds(1), Time(times, RunActivity.RestorePoint));
        Assert.Equal(TimeSpan.Zero, times.Idle);
    }

    [Fact]
    public void SamePackage_CountsOnce()
    {
        var run = Run(Item(0, 100, "same"), Item(1, 100, "same"));
        Assert.Equal(100 * Mb, run.Read().TotalBytes);

        run.Add(Started(1));
        run.Add(new DownloadJoined(0));
        run.Add(Bytes(1, 100, 100));
        run.Add(Finished(1, 100));
        run.Add(Finished(0, 100, shared: true));

        Assert.Equal(100 * Mb, run.Read().Bytes);
        Assert.Equal(100 * Mb, run.Read().TotalBytes);
    }

    [Fact]
    public void SameFileUnderAnotherPackage_LeavesTheTotalAsSoonAsItIsKnown()
    {
        var run = Run(Item(0, 100), Item(1, 100));
        run.Add(Started(0));
        Assert.Equal(200 * Mb, run.Read().TotalBytes);

        run.Add(new DownloadJoined(1));
        Assert.Equal(100 * Mb, run.Read().TotalBytes);

        // The one that downloaded it failed, so this one does it itself.
        run.Add(Bytes(0, 40, 100));
        run.Add(new NotGoingIn(0, "lost"));
        run.Add(Started(1));
        run.Add(Bytes(1, 10, 100));
        Assert.Equal(50 * Mb, run.Read().Bytes);
        Assert.Equal(140 * Mb, run.Read().TotalBytes);
    }

    [Fact]
    public void SamePackageWithoutAHash_IsDownloadedTwice_AndCountsTwice()
    {
        var run = Run(Item(0, 100, "same"), Item(1, 100, "same"));
        run.Add(Started(0));
        run.Add(Started(1));
        run.Add(Bytes(0, 60, 100));
        run.Add(Bytes(1, 30, 100));

        Assert.Equal(90 * Mb, run.Read().Bytes);
        Assert.Equal(200 * Mb, run.Read().TotalBytes);
    }

    [Fact]
    public void FailedDownload_ExpectsNothingMore_AndIsNotRunningAnyMore()
    {
        var run = Run(Item(0, 100), Item(1, 100));
        run.Add(Started(0));
        run.Add(Bytes(0, 30, 100));
        _clock.Pass(2);
        run.Add(new NotGoingIn(0, "lost"));
        _clock.Pass(60);

        Assert.Equal(130 * Mb, run.Read().TotalBytes);
        Assert.Equal(TimeSpan.FromSeconds(2), Time(run.Times(), RunActivity.Downloading));
    }

    [Fact]
    public void Bar_NeverGoesBack_WhenTheRunFindsMore()
    {
        var run = Run(Item(0, 10));
        run.Add(Started(0));
        run.Add(Finished(0, 10));
        run.Add(Entry(0));
        Assert.Equal(1, run.Read().Share, 3);

        run.Add(new LookingForMore());
        Assert.Equal(RunPhase.LookingForMore, run.Read().Phase);
        run.Add(new MoreFound(1, [Item(1, 90)]));

        var now = run.Read();
        Assert.Equal((1, 2), (now.Done, now.Count));
        Assert.Equal(1, now.Share, 3);
        Assert.Equal(100 * Mb, now.TotalBytes);
    }

    [Fact]
    public void WithoutDownloads_TheBarGoesByTheDrivers()
    {
        var run = new RunProgress([Item(0, 100), Item(1, 100)], [], downloads: false, _clock);
        run.Add(new CopyStarted(0, 2, new Device { InstanceId = "X" }));
        _clock.Pass(3);
        run.Add(new CopyFinished(0, 100 * Mb));
        run.Add(Entry(0));

        var now = run.Read();
        Assert.Equal(0.5, now.Share, 3);
        Assert.Null(now.TotalBytes);
        Assert.Equal(TimeSpan.FromSeconds(3), Time(run.Times(), RunActivity.Copying));
    }

    [Fact]
    public void Speed_IsThatOfTheLastSeconds()
    {
        var run = Run(Item(0, 1000));
        Assert.Null(run.Read().BytesPerSecond);
        run.Add(Started(0));
        run.Read();
        for (int second = 1; second <= 10; second++)
        {
            _clock.Pass(1);
            run.Add(Bytes(0, second * 2, 1000));
            Assert.Equal(2 * Mb, run.Read().BytesPerSecond);
        }

        // Ten seconds at 20 MB/s: the slow start is out of the picture.
        for (int second = 1; second <= 10; second++)
        {
            _clock.Pass(1);
            run.Add(Bytes(0, 20 + (second * 20), 1000));
            run.Read();
        }

        Assert.Equal(20 * Mb, run.Read().BytesPerSecond);
        run.Add(Finished(0, 1000));
        Assert.Null(run.Read().BytesPerSecond);
    }

    [Fact]
    public void Speed_IsNeverNegative_WhenTheServerStartsAgain()
    {
        var run = Run(Item(0, 100));
        run.Add(Started(0));
        run.Add(Bytes(0, 50, 100));
        run.Read();
        _clock.Pass(2);
        run.Add(Bytes(0, 0, 100));
        Assert.Null(run.Read().BytesPerSecond);
        _clock.Pass(2);
        run.Add(Bytes(0, 10, 100));
        Assert.Equal(5 * Mb, run.Read().BytesPerSecond);
    }

    [Fact]
    public void RestorePoint_IsNamedOnceAPackageWaitsForIt()
    {
        var run = Run(Item(0, 1), Item(1, 1));
        run.Add(new RestorePointStarted());
        run.Add(Started(0));
        Assert.Equal(RunPhase.Working, run.Read().Phase);

        run.Add(Finished(0, 1));
        run.Add(new VerifyStarted(0));
        run.Add(Verified(0));
        Assert.Equal(RunPhase.RestorePoint, run.Read().Phase);

        run.Add(new RestorePointReady(new RestorePointHandle(1, true)));
        Assert.Equal(RunPhase.Working, run.Read().Phase);
    }

    [Fact]
    public void Installing_NamesEveryRow_AndTheTimeSinceTheFirst()
    {
        var run = Run(Item(0, 1), Item(1, 1), Item(2, 1));
        run.Add(Installing(0));
        run.Add(Installing(1));
        _clock.Pass(56);

        var now = run.Read();
        Assert.Equal(RunPhase.Installing, now.Phase);
        Assert.Equal([0, 1], now.Installing);
        Assert.Equal(TimeSpan.FromSeconds(56), now.InstallTime);

        run.Add(Entry(0));
        run.Add(Entry(1));
        Assert.Equal(RunPhase.Working, run.Read().Phase);
        Assert.Equal(TimeSpan.FromSeconds(56), Time(run.Times(), RunActivity.Installing));
    }

    [Fact]
    public void Card_StandsForItsAudioDriverAndOptions()
    {
        var run = new RunProgress([Item(0, 1)], [Card("CARD", 900)], time: _clock);
        Assert.Equal(901 * Mb, run.Read().TotalBytes);

        run.Add(new GpuInstallStarted(new Device { InstanceId = "CARD" }, "26.12.1"));
        _clock.Pass(100);
        Assert.Equal([1], run.Read().Installing);
        run.Add(Entry(1));

        run.Add(new GpuInstallStarted(new Device { InstanceId = "AUDIO" }, "10.0"));
        _clock.Pass(10);
        Assert.Equal([1], run.Read().Installing);
        run.Add(Entry(2));

        run.Add(new GpuOptionsStarted());
        Assert.Equal(RunPhase.Options, run.Read().Phase);
        _clock.Pass(5);
        run.Add(Entry(3, option: "AnselOff"));
        run.Add(new GpuAppInstallStarted());
        Assert.Equal(RunPhase.App, run.Read().Phase);
        _clock.Pass(5);
        run.Add(new CardFinished(1));

        // The audio driver is one more driver of the run, an option is not.
        var now = run.Read();
        Assert.Equal((2, 3), (now.Done, now.Count));
        Assert.Equal(RunPhase.Working, now.Phase);
        Assert.Equal(TimeSpan.FromSeconds(120), Time(run.Times(), RunActivity.Installing));
    }

    [Fact]
    public void BusyCatalog_IsNamedOnlyWhenNothingElseGoesOn_AndEndsByItself()
    {
        var run = Run(Item(0, 1), Item(1, 1));
        run.Add(Started(0));
        run.Add(new CatalogBusyWait(1, TimeSpan.FromSeconds(30)));
        Assert.Equal(RunPhase.Working, run.Read().Phase);

        run.Add(Finished(0, 1));
        _clock.Pass(10);
        var now = run.Read();
        Assert.Equal(RunPhase.CatalogBusy, now.Phase);
        Assert.Equal(TimeSpan.FromSeconds(20), now.CatalogWait);

        _clock.Pass(25);
        Assert.Equal(RunPhase.Working, run.Read().Phase);
        var times = run.Times();
        Assert.Equal(TimeSpan.FromSeconds(30), Time(times, RunActivity.Catalog));
        Assert.Equal(TimeSpan.FromSeconds(5), times.Idle);
    }

    [Fact]
    public void MissingDevices_AreWaitedForUntilTheRunGoesOn()
    {
        var run = Run(Item(0, 1));
        run.Add(new WaitingForDevices([0]));
        _clock.Pass(4);
        Assert.Equal(RunPhase.WaitingForDevices, run.Read().Phase);
        run.Add(new VerifyStarted(0));
        Assert.Equal(RunPhase.Working, run.Read().Phase);
        Assert.Equal(TimeSpan.FromSeconds(4), Time(run.Times(), RunActivity.Devices));
    }

    [Fact]
    public void Times_SideBySide_AndTheRest()
    {
        var run = Run(Item(0, 10), Item(1, 50));
        run.Add(new RestorePointStarted());
        run.Add(Started(0));
        run.Add(Started(1));
        _clock.Pass(5);
        run.Add(Finished(0, 10));
        run.Add(new VerifyStarted(0));
        _clock.Pass(1);
        run.Add(Verified(0));
        _clock.Pass(4);
        run.Add(new RestorePointReady(new RestorePointHandle(1, true)));
        run.Add(Installing(0));
        _clock.Pass(10);
        run.Add(Finished(1, 50));
        run.Add(Entry(0));
        _clock.Pass(3);
        run.Add(new RunEnding());
        _clock.Pass(2);

        Assert.Equal(RunPhase.Ending, run.Read().Phase);
        Assert.Equal(
            "Partly at the same time: downloading 20.0 s (60.0 MB, 3.0 MB/s), unpacking and checking 1.0 s, installing 10.0 s, making the restore point 10.0 s, cleaning up 2.0 s. Nothing going on: 3.0 s",
            LogLines.Times(run.Times()));
    }

    [Fact]
    public void Times_ARunThatDidNothing()
    {
        _clock.Pass(1);
        Assert.Equal("Nothing going on: 0.0 s", LogLines.Times(Run().Times()));
    }
}
