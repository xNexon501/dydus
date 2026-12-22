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

    private static DirectoryInfo MakeWithAddedAccess(string path)
    {
        var security = SecureDirectory.AdminOnly();
        security.AddAccessRule(new FileSystemAccessRule(
            _users, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var dir = new DirectoryInfo(path);
        dir.Create(security);
        return dir;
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
