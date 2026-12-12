using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Engine.Tests;

public class ResultSectionsTests
{
    private static DeviceResult Result(UpdateStatus status, uint? problem = null, bool manualOnly = false, string? error = null, bool notChecked = false)
    {
        var device = new Device { InstanceId = "PCI\\X\\1", FriendlyName = "X", HardwareIds = ["PCI\\X"], ProblemCode = problem };
        if (error is not null)
        {
            return new DeviceResult(device, null, error, notChecked);
        }

        var candidate = new DriverCandidate { Source = "Test", Id = "1", Title = "X", Version = new DriverVersion(2, 0, 0, 0), Date = new DateOnly(2026, 1, 1) };
        var offer = status == UpdateStatus.UpdateAvailable ? new DriverOffer(candidate, "PCI\\X", 0) : null;
        return new DeviceResult(device, new DeviceUpdateCheck(device, status, offer, manualOnly, []), null, notChecked);
    }

    [Fact]
    public void Classify_Updates()
    {
        Assert.Equal(ResultSection.Recommended, ResultSections.Classify(Result(UpdateStatus.UpdateAvailable)));
        Assert.Equal(ResultSection.MissingDriver, ResultSections.Classify(Result(UpdateStatus.UpdateAvailable, problem: 28)));
        Assert.Equal(ResultSection.Optional, ResultSections.Classify(Result(UpdateStatus.UpdateAvailable, manualOnly: true)));

        // Manual-only wins over a driver problem: a storage controller is never selected by default.
        Assert.Equal(ResultSection.Optional, ResultSections.Classify(Result(UpdateStatus.UpdateAvailable, problem: 28, manualOnly: true)));

        // A disabled device with an update is a regular update, not a missing driver.
        Assert.Equal(ResultSection.Recommended, ResultSections.Classify(Result(UpdateStatus.UpdateAvailable, problem: 22)));
    }

    [Fact]
    public void Classify_MissingAddon_HasItsOwnSection_ExceptForStorage()
    {
        static DeviceResult Addon(DeviceResult r) => r with { Check = r.Check! with { MissingAddons = [r.Check!.Best!] } };

        Assert.Equal(ResultSection.MissingAddon, ResultSections.Classify(Addon(Result(UpdateStatus.UpdateAvailable))));
        Assert.Equal(ResultSection.Optional, ResultSections.Classify(Addon(Result(UpdateStatus.UpdateAvailable, manualOnly: true))));
        Assert.True(ResultSections.SelectedByDefault(ResultSection.MissingAddon));
    }

    [Fact]
    public void Classify_NoUpdate()
    {
        Assert.Equal(ResultSection.UpToDate, ResultSections.Classify(Result(UpdateStatus.UpToDate)));
        Assert.Equal(ResultSection.NoDriverFound, ResultSections.Classify(Result(UpdateStatus.NotFound, problem: 28)));
        Assert.Equal(ResultSection.NoDriverFound, ResultSections.Classify(Result(UpdateStatus.NotFound, problem: 28, error: "boom")));
        Assert.Equal(ResultSection.NoDriverFound, ResultSections.Classify(Result(UpdateStatus.NotFound, problem: 10, notChecked: true)));
        Assert.Null(ResultSections.Classify(Result(UpdateStatus.NotFound)));
        Assert.Null(ResultSections.Classify(Result(UpdateStatus.NotFound, problem: 22)));
        Assert.Null(ResultSections.Classify(Result(UpdateStatus.NotFound, error: "boom")));
    }

    [Fact]
    public void SelectedByDefault_OnlyMissingAndRecommended()
    {
        Assert.True(ResultSections.SelectedByDefault(ResultSection.MissingDriver));
        Assert.True(ResultSections.SelectedByDefault(ResultSection.Recommended));
        Assert.False(ResultSections.SelectedByDefault(ResultSection.Optional));
        Assert.False(ResultSections.SelectedByDefault(ResultSection.UpToDate));
        Assert.False(ResultSections.SelectedByDefault(ResultSection.NoDriverFound));
        Assert.False(ResultSections.SelectedByDefault(ResultSection.Ignored));
    }

    [Fact]
    public void SelectedByDefault_StorageSetting_AddsOptional()
    {
        var settings = AppSettings.Default with { SelectStorageDrivers = true };
        Assert.True(ResultSections.SelectedByDefault(ResultSection.Optional, settings));
        Assert.False(ResultSections.SelectedByDefault(ResultSection.Ignored, settings));
    }

    [Fact]
    public void Classify_IgnoredUpdate_GoesToIgnored()
    {
        var device = AppSettings.Default.Ignore(new IgnoredUpdate("PCI\\X\\1", "X", null));
        var version = AppSettings.Default.Ignore(new IgnoredUpdate("PCI\\X\\1", "X", "2.0.0.0"));
        var otherVersion = AppSettings.Default.Ignore(new IgnoredUpdate("PCI\\X\\1", "X", "1.0.0.0"));

        Assert.Equal(ResultSection.Ignored, ResultSections.Classify(Result(UpdateStatus.UpdateAvailable, problem: 28), device));
        Assert.Equal(ResultSection.Ignored, ResultSections.Classify(Result(UpdateStatus.UpdateAvailable, manualOnly: true), version));
        Assert.Equal(ResultSection.Recommended, ResultSections.Classify(Result(UpdateStatus.UpdateAvailable), otherVersion));

        // Only updates are ignored: an ignored device that is up to date or has no driver keeps its section.
        Assert.Equal(ResultSection.UpToDate, ResultSections.Classify(Result(UpdateStatus.UpToDate), device));
        Assert.Equal(ResultSection.NoDriverFound, ResultSections.Classify(Result(UpdateStatus.NotFound, problem: 28), device));
    }
}
