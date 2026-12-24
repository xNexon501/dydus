using Dydus.Core.History;

namespace Dydus.Core.Tests.History;

public class InstallHistoryTests
{
    private static HistoryEntry Entry(string id) => new(
        id,
        new DateTimeOffset(2026, 11, 29, 16, 0, 0, TimeSpan.Zero),
        "SWC\\{3C4852D6-D47B-4F46-B05E-B5EDC1AA440E}\\0000",
        "Intel(R) Dynamic Application Loader Host Interface",
        "SWC\\3C4852D6-D47B-4F46-B05E-B5EDC1AA440E",
        new HistoryDriver("1.44.2023.710", new DateOnly(2023, 7, 11), "Intel", "oem23.inf"),
        new HistoryDriver("1.46.2024.221", new DateOnly(2025, 11, 24), "Intel", "DAL.inf"),
        id,
        "Microsoft Update Catalog d3843c72-2bc0-451b-8bc7-05a114b78447",
        InstallResult.Installed,
        null,
        42);

    [Fact]
    public void RoundTrip_KeepsEverything()
    {
        var history = InstallHistory.Empty.Add(Entry("20261129-160000-1"));

        string json = history.Serialize();
        var back = InstallHistory.Deserialize(json);

        Assert.Equal(history.Entries, back.Entries);
        Assert.Contains("\"result\": \"Installed\"", json, StringComparison.Ordinal);
        Assert.Contains("SWC\\\\3C4852D6", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", json, StringComparison.Ordinal);
    }

    [Fact]
    public void RunKindAndRelease_AreKept_AndMissingInOlderFiles()
    {
        var entry = Entry("a") with { Run = "a", Kind = "Network", Signer = "Microsoft Windows Hardware Compatibility Publisher", New = new HistoryDriver("32.0.21045.29003", null, null, null, "26.11.2") };

        Assert.Equal(entry, InstallHistory.Deserialize(InstallHistory.Empty.Add(entry).Serialize()).Entries[0]);

        string older = InstallHistory.Empty.Add(Entry("a")).Serialize();
        Assert.DoesNotContain("\"run\"", older, StringComparison.Ordinal);
        Assert.DoesNotContain("\"kind\"", older, StringComparison.Ordinal);
        Assert.DoesNotContain("\"release\"", older, StringComparison.Ordinal);
        Assert.DoesNotContain("\"signer\"", older, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_OtherSchemaVersion_Throws() =>
        Assert.Throws<InvalidDataException>(() => InstallHistory.Deserialize("""{"schemaVersion": 99, "entries": []}"""));

    [Fact]
    public void NewId_IsUniqueWithinTheHistory()
    {
        var now = new DateTimeOffset(2026, 11, 29, 16, 0, 0, TimeSpan.Zero);
        var history = InstallHistory.Empty.Add(Entry(InstallHistory.Empty.NewId(now)));

        Assert.Equal("20261129-160000-1", history.Entries[0].Id);
        Assert.Equal("20261129-160000-2", history.NewId(now));
    }

    /// <summary>A scan on another tab reads the file while an install saves its entry.</summary>
    [Fact]
    public async Task Save_WaitsWhileTheFileIsRead()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to replace a file that is being read.");
        string dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;
        try
        {
            string path = Path.Combine(dir, "history.json");
            InstallHistory.Empty.Save(path);
            Task save;
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                save = Task.Run(() => InstallHistory.Empty.Add(Entry("a")).Save(path), TestContext.Current.CancellationToken);
                await Task.Delay(150, TestContext.Current.CancellationToken);
                Assert.False(save.IsCompleted);
            }

            await save;

            Assert.Single(InstallHistory.Load(path).Entries);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SaveAndLoad_MissingFileIsEmpty()
    {
        string dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;
        try
        {
            string path = Path.Combine(dir, "history.json");
            Assert.Empty(InstallHistory.Load(path).Entries);

            InstallHistory.Empty.Add(Entry("a")).Save(path);

            Assert.Single(InstallHistory.Load(path).Entries);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
