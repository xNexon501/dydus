using System.Security.AccessControl;
using System.Security.Principal;

namespace Dydus.Windows.Tests;

public class SecureDirectoryTests
{
    private static readonly SecurityIdentifier _users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier _administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    [Fact]
    public void AdminOnly_IsTrusted() => Assert.Null(SecureDirectory.Untrusted(SecureDirectory.AdminOnly()));

    [Fact]
    public void OwnedByAUser_IsNotTrusted()
    {
        var security = SecureDirectory.AdminOnly();
        security.SetOwner(_users);

        Assert.NotNull(SecureDirectory.Untrusted(security));
    }

    [Theory]
    [InlineData(FileSystemRights.ReadAndExecute)]
    [InlineData(FileSystemRights.CreateDirectories)]
    [InlineData(FileSystemRights.Modify)]
    public void AnyAllowRuleForOthers_IsNotTrusted(FileSystemRights rights)
    {
        var security = SecureDirectory.AdminOnly();
        security.AddAccessRule(new FileSystemAccessRule(_users, rights, AccessControlType.Allow));

        Assert.NotNull(SecureDirectory.Untrusted(security));
    }

    [Fact]
    public void DenyRuleForOthers_IsFine()
    {
        var security = SecureDirectory.AdminOnly();
        security.AddAccessRule(new FileSystemAccessRule(_users, FileSystemRights.FullControl, AccessControlType.Deny));

        Assert.Null(SecureDirectory.Untrusted(security));
    }

    [Fact]
    public void AdminOnly_IsProtectedAndOwnedByAdministrators()
    {
        var security = SecureDirectory.AdminOnly();

        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(_administrators, security.GetOwner(typeof(SecurityIdentifier)));
    }

    [Fact]
    public void UserFolderUnderTemp_IsNotTrusted()
    {
        // A folder a standard user creates gets the user's own ACL: exactly what must be refused.
        var dir = Directory.CreateTempSubdirectory("dydus-test-");
        try
        {
            Assert.NotNull(SecureDirectory.Untrusted(dir.GetAccessControl()));
        }
        finally
        {
            dir.Delete();
        }
    }

    [Fact]
    public void AddedAccess_NamesWhoWasAddedToOurFolder()
    {
        var security = SecureDirectory.AdminOnly();
        Assert.Empty(SecureDirectory.AddedAccess(security));

        security.AddAccessRule(new FileSystemAccessRule(_users, FileSystemRights.FullControl, AccessControlType.Allow));

        Assert.Equal([_users], SecureDirectory.AddedAccess(security));
    }

    [Fact]
    public void AddedAccess_NotOurFolder_NamesNobody()
    {
        var owned = SecureDirectory.AdminOnly();
        owned.AddAccessRule(new FileSystemAccessRule(_users, FileSystemRights.FullControl, AccessControlType.Allow));
        owned.SetOwner(_users);
        Assert.Empty(SecureDirectory.AddedAccess(owned));

        var inheriting = SecureDirectory.AdminOnly();
        inheriting.AddAccessRule(new FileSystemAccessRule(_users, FileSystemRights.FullControl, AccessControlType.Allow));
        inheriting.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        Assert.Empty(SecureDirectory.AddedAccess(inheriting));
    }

    /// <summary>As after Explorer's "Continue", with its window still open on the folder.</summary>
    [Fact]
    public void TryRepair_TakesTheAccessFromTheFolderAndItsFiles_WhileTheFolderIsWatched()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can make a folder that Administrators own.");
        using var temp = new TempFolder();
        var dir = MakeWithAddedAccess(Path.Combine(temp.Path, "ours"));
        string file = Path.Combine(dir.FullName, "log.txt");
        File.WriteAllText(file, "x");
        Assert.NotNull(SecureDirectory.Untrusted(new FileInfo(file).GetAccessControl()));
        using var window = new FileSystemWatcher(dir.FullName) { EnableRaisingEvents = true };

        Assert.True(SecureDirectory.TryRepair(dir));

