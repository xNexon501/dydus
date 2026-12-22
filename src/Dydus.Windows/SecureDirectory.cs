using System.Collections.Concurrent;
using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Security.Authorization;
using Windows.Win32.Storage.FileSystem;

namespace Dydus.Windows;

/// <summary>
/// Folders under <c>%ProgramData%\DYDUŚ</c> that only SYSTEM and Administrators can change. Everything that
/// gets installed (downloads, extracted packages, backups) lives there.
/// WHY: the install runs elevated. A file a standard user (or malware running as one) could replace between
/// verification and installation would turn DYDUŚ into a privilege escalation. <c>%ProgramData%</c> itself
/// lets users create folders, so a pre-created <c>DYDUŚ</c> folder owned by a user must be refused, not reused.
/// </summary>
public static unsafe class SecureDirectory
{
    private static readonly SecurityIdentifier _system = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier _administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>NT SERVICE\TrustedInstaller, owner of many system folders.</summary>
    private static readonly SecurityIdentifier _trustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    /// <summary>
    /// The folders directly under <see cref="Root"/> whose added access is taken away instead of refused, like the root's.
    /// WHY only these: nothing in "logs" gets installed or decides what is. In the root itself and in the others there are only
    /// folders with their own check: one that a user put in place of ours is owned by that user, and one a user was let into is
    /// refused or needs the mark. A folder with changed files can't take the place of another one either, see
    /// <see cref="Protect"/>.
    /// </summary>
    private static readonly string[] _repairable = ["logs", "app", "work", "installer"];

    /// <summary>
    /// The folders directly under <see cref="Root"/> that, with those below them, are repaired only when they have the mark
    /// (<see cref="Protect"/>). WHY: what is in them decides what gets installed or is installed, so it must be certain that nobody
    /// changed it.
    /// </summary>
    private static readonly string[] _marked = ["history", "settings", "backup", "amd-chipset"];

    private static readonly ConcurrentQueue<string> _repairs = new();

    /// <summary>The integrity level of a process with administrator rights; one without them has "medium".</summary>
    private static readonly SecurityIdentifier _highIntegrity = new("S-1-16-12288");

    /// <summary>SYSTEM_MANDATORY_LABEL_ACE_TYPE, which .NET has no name for.</summary>
    private const AceType IntegrityLabel = (AceType)0x11;

    /// <summary>SYSTEM_MANDATORY_LABEL_NO_WRITE_UP: a process of a lower level can't change the object.</summary>
    private const int NoWriteUp = 1;

    /// <summary>
    /// SYSTEM_MANDATORY_LABEL_NO_EXECUTE_UP: a process of a lower level can't start the object. Used as the mark, see
    /// <see cref="Protect"/>; nothing in the marked folders is a program that runs from there.
    /// </summary>
    private const int NoExecuteUp = 4;

