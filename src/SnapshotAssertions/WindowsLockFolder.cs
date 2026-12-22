using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace SnapshotAssertions;

/// <summary>
/// The checks of the lock folder on Windows, where access rules rather than a mode say who can reach a folder: the lock
/// folder holds copies of source files (the inline-snapshot journals), so it is created for its user only, and before
/// each use it must be a folder rather than a link, belong to this user, and let no one else in; one that lets others in
/// is made private.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsLockFolder
{
    /// <summary>Creates the lock folder for its user only, or checks the one that is there and makes it private.</summary>
    /// <param name="folder">The lock folder.</param>
    /// <exception cref="IOException">The folder is a link, belongs to another user, or lets others in and cannot be made
    /// private.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be created or written.</exception>
    internal static void Ensure(string folder) => Ensure(folder, static (directory, access) => directory.SetAccessControl(access));

    /// <summary>The checks of <see cref="Ensure(string)"/>, with the change of the folder's access rules given.</summary>
    /// <param name="folder">The lock folder.</param>
    /// <param name="setAccess">Sets a folder's access rules, or a stand-in in tests, such as one that cannot.</param>
    /// <exception cref="IOException">The folder is a link, belongs to another user, or lets others in and cannot be made
    /// private.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be created or written.</exception>
    internal static void Ensure(string folder, Action<DirectoryInfo, DirectorySecurity> setAccess)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var directory = new DirectoryInfo(Path.GetFullPath(folder));
        if (!directory.Exists)
            directory.Create(PrivateAccess(user, withOwner: true));

        directory.Refresh();
        var access = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var problem = ForeignFolderProblem(directory.FullName, directory.Attributes.HasFlag(FileAttributes.ReparsePoint), access.GetOwner(typeof(SecurityIdentifier)), user);
        if (problem is not null)
            throw new IOException(problem);

        ExclusiveFileGate.CheckWritable(directory.FullName);
        if (IsPrivate(access, user))
            return;

        var notPrivate = Message("The lock folder '{0}' lets other users in, and its access rules cannot be changed. SnapshotAssertions keeps copies of source files there, so it uses only a folder that no other user can reach: remove the folder, so that it is created again for you only.", directory.FullName);
        try
        {
            // The files first: when that stops halfway, the folder is still not private, so the next check repairs it again.
            // And once more after it, for a file that was added or opened in between.
            InheritOnly(directory);
            setAccess(directory, PrivateAccess(user, withOwner: false));
            InheritOnly(directory);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException(notPrivate, exception);
        }

        if (!IsPrivate(directory.GetAccessControl(AccessControlSections.Access), user))
            throw new IOException(notPrivate);
    }

    /// <summary>Creates or checks the lock folder and returns its final path, which passes through no link: a junction above
    /// the folder that another user can change then no longer leads this process to another folder.</summary>
    /// <param name="folder">The lock folder.</param>
    /// <returns>Its final path, or <paramref name="folder"/> itself when that cannot be read (a volume without a drive
    /// letter).</returns>
    /// <exception cref="IOException">The folder fails a check of <see cref="Ensure(string)"/>.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be created or written.</exception>
    internal static string Resolve(string folder)
    {
        Ensure(folder);
        return WindowsFinalPath.Of(folder) ?? folder;
    }

    /// <summary>Gives every file in the lock folder only the rules it inherits from the folder
    /// (<see cref="InheritOnly(FileInfo)"/>).</summary>
    /// <param name="folder">The lock folder.</param>
    private static void InheritOnly(DirectoryInfo folder)
    {
        foreach (var file in folder.EnumerateFiles())
            InheritOnly(file);
    }

    /// <summary>Gives a file in the lock folder only the rules it inherits from the folder: a file with rules of its own
    /// (also one that does not inherit) could let others read it, as Windows lets anyone pass through a folder they cannot
    /// read to a file they can. A file that is gone by then, such as another process's write check, needs none.</summary>
    /// <param name="file">The file.</param>
    internal static void InheritOnly(FileInfo file)
    {
        try
        {
            var access = file.GetAccessControl(AccessControlSections.Access);
            if (!access.AreAccessRulesProtected && access.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Count is 0)
                return;

            var inherited = new FileSecurity();
            inherited.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
            file.SetAccessControl(inherited);
        }
        catch (FileNotFoundException)
        {
            // Deleted since the folder was listed.
        }
    }

    /// <summary>Opens a handle on the lock folder that keeps it, and every folder above it, from being renamed or replaced
    /// while the handle is open: it reads the folder's entries (a handle with attribute access only does not take part in
    /// sharing) and does not share deletion, which a rename needs.</summary>
    /// <param name="folder">The lock folder.</param>
    /// <returns>The handle, to dispose when the write is done.</returns>
    /// <exception cref="IOException">The folder cannot be opened.</exception>
    internal static SafeFileHandle Pin(string folder)
    {
        const uint ListDirectory = 0x1;
        const uint ReadAttributes = 0x80;
        const uint ShareReadWrite = 0x1 | 0x2;
        var handle = WindowsFinalPath.Open(folder, ListDirectory | ReadAttributes, ShareReadWrite);
        return handle == WindowsNativeMethods.InvalidHandle
            ? throw new IOException(string.Format(CultureInfo.InvariantCulture, "The lock folder '{0}' cannot be opened (error {1}).", MessageText.EscapeLineBreaks(folder), Marshal.GetLastPInvokeError()))
            : new SafeFileHandle(handle, ownsHandle: true);
    }

    /// <summary>Returns why a lock folder is not this user's own, or <see langword="null"/>: it is a link (a junction or a
    /// symbolic link), it is on a file system without access rules (whose folders show Everyone as their owner), or it
    /// belongs to another user. Checked before anything is written in it or its rules are changed.</summary>
    /// <param name="folder">The lock folder.</param>
    /// <param name="isLink">Whether it is a link.</param>
    /// <param name="owner">Its owner, or <see langword="null"/> when it has none.</param>
    /// <param name="user">This process's user.</param>
    /// <returns>The problem, or <see langword="null"/>.</returns>
    internal static string? ForeignFolderProblem(string folder, bool isLink, IdentityReference? owner, SecurityIdentifier user)
    {
        if (isLink)
            return Message("The lock folder '{0}' is a link (a junction or a symbolic link). SnapshotAssertions keeps copies of source files there, so it uses only a folder of its own: remove the link.", folder);
        if (owner is SecurityIdentifier sid && sid.IsWellKnown(WellKnownSidType.WorldSid))
            return Message("The lock folder '{0}' is on a file system without access rules (such as FAT or exFAT), where SnapshotAssertions cannot keep it for you only. It keeps copies of source files there: point TMP to a folder on an NTFS drive.", folder);

        return user.Equals(owner)
            ? null
            : Message("The lock folder '{0}' belongs to another user. SnapshotAssertions keeps copies of source files there, so it uses only a folder of its own: remove the folder, so that it is created again for you.", folder);
    }

    /// <summary>Returns whether a folder's access rules let only its user in: they do not inherit the rules of the folder
    /// above, and no rule allows anyone else anything, also not a rule that only its files and folders inherit. A rule that
    /// denies only takes access away.</summary>
    /// <param name="access">The folder's access rules.</param>
    /// <param name="user">This process's user.</param>
    /// <returns><see langword="true"/> when only the user is let in.</returns>
    internal static bool IsPrivate(DirectorySecurity access, SecurityIdentifier user)
    {
        if (!access.AreAccessRulesProtected)
            return false;

        foreach (FileSystemAccessRule rule in access.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType is AccessControlType.Allow && !user.Equals(rule.IdentityReference))
                return false;
        }

        return true;
    }

    /// <summary>Returns the access rules of a private lock folder: full control for its user, which the files and folders in
    /// it inherit, and no rules from the folder above.</summary>
    /// <param name="user">This process's user.</param>
    /// <param name="withOwner">Whether the user is also made the owner: at creation, so that a folder created by an
    /// elevated process belongs to the user rather than to the administrators.</param>
    /// <returns>The rules.</returns>
    internal static DirectorySecurity PrivateAccess(SecurityIdentifier user, bool withOwner)
    {
        var access = new DirectorySecurity();
        if (withOwner)
            access.SetOwner(user);
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return access;
    }

    /// <summary>Formats a message about a lock folder.</summary>
    /// <param name="format">The message, with <c>{0}</c> for the folder.</param>
    /// <param name="folder">The lock folder.</param>
    /// <returns>The message.</returns>
    private static string Message(string format, string folder) => string.Format(CultureInfo.InvariantCulture, format, MessageText.EscapeLineBreaks(folder));
}