        Assert.Null(SecureDirectory.Untrusted(dir.GetAccessControl()));
        Assert.DoesNotContain(
            new FileInfo(file).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            r => r.IdentityReference == _users);
        Assert.Contains(SecureDirectory.TakeRepairs(), l => l.Contains(dir.FullName, StringComparison.Ordinal));
        Assert.Equal("x", File.ReadAllText(file));
    }

    [Fact]
    public void TryRepair_LeavesALinkAndItsTargetAlone()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can make a folder that Administrators own.");
        using var temp = new TempFolder();
        var target = MakeWithAddedAccess(Path.Combine(temp.Path, "target"));
        var link = Directory.CreateSymbolicLink(Path.Combine(temp.Path, "link"), target.FullName);

        Assert.False(SecureDirectory.TryRepair((DirectoryInfo)link));

        Assert.NotNull(SecureDirectory.Untrusted(target.GetAccessControl()));
    }

    /// <summary>The history, looked into with Explorer: marked while only administrators had access, so nothing in it was changed.</summary>
    [Fact]
    public void TryRepair_OnlyMarked_AFolderMarkedBeforeItWasOpened()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can set the level.");
        using var temp = new TempFolder();
        var dir = MakeOurs(Path.Combine(temp.Path, "history"));
        File.WriteAllText(Path.Combine(dir.FullName, "history.json"), "x");
        SecureDirectory.Protect(dir, files: true, mark: true);
        LetIn(dir);

        Assert.True(SecureDirectory.TryRepair(dir, onlyMarked: true));

        Assert.Null(SecureDirectory.Untrusted(dir.GetAccessControl()));
        Assert.True(SecureDirectory.IsMarked(Label(dir)));
    }

    /// <summary>0.7.0 gives the level also to a folder that was opened before; what happened in it until then is not known.</summary>
    [Fact]
    public void TryRepair_OnlyMarked_NotAFolderThatGotOnlyTheLevel()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can set the level.");
        using var temp = new TempFolder();
        var dir = MakeWithAddedAccess(Path.Combine(temp.Path, "history"));
        SecureDirectory.Protect(dir, files: true);

        Assert.False(SecureDirectory.TryRepair(dir, onlyMarked: true));

        Assert.NotNull(SecureDirectory.Untrusted(dir.GetAccessControl()));
    }

    /// <summary>The backup folder passes its label on, also to a backup that someone was let into before.</summary>
    [Fact]
    public void TryRepair_OnlyMarked_NotAFolderThatHasTheMarkFromAbove()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can set the level.");
        using var temp = new TempFolder();
        var backup = MakeOurs(Path.Combine(temp.Path, "backup"));
        var opened = MakeWithAddedAccess(Path.Combine(backup.FullName, "20261222-1"));

        SecureDirectory.Protect(backup, files: true, mark: true);
        SecureDirectory.Protect(opened, files: true);

        Assert.True(SecureDirectory.IsProtected(Label(opened), files: true));
        Assert.False(SecureDirectory.IsMarked(Label(opened)));
        Assert.False(SecureDirectory.TryRepair(opened, onlyMarked: true));
    }

    /// <summary>A file that was moved in keeps the level it had; without one it could have been changed.</summary>
    [Fact]
    public void TryRepair_OnlyMarked_NotWithAFileThatHasNoLevel()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can set the level.");
        using var temp = new TempFolder();
        var dir = MakeOurs(Path.Combine(temp.Path, "backup"));
        SecureDirectory.Protect(dir, files: true, mark: true);
        string outside = Path.Combine(temp.Path, "driver.sys");
        File.WriteAllText(outside, "x");
        var below = dir.CreateSubdirectory("below");
        File.Move(outside, Path.Combine(below.FullName, "driver.sys"));
        LetIn(dir);

        Assert.False(SecureDirectory.TryRepair(dir, onlyMarked: true));
    }

    /// <summary>The label is read without opening the file: another DYDUŚ window holds its lock in such a folder.</summary>
    [Fact]
    public void TryRepair_OnlyMarked_AFileInItIsLocked()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can set the level.");
        using var temp = new TempFolder();
        var dir = MakeOurs(Path.Combine(temp.Path, "amd-chipset"));
        SecureDirectory.Protect(dir, files: true, mark: true);
        using var held = new FileStream(Path.Combine(dir.FullName, "lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        LetIn(dir);

        Assert.True(SecureDirectory.TryRepair(dir, onlyMarked: true));
    }

    /// <summary>A folder that 0.7.0 gave the level, or that has it from above, still gets its own mark.</summary>
    [Fact]
    public void Protect_Mark_IsAddedToTheLevelAFolderHas()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can set the level.");
        using var temp = new TempFolder();
        var dir = MakeOurs(Path.Combine(temp.Path, "backup"));
        SecureDirectory.Protect(dir, files: true);
        Assert.False(SecureDirectory.IsMarked(Label(dir)));

        SecureDirectory.Protect(dir, files: true, mark: true);
        var below = dir.CreateSubdirectory("20261222-1");
        SecureDirectory.Protect(below, files: true, mark: true);
        SecureDirectory.Protect(dir, files: true);

        Assert.True(SecureDirectory.IsMarked(Label(dir)));
        Assert.True(SecureDirectory.IsMarked(Label(below)));
    }

    [Fact]
    public void IsAdminOnly_NotForAFolderSomeoneWasLetInto_NorALinkToOurs()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can make a folder that Administrators own.");
        using var temp = new TempFolder();
        var ours = new DirectoryInfo(Path.Combine(temp.Path, "ours"));
        ours.Create(SecureDirectory.AdminOnly());

        Assert.True(SecureDirectory.IsAdminOnly(new DirectoryInfo(ours.FullName)));
        Assert.False(SecureDirectory.IsAdminOnly(MakeWithAddedAccess(Path.Combine(temp.Path, "opened"))));
        Assert.False(SecureDirectory.IsAdminOnly((DirectoryInfo)Directory.CreateSymbolicLink(Path.Combine(temp.Path, "link"), ours.FullName)));
        Assert.False(SecureDirectory.IsAdminOnly(new DirectoryInfo(Path.Combine(temp.Path, "none"))));
    }

    /// <summary>What a program could do with access Explorer added is shut off for the folder, those below it and new ones.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Protect_GivesTheFolderAndThoseBelowItTheHighLevel_AndTheFilesOnlyWhenAsked(bool files)
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can set the level.");
        using var temp = new TempFolder();
        var dir = MakeWithAddedAccess(Path.Combine(temp.Path, "ours"));
        var below = dir.CreateSubdirectory("run");
        File.WriteAllText(Path.Combine(dir.FullName, "log.txt"), "x");
        Assert.False(SecureDirectory.IsProtected(Label(dir), files));

        SecureDirectory.Protect(dir, files);
        SecureDirectory.Protect(dir, files);
        File.WriteAllText(Path.Combine(below.FullName, "later.txt"), "x");

        Assert.True(SecureDirectory.IsProtected(Label(dir), files));
        Assert.True(SecureDirectory.IsProtected(Label(below), files));
        Assert.True(SecureDirectory.IsProtected(Label(dir.CreateSubdirectory("later")), files));
        Assert.Equal(files, Label(new DirectoryInfo(Path.Combine(dir.FullName, "log.txt"))) is not null);
        Assert.Equal(files, Label(new DirectoryInfo(Path.Combine(below.FullName, "later.txt"))) is not null);
        Assert.Contains(dir.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(), r => r.IdentityReference == _administrators);
    }

    /// <summary>The root passes its level on to the folders only; one that keeps something then gets it for its files as well.</summary>
    [Fact]
    public void Protect_AFolderThatHasTheLevelFromAbove_GetsItForItsFilesToo()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can set the level.");
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root"));
        SecureDirectory.Protect(root, files: false);
        var history = root.CreateSubdirectory("history");
        string file = Path.Combine(history.FullName, "history.json");
        File.WriteAllText(file, "x");
        Assert.True(SecureDirectory.IsProtected(Label(history), files: false));

        SecureDirectory.Protect(history, files: true);

        Assert.True(SecureDirectory.IsProtected(Label(history), files: true));
        Assert.NotNull(Label(new DirectoryInfo(file)));

        // What goes out of the folder is an ordinary file again: a restored program or driver must not keep the level.
        string copy = Path.Combine(temp.Path, "copy.json");
        File.Copy(file, copy);
        Assert.Null(Label(new DirectoryInfo(copy)));
    }

    [Theory]
    [InlineData("history", true)]
    [InlineData("backup\\20261222-1", true)]
    [InlineData("work", false)]
    [InlineData("Work\\run", false)]
    [InlineData("app\\work", true)]
    public void ProtectsFiles_EverywhereButInWork(string path, bool expected) => Assert.Equal(expected, SecureDirectory.ProtectsFiles(path));

    [Fact]
    public void Protect_LeavesALinksTargetAlone()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can set the level.");
        using var temp = new TempFolder();
        var target = Directory.CreateDirectory(Path.Combine(temp.Path, "target"));

        SecureDirectory.Protect((DirectoryInfo)Directory.CreateSymbolicLink(Path.Combine(temp.Path, "link"), target.FullName), files: true);

        Assert.Null(Label(target));
    }

    [Theory]
    [InlineData("S-1-16-12288", AceFlags.ContainerInherit, 1, true)]
    [InlineData("S-1-16-16384", AceFlags.ContainerInherit | AceFlags.ObjectInherit | AceFlags.Inherited, 3, true)]
    [InlineData("S-1-16-8192", AceFlags.ContainerInherit, 1, false)]
    [InlineData("S-1-16-12288", AceFlags.None, 1, false)]
    [InlineData("S-1-16-12288", AceFlags.ContainerInherit | AceFlags.InheritOnly, 1, false)]
    [InlineData("S-1-16-12288", AceFlags.ContainerInherit, 2, false)]
    public void IsProtected_OnlyByAHighLevelThatForbidsWritingHereAndBelow(string level, AceFlags flags, byte mask, bool expected)
    {
        var sid = new SecurityIdentifier(level);
        byte[] data = new byte[4 + sid.BinaryLength];
        data[0] = mask;
        sid.GetBinaryForm(data, 4);
        var acl = new RawAcl(GenericAcl.AclRevision, 1);
        acl.InsertAce(0, new CustomAce((AceType)0x11, flags, data));

        Assert.Equal(expected, SecureDirectory.IsProtected(acl, files: false));
        Assert.Equal(expected && flags.HasFlag(AceFlags.ObjectInherit), SecureDirectory.IsProtected(acl, files: true));
    }

    [Fact]
    public void IsProtected_NotWithoutALabel() => Assert.False(SecureDirectory.IsProtected(null, files: false));

    private static RawAcl? Label(DirectoryInfo dir)
    {
        using var handle = SecureDirectory.Open(dir, default);
        return SecureDirectory.ReadLabel(handle);
    }

    private static DirectoryInfo MakeWithAddedAccess(string path)
    {
        var dir = MakeOurs(path);
        LetIn(dir);
        return dir;
    }

    private static DirectoryInfo MakeOurs(string path)
    {
        var dir = new DirectoryInfo(path);
        dir.Create(SecureDirectory.AdminOnly());
        return dir;
    }

    /// <summary>What Explorer's "Continue" does.</summary>
    private static void LetIn(DirectoryInfo dir)
    {
        var security = dir.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            _users, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(security);
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("dydus-test-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("work\\..\\..")]
    [InlineData("C:\\Windows")]
    [InlineData("work\\\\x")]
    public void Ensure_RejectsPathsThatLeaveTheRoot(string relativePath) =>
        Assert.Throws<ArgumentException>(() => SecureDirectory.Ensure(relativePath));
}