    /// <summary><c>%ProgramData%\DYDUŚ</c>.</summary>
    public static string Root =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolderOption.DoNotVerify), "Dydus");

    /// <summary>
    /// Creates <paramref name="relativePath"/> under <see cref="Root"/> (and the root itself) with an admin-only ACL
    /// when missing, then checks every level. Needs an elevated process.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">A level exists but others could change it, or it is a link.</exception>
    public static DirectoryInfo Ensure(string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        if (Path.IsPathRooted(relativePath) || relativePath.Split('\\', '/').Any(p => p is "" or "." or ".."))
        {
            throw new ArgumentException($"Not a plain relative path: {relativePath}", nameof(relativePath));
        }

        // WHY not the root's own files: the level would then reach "work" too. There are none.
        var dir = EnsureLevel(new DirectoryInfo(Root), canRepair: true, protectFiles: false, mark: false);
        string[] parts = relativePath.Split('\\', '/');
        bool canRepair = _repairable.Contains(parts[0], StringComparer.OrdinalIgnoreCase);
        bool mark = _marked.Contains(parts[0], StringComparer.OrdinalIgnoreCase);
        bool protectFiles = ProtectsFiles(relativePath);
        foreach (string part in parts)
        {
            dir = EnsureLevel(new DirectoryInfo(Path.Combine(dir.FullName, part)), canRepair, protectFiles, mark);
            canRepair = false;
        }

        return dir;
    }

    /// <summary>
    /// Marks the folders that are there and that nobody else was let into (<see cref="Protect"/>), so that one the user looks
    /// into later is repaired and not refused. WHY at the start of the app: a backup's folder is otherwise not touched before
    /// a rollback needs it. Needs an elevated process.
    /// </summary>
    public static void MarkAll()
    {
        foreach (string name in _marked.Where(n => Directory.Exists(Path.Combine(Root, n))))
        {
            try
            {
                foreach (var below in Ensure(name).EnumerateDirectories())
                {
                    TryEnsure(Path.Combine(name, below.Name));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Refused: whoever needs the folder says so.
            }
        }

        static void TryEnsure(string path)
        {
            try
            {
                Ensure(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // As above; the other folders still get their mark.
            }
        }
    }

    /// <summary>
    /// A new, empty folder with a random name under <see cref="Ensure"/>(<paramref name="relativeParent"/>),
    /// e.g. one per run for downloads.
    /// </summary>
    public static DirectoryInfo CreateUnique(string relativeParent)
    {
        var parent = Ensure(relativeParent);
        var dir = new DirectoryInfo(Path.Combine(parent.FullName, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]));
        if (dir.Exists)
        {
            throw new IOException($"Folder already exists: {dir.FullName}");
        }

        return EnsureLevel(dir, canRepair: false, ProtectsFiles(relativeParent), mark: false);
    }

    /// <summary>
    /// Whether the files get the high level too (<see cref="Protect"/>). WHY not in "work": Windows starts a program with the
    /// level of its file at most, and AMD's unpacker there is started as SYSTEM, which is above "high". Nothing in it outlives
    /// a run, and a run's folder that a user was let into is refused.
    /// </summary>
    internal static bool ProtectsFiles(string relativePath) => !relativePath.Split('\\', '/')[0].Equals("work", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for a folder (not a link) that only SYSTEM and Administrators can change. A look, not a guarantee for later: for a
    /// folder to work in, use <see cref="Ensure"/>.
    /// </summary>
    public static bool IsAdminOnly(DirectoryInfo dir)
    {
        ArgumentNullException.ThrowIfNull(dir);
        return dir.Exists && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint) && Untrusted(dir.GetAccessControl()) is null;
    }

    /// <summary>What was repaired since the last call, one English line each, for the next log.</summary>
    public static IReadOnlyList<string> TakeRepairs()
    {
        var lines = new List<string>();
        while (_repairs.TryDequeue(out string? line))
        {
            lines.Add(line);
        }

        return lines;
    }

    /// <summary>The ACL every DYDUŚ folder gets: owner Administrators, full control for SYSTEM and Administrators, nothing inherited.</summary>
    internal static DirectorySecurity AdminOnly()
    {
        var security = new DirectorySecurity();
        security.SetOwner(_administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(_system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(_administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>
    /// Null when only SYSTEM, Administrators or TrustedInstaller own the folder or are allowed anything on it;
    /// otherwise why not. WHY so strict (even read for others is refused): DYDUŚ creates these folders
    /// itself with exactly that ACL, so anything else means someone else made or changed them.
    /// </summary>
    internal static string? Untrusted(FileSystemSecurity security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsTrustedSid(owner))
        {
            return $"owned by {security.GetOwner(typeof(SecurityIdentifier))?.Value ?? "nobody"}";
        }

        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && (rule.IdentityReference is not SecurityIdentifier sid || !IsTrustedSid(sid)))
            {
                return $"{rule.IdentityReference.Value} is allowed {rule.FileSystemRights}";
            }
        }

        return null;
    }

    internal static bool IsTrustedSid(SecurityIdentifier sid) =>
        sid == _system || sid == _administrators || sid == _trustedInstaller;

    /// <summary>
    /// Whose added access can be taken away so that the folder is as DYDUŚ made it. Empty when there is none, or when more than
    /// that is different (another owner, inherited rules): then someone else made the folder.
    /// </summary>
    internal static IReadOnlyList<SecurityIdentifier> AddedAccess(CommonObjectSecurity security)
    {
        ArgumentNullException.ThrowIfNull(security);
        return security.AreAccessRulesProtected && security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && IsTrustedSid(owner)
            ? [.. security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<AuthorizationRule>()
                .Select(r => r.IdentityReference)
                .OfType<SecurityIdentifier>()
                .Where(s => !IsTrustedSid(s))
                .Distinct()]
            : [];
    }

    /// <summary>
    /// Takes added access away from a folder DYDUŚ made, also from the files that inherited it. WHY: Explorer's "Continue" on a
    /// folder without access gives the user's account full control for good, so just looking at the logs would lock DYDUŚ out.
    /// A window that still shows the folder does not block this.
    /// </summary>
    /// <param name="onlyMarked">Only when nobody without administrator rights can have changed anything in it (<see cref="Protect"/>).</param>
    /// <returns>False when it is not such a folder, or Windows refused.</returns>
    internal static bool TryRepair(DirectoryInfo dir, bool onlyMarked = false)
    {
        // WHY by handle and not by path: whoever has the access could put a link in the folder's place between the check
        // and the change, and the change would hit the link's target.
        using var handle = Open(dir, FileSystemRights.ListDirectory | FileSystemRights.ChangePermissions);
        if (handle.IsInvalid)
        {
            return false;
        }

        try
        {
            if (File.GetAttributes(handle).HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            var security = new HandleSecurity(handle);
            var added = AddedAccess(security);
            if (added.Count == 0 || (onlyMarked && !(IsMarked(ReadLabel(handle)) && AllHaveTheLevel(dir))))
            {
                return false;
            }

            foreach (var sid in added)
            {
                security.PurgeAccessRules(sid);
            }

            security.Save(handle);
            _repairs.Enqueue($"Access to {dir.FullName} that was added for {string.Join(", ", added.Select(s => s.Value))} was removed (Explorer adds it on \"Continue\")");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            // The caller checks the folder again and refuses it.
            return false;
        }
    }

    /// <summary>
    /// Gives the folder and those below it Windows' integrity level "high", so that a program without administrator rights can't
    /// create or rename anything in them or change their access, not even one whose user was given full control (Explorer's
    /// "Continue"); looking stays possible. With <paramref name="files"/> it can't change or delete the files either. WHY: with
    /// that access a program could change the history or the settings, or write a log, rename "logs" to "history" and take the
    /// access away again. Then nothing shows it: administrators own the folder and the file. Tried with a limited process:
    /// every step of it works without the level, none with it, and it can't take the level away.
    /// The level alone doesn't say since when: a folder that was opened before it had one gets it too, while it is refused. So
    /// <paramref name="mark"/> is for one that nobody else has access to now: from then on it can only have been looked into.
    /// </summary>
    /// <remarks>WHY a failure is ignored: the access rules, which are always checked, are what keeps others out.</remarks>
    internal static void Protect(DirectoryInfo dir, bool files, bool mark = false)
    {
        using var handle = Open(dir, FileSystemRights.ListDirectory | FileSystemRights.TakeOwnership);
        if (handle.IsInvalid || File.GetAttributes(handle).HasFlag(FileAttributes.ReparsePoint))
        {
            return;
        }

        var now = ReadLabel(handle);
        if (IsProtected(now, files) && (!mark || IsMarked(now)))
        {
            return;
        }

        byte[] label = new byte[sizeof(int) + _highIntegrity.BinaryLength];
        label[0] = (byte)(mark ? NoWriteUp | NoExecuteUp : NoWriteUp);
        _highIntegrity.GetBinaryForm(label, sizeof(int));
        var acl = new RawAcl(GenericAcl.AclRevision, 1);
        acl.InsertAce(0, new CustomAce(IntegrityLabel, files ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.ContainerInherit, label));
        byte[] bytes = new byte[acl.BinaryLength];
        acl.GetBinaryForm(bytes, 0);
        fixed (byte* pointer = bytes)
        {
            _ = PInvoke.SetSecurityInfo((HANDLE)handle.DangerousGetHandle(), SE_OBJECT_TYPE.SE_FILE_OBJECT, OBJECT_SECURITY_INFORMATION.LABEL_SECURITY_INFORMATION, default, default, null, (ACL*)pointer);
        }
    }

    /// <summary>The folder's integrity label, null when it has none.</summary>
    internal static RawAcl? ReadLabel(SafeFileHandle folder)
    {
        ACL* acl = null;
        PSECURITY_DESCRIPTOR descriptor = default;
        try
        {
            return PInvoke.GetSecurityInfo((HANDLE)folder.DangerousGetHandle(), SE_OBJECT_TYPE.SE_FILE_OBJECT, OBJECT_SECURITY_INFORMATION.LABEL_SECURITY_INFORMATION, null, null, null, &acl, &descriptor) == WIN32_ERROR.ERROR_SUCCESS && acl is not null
                ? new RawAcl(new ReadOnlySpan<byte>(acl, acl->AclSize).ToArray(), 0)
                : null;
        }
        finally
        {
            PInvoke.LocalFree((HLOCAL)descriptor.Value);
        }
    }

    /// <summary>Whether the label is at least the one <see cref="Protect"/> sets.</summary>
    internal static bool IsProtected(RawAcl? label, bool files) =>
        HasLevel(label, NoWriteUp, flags => flags.HasFlag(files ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.ContainerInherit));

    /// <summary>
    /// Whether <see cref="Protect"/> marked this very folder. WHY not one that has the mark from the folder above: that one is
    /// marked on its own, whoever was let into the folders below it.
    /// </summary>
    internal static bool IsMarked(RawAcl? label) => HasLevel(label, NoWriteUp | NoExecuteUp, flags => !flags.HasFlag(AceFlags.Inherited));

    private static bool HasLevel(RawAcl? label, int mask, Func<AceFlags, bool> flags) => label is not null && label.Cast<GenericAce>().OfType<CustomAce>().Any(ace =>
        ace.AceType == IntegrityLabel
        && flags(ace.AceFlags)
        && !ace.AceFlags.HasFlag(AceFlags.InheritOnly)
        && ace.GetOpaque() is { Length: > sizeof(int) } data
        && (data[0] & mask) == mask
        && new SecurityIdentifier(data, sizeof(int)).CompareTo(_highIntegrity) >= 0);

    /// <summary>
    /// Whether everything in the folder has the level. WHY asked, though it passes the level on: a file that was moved in keeps
    /// what it had, and one without the level could have been changed while the user had access.
    /// </summary>
    private static bool AllHaveTheLevel(DirectoryInfo dir)
    {
        foreach (var entry in dir.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            // WHY nothing but the rules is asked for: a file another DYDUŚ holds as its lock can't be opened for reading.
            using var handle = Open(entry, default);
            if (handle.IsInvalid || !HasLevel(ReadLabel(handle), NoWriteUp, _ => true))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The folder itself, also when it is a link, for reading its access rules and for <paramref name="change"/>.</summary>
    internal static SafeFileHandle Open(FileSystemInfo dir, FileSystemRights change) => PInvoke.CreateFile(
        dir.FullName,
        (uint)(FileSystemRights.ReadPermissions | FileSystemRights.ReadAttributes | change),
        FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
        null,
        FILE_CREATION_DISPOSITION.OPEN_EXISTING,
        FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
        null);

    /// <summary>Owner and access rules of an open folder.</summary>
    private sealed class HandleSecurity(SafeFileHandle folder)
        : ObjectSecurity<FileSystemRights>(isContainer: true, ResourceType.FileObject, folder, AccessControlSections.Owner | AccessControlSections.Access)
    {
        public void Save(SafeFileHandle folder) => Persist(folder, AccessControlSections.Access);
    }

    /// <param name="canRepair">Added access is always taken away.</param>
    /// <param name="mark">Added access is taken away when the folder has the mark, and it gets the mark now if nobody else has access.</param>
    private static DirectoryInfo EnsureLevel(DirectoryInfo dir, bool canRepair, bool protectFiles, bool mark)
    {
        // Create with the ACL in one step, so the folder never exists with an inherited (user-writable) ACL.
        // An existing folder is left as it is and checked below.
        if (!dir.Exists)
        {
            dir.Create(AdminOnly());
        }

        dir.Refresh();
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            // WHY: a junction or symlink would send our writes (and installs) somewhere else.
            throw new UnauthorizedAccessException($"Refusing {dir.FullName}: it is a link, not a folder.");
        }

        // WHY before the check: also a folder that is refused below must not be changed until the user has put it right.
        var security = dir.GetAccessControl();
        string? reason = Untrusted(security);
        if (Environment.IsPrivilegedProcess && security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && IsTrustedSid(owner))
        {
            if (mark && reason is null && !security.AreAccessRulesProtected)
            {
                // WHY: a folder that was moved here has its rules from above. Opened, it could not be told from one a user made.
                dir.SetAccessControl(AdminOnly());
            }

            Protect(dir, protectFiles, mark && reason is null);
        }

        if (reason is not null && (canRepair || mark) && Environment.IsPrivilegedProcess && TryRepair(dir, onlyMarked: !canRepair))
        {
            reason = Untrusted(dir.GetAccessControl());
        }

        if (reason is not null)
        {
            throw new UnauthorizedAccessException(
                $"Refusing {dir.FullName}: {reason}. DYDUŚ only uses folders that just SYSTEM and Administrators can open. If you opened this folder in Explorer and clicked \"Continue\", remove your account under Properties, Security, Advanced. Deleting the folder also deletes what DYDUŚ keeps in it.");
        }

        return dir;
    }
}
