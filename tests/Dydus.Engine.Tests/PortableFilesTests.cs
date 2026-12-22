using System.IO.Compression;

namespace Dydus.Engine.Tests;

public sealed class PortableFilesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dydus-test-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Unpack_WritesEveryFileWithItsFolders()
    {
        Unpack();

        Assert.Equal("library", File.ReadAllText(InFolder("a.dll")));
        Assert.Equal("texts", File.ReadAllText(InFolder("en-us", "a.dll.mui")));
        Assert.Equal(2, Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void Unpack_SecondStart_WritesNothing()
    {
        Unpack();
        var old = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(InFolder("a.dll"), old);

        Unpack();

        Assert.Equal(old, File.GetLastWriteTimeUtc(InFolder("a.dll")));
    }

    [Fact]
    public void Unpack_BringsBackAMissingAndACutOffFile()
    {
        Unpack();
        File.Delete(InFolder("en-us", "a.dll.mui"));
        File.WriteAllText(InFolder("a.dll"), "lib");

        Unpack();

        Assert.Equal("library", File.ReadAllText(InFolder("a.dll")));
        Assert.Equal("texts", File.ReadAllText(InFolder("en-us", "a.dll.mui")));
    }

    [Fact]
    public void Unpack_WholeFileInUse_IsLeftAlone()
    {
        Unpack();
        using var loaded = new FileStream(InFolder("a.dll"), FileMode.Open, FileAccess.Read, FileShare.Read);

        Unpack();

        Assert.Equal(2, Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void Unpack_FileThatCantBeReplaced_ThrowsAndLeavesNoPart()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Elsewhere an open file can be replaced.");
        File.WriteAllText(InFolder("a.dll"), "lib");
        using var inUse = new FileStream(InFolder("a.dll"), FileMode.Open, FileAccess.Read, FileShare.Read);

        var ex = Assert.ThrowsAny<Exception>(Unpack);

        Assert.True(ex is IOException or UnauthorizedAccessException);
        Assert.Equal([InFolder("a.dll")], Directory.GetFiles(_folder));
    }

    [Fact]
    public void DeleteCopies_KeepsTheAppsOwnANewOneOneInUseAndARefusedOne()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Elsewhere a folder with an open file can be renamed.");
        foreach (string name in (string[])["old", "own", "refused", "used"])
        {
            Directory.CreateDirectory(InFolder(name));
            File.WriteAllText(InFolder(name, "a.dll"), "x");
        }

        using var inUse = PortableFiles.Hold(InFolder("used"));
        foreach (var folder in new DirectoryInfo(_folder).GetDirectories())
        {
            folder.CreationTimeUtc = DateTime.UtcNow.AddDays(-1);
            folder.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-1);
        }

        Directory.CreateDirectory(InFolder("new"));

        Assert.Equal(1, PortableCleanup.DeleteCopies(new DirectoryInfo(_folder), InFolder("own"), d => d.Name != "refused"));

        Assert.Equal(["new", "own", "refused", "used"], new DirectoryInfo(_folder).GetDirectories().Select(d => d.Name).Order());
        Assert.True(File.Exists(InFolder("used", "a.dll")));
    }

    /// <summary>Windows went down in the middle of an install: the 4 GB of that run go, those of a run that may still work stay.</summary>
    [Fact]
    public void WorkCleanup_OnlyFoldersOlderThanADay_ThatNobodyElseCanChange()
    {
        foreach (var (name, hours) in new[] { ("left", 30), ("today", 20), ("opened", 30) })
        {
            var folder = Directory.CreateDirectory(InFolder(name));
            File.WriteAllText(InFolder(name, "driver.cab"), "x");
            folder.CreationTimeUtc = DateTime.UtcNow.AddHours(-hours);
            folder.LastWriteTimeUtc = DateTime.UtcNow.AddHours(-hours);
        }

        File.WriteAllText(InFolder("update.lock"), "");

        Assert.Equal(1, WorkCleanup.Run(new DirectoryInfo(_folder), d => d.Name != "opened"));

        Assert.Equal(["opened", "today"], new DirectoryInfo(_folder).GetDirectories().Select(d => d.Name).Order());
        Assert.True(File.Exists(InFolder("update.lock")));
    }

    [Fact]
    public void Hold_TwoAppsOfOneVersionAtATime()
    {
        using var first = PortableFiles.Hold(_folder);
        using var second = PortableFiles.Hold(_folder);

        Assert.True(File.Exists(InFolder("in-use")));
    }

    [Fact]
    public void FirstAccepted_TakesTheNextFolderWhenOneIsRefused()
    {
        Assert.Equal("v", PortableFiles.FirstAccepted("v", name => name));
        Assert.Equal("v-3", PortableFiles.FirstAccepted("v", name => name is "v" or "v-2" ? throw new UnauthorizedAccessException() : name));
    }

    [Fact]
    public void FirstAccepted_AllRefused_SaysWhy()
    {
        int asked = 0;

        var ex = Assert.Throws<UnauthorizedAccessException>(() => PortableFiles.FirstAccepted("v", _ =>
        {
            asked++;
            throw new UnauthorizedAccessException("not ours");
        }));

        Assert.Equal("not ours", ex.Message);
        Assert.Equal(10, asked);
    }

    [Fact]
    public void Unpack_ANameThatLeadsOut_IsRefused()
    {
        string inner = Directory.CreateDirectory(InFolder("inner")).FullName;
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(archive, "../inner2/a.dll", "library");
        }

        zip.Position = 0;

        Assert.Throws<IOException>(() => PortableFiles.Unpack(zip, inner));
        Assert.False(Directory.Exists(InFolder("inner2")));
    }

    private void Unpack()
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            archive.CreateEntry("en-us/");
            Add(archive, "a.dll", "library");
            Add(archive, "en-us/a.dll.mui", "texts");
        }

        zip.Position = 0;
        PortableFiles.Unpack(zip, _folder);
    }

    private static void Add(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(content);
    }

    private string InFolder(params string[] parts) => Path.Combine([_folder, .. parts]);
}
