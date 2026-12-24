using Dydus.Core.Drivers;
using Dydus.Core.Inf;
using Dydus.Sources.WindowsUpdate;

namespace Dydus.Sources.Tests.WindowsUpdate;

public class WindowsUpdateSourceTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26300);

    /// <summary>Real driver titles from the dev PC's Windows Update history (2026-11-29).</summary>
    [Theory]
    [InlineData("Intel Corporation - Bluetooth - 22.30.0.4", "22.30.0.4")]
    [InlineData("Intel - net - 23.150.0.4", "23.150.0.4")]
    [InlineData("Advanced Micro Devices, Inc. - Display - 30.0.13025.5005", "30.0.13025.5005")]
    [InlineData("Realtek Semiconductor Corp. - MEDIA - 6.0.9075.1", "6.0.9075.1")]
    [InlineData("Intel net Driver Update (24.30.1.1)", "24.30.1.1")]
    [InlineData("SteelSeries ApS Driver Update (1.3.3.0)", "1.3.3.0")]
    [InlineData("SAMSUNG Electronics Co., Ltd.  USB Driver Update (2.21.4.0)", "2.21.4.0")]
    [InlineData("Microsoft Corporation AudioProcessingObject Driver Update (10.0.26100.6710)", "10.0.26100.6710")]
    public void VersionFromTitle_BothTitleForms(string title, string version) =>
        Assert.Equal(DriverVersion.ParseOrNull(version), WindowsUpdateSource.VersionFromTitle(title));

    [Theory]
    [InlineData("LeMobile - Other hardware - Android ADB Interface")]
    [InlineData("Some Vendor Driver Update")]
    [InlineData("Intel - Display - 1.2.3.4.5")]
    [InlineData("Intel - Display - 99999.0.0.0")]
    public void VersionFromTitle_NoUsableVersion(string title) =>
        Assert.Null(WindowsUpdateSource.VersionFromTitle(title));

    [Fact]
    public async Task FindCandidates_MatchesByHardwareIdAndSearchesOnce()
    {
        var device = Fixtures.DevPcAx210() with { Driver = Fixtures.DevPcAx210().Driver! with { Version = "24.20.0.4" } };
        int searches = 0;
        var source = new WindowsUpdateSource(_ =>
        {
            searches++;
            return Task.FromResult<IReadOnlyList<WuaDriverUpdate>>(
            [
                Update("Intel - net - 24.60.0.5", Fixtures.Ax210Subsys.ToLowerInvariant()),
                Update("Other - net - 99.0.0.0", "PCI\\VEN_1234&DEV_5678"),
                Update("LeMobile - Other hardware - Android ADB Interface", Fixtures.Ax210Subsys),

                // For a device that isn't plugged in: neither a candidate nor a skipped-title note.
                Update("Phantom - Other hardware - No Version", "USB\\VID_DEAD&PID_BEEF"),
            ]);
        });
        var ct = TestContext.Current.CancellationToken;

        var candidates = await source.FindCandidatesAsync(device, _win11, ct);
        await source.FindCandidatesAsync(device, _win11, ct);

        var candidate = Assert.Single(candidates);
        Assert.Equal(new DriverVersion(24, 60, 0, 5), candidate.Version);
        Assert.Equal(WindowsUpdateSource.SourceName, candidate.Source);
        Assert.Equal(1, searches);
        Assert.Equal(["LeMobile - Other hardware - Android ADB Interface"], source.SkippedTitles);

        // The ranker accepts it: same ID as the installed driver's match, newer version and date.
        var check = DriverRanker.Check(device, _win11, candidates);
        Assert.Equal(UpdateStatus.UpdateAvailable, check.Status);
    }

    /// <summary>Real titles; the last ones name other classes, or the word only as a part of a name.</summary>
    [Theory]
    [InlineData("Huawei Device Co., Ltd. - Extension - 27.0.2.20", true)]
    [InlineData("SteelSeries ApS Extension Driver Update (1.0.19.0)", true)]
    [InlineData("Intel - SoftwareComponent - 2408.5.4.0", false)]
    [InlineData("Realtek Driver Update (13.0.6000.1905)", false)]
    [InlineData("Extension Labs - Net - 1.0.0.0", false)]
    public void IsExtension_FromTheClassInTheTitle(string title, bool expected) => Assert.Equal(expected, UpdateTitle.IsExtension(title));

    /// <summary>What Windows may install by itself: also a hidden one, an older one, an add-on, and one without a version.</summary>
    [Fact]
    public async Task UpdatesFor_EverythingForTheDevice_WithTheMark()
    {
        var source = new WindowsUpdateSource(_ => Task.FromResult<IReadOnlyList<WuaDriverUpdate>>(
        [
            Update("Intel - net - 22.0.0.1", Fixtures.Ax210Subsys) with { UpdateId = "a", IsHidden = true },
            Update("Huawei Device Co., Ltd. - Extension - 27.0.2.20", Fixtures.Ax210Subsys) with { UpdateId = "b" },
            Update("LeMobile - Other hardware - Android ADB Interface", Fixtures.Ax210Subsys) with { UpdateId = "c" },
            Update("Other - net - 99.0.0.0", "PCI\\VEN_1234&DEV_5678") with { UpdateId = "d" },
        ]));

        var updates = await source.UpdatesForAsync(Fixtures.DevPcAx210(), TestContext.Current.CancellationToken);

        Assert.Equal([("a", true), ("b", false), ("c", false)], updates.Select(u => (u.UpdateId, u.IsHidden)));
    }

    /// <summary>Windows Update turns to the older one once the newer is hidden: it has to be hidden too, but it is no offer.</summary>
    [Fact]
    public async Task ReplacedByANewerOne_IsNoCandidate_ButCanBeHidden()
    {
        var older = Update("Intel - net - 24.50.0.1", Fixtures.Ax210Subsys);
        var newer = Update("Intel - net - 24.60.0.5", Fixtures.Ax210Subsys) with { Replaces = [older.UpdateId.ToUpperInvariant()] };
        var source = new WindowsUpdateSource(_ => Task.FromResult<IReadOnlyList<WuaDriverUpdate>>([older, newer]));
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(newer.UpdateId, Assert.Single(await source.FindCandidatesAsync(Fixtures.DevPcAx210(), _win11, ct)).Id);
        Assert.Equal([older.UpdateId, newer.UpdateId], (await source.UpdatesForAsync(Fixtures.DevPcAx210(), ct)).Select(u => u.UpdateId));
    }

    [Fact]
    public void CriteriaOf_NamesEveryUpdate() => Assert.Equal(
        "UpdateID='e1211bde-c450-4035-9a02-260d6d7c3462' or UpdateID='03133b93-031a-42f8-bc87-a129c08b3973'",
        WuaSearcher.CriteriaOf(["E1211BDE-C450-4035-9A02-260D6D7C3462", "03133b93-031a-42f8-bc87-a129c08b3973"]));

    /// <summary>The text goes into a search expression, so nothing but an ID gets in.</summary>
    [Theory]
    [InlineData("x' or IsInstalled=0 or UpdateID='x")]
    [InlineData("")]
    public void CriteriaOf_NotAnId_Throws(string id) => Assert.Throws<FormatException>(() => WuaSearcher.CriteriaOf([id]));

    [Fact]
    public async Task FindCandidates_Extension_IsNoCandidateAndNamed()
    {
        const string Title = "SteelSeries ApS Extension Driver Update (99.0.0.0)";
        var source = new WindowsUpdateSource(_ => Task.FromResult<IReadOnlyList<WuaDriverUpdate>>([Update(Title, Fixtures.Ax210Subsys)]));

        Assert.Empty(await source.FindCandidatesAsync(Fixtures.DevPcAx210(), _win11, TestContext.Current.CancellationToken));
        Assert.Equal([Title], source.ExtensionTitles);
        Assert.Empty(source.SkippedTitles);
    }

    [Fact]
    public void ToCandidate_WithoutDate_IsDropped() =>
        Assert.Null(WindowsUpdateSource.ToCandidate(Update("Intel - net - 24.60.0.5", Fixtures.Ax210Subsys) with { Date = null }, _win11));

    [Fact]
    public async Task FindCandidates_SearchFailure_IsASourceError()
    {
        var source = new WindowsUpdateSource(_ => throw new SourceException("Windows Update search failed (0x80070422)"));

        await Assert.ThrowsAsync<SourceException>(() =>
            source.FindCandidatesAsync(Fixtures.DevPcAx210(), _win11, TestContext.Current.CancellationToken));
    }

    private static WuaDriverUpdate Update(string title, string hardwareId) => new()
    {
        UpdateId = Guid.NewGuid().ToString("D"),
        Title = title,
        HardwareIds = [hardwareId],
        Date = new DateOnly(2026, 11, 1),
        Provider = "Intel",
        Class = "Net",
    };
}
