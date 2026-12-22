using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// Writes a file through a temporary file in its folder that is then moved over it, so that a reader never sees it half
/// written: the move publishes the old or the new content, never a mix. The temporary name is a GUID alone, not the
/// target's name with a suffix, so that a name close to the file system's limit for one name still gets a temporary file,
/// and parallel writers of different files never meet on one. Parallel writers of one file (the test processes of two
/// target frameworks) can meet a transient sharing failure on Windows, which the move rides out by trying again; the last
/// writer wins.
/// <para>
/// The new file keeps who can read and write the file it replaces, and the temporary file is never more open than that
/// file, so that neither opens the content to anyone the replaced file did not: on Linux and macOS the temporary file is
/// created for its user only and gets the replaced file's mode before it replaces it; on Windows it gets the replaced
/// file's own access rules (a move would otherwise leave the folder's inherited rules) before anything is written to it.
/// On Linux and macOS only the mode is kept: an access list of the replaced file is not copied, and the new file gets
/// the entries its folder passes on (a default access list on Linux, inherited entries on macOS), as any new file there
/// does. A file that does not exist yet gets the defaults of the folder and the process, as any new file does.
/// </para>
/// </summary>
internal static class AtomicFile
{
    /// <summary>The permissions of a mode for the file's group.</summary>
    private const UnixFileMode GroupBits = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;

    /// <summary>The permissions of a mode for other users.</summary>
    private const UnixFileMode OtherBits = UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>The permissions of a mode, without the set-user-ID, set-group-ID and sticky bits, which a replacement
    /// does not take over.</summary>
    private const UnixFileMode PermissionBits = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | GroupBits | OtherBits;

    /// <summary>The mode of a temporary file while it is written: its user's only.</summary>
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Writes a file atomically, keeping who can read it.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    internal static Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => ReplaceAsync(path, bytes, keepAccess: true, created: null, cancellationToken);

    /// <summary>Writes a file atomically with the access of a new file in its folder, whatever the file it replaces had:
    /// for the files in the private lock folder, which take the folder's access.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    internal static Task WriteNewAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => ReplaceAsync(path, bytes, keepAccess: false, created: null, cancellationToken);

    /// <summary>Writes a file atomically.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="keepAccess">Whether the file keeps the access of the file it replaces, or gets that of a new file.</param>
    /// <param name="created">Called with the temporary file's path once it has its access and before its content is
    /// written; for tests.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    internal static async Task ReplaceAsync(string path, ReadOnlyMemory<byte> bytes, bool keepAccess, Func<string, Task>? created, CancellationToken cancellationToken)
    {
        var tempPath = Path.Join(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            if (OperatingSystem.IsWindows())
                await CreateOnWindowsAsync(tempPath, bytes, keepAccess ? AccessOf(path, ReadAccess) : null, created, cancellationToken).ConfigureAwait(false);
            else
                await CreateOnUnixAsync(tempPath, path, bytes, keepAccess ? ModeOf(path) : null, created, cancellationToken).ConfigureAwait(false);

            await SnapshotEvaluator.RetryTransientAsync(() => File.Move(tempPath, path, overwrite: true), path, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // On success the temporary file was moved away; on a failed or canceled write or move this removes it.
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    /// <summary>
    /// Creates a temporary file with its bytes on Linux or macOS. When it replaces a file, it is created for its user
    /// only; the groups of the two files are read while it is still empty, and its final mode is set through its own handle
    /// (<c>fchmod</c>), so that a link that another user puts in its place cannot turn the change onto another file.
    /// </summary>
    /// <param name="tempPath">The temporary file.</param>
    /// <param name="path">The file it replaces.</param>
    /// <param name="bytes">Its bytes.</param>
    /// <param name="replaced">The replaced file's permissions, or <see langword="null"/> for the mode of a new file.</param>
    /// <param name="created">Called once it is created, before its content is written; for tests.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is written.</returns>
    [UnsupportedOSPlatform("windows")]
    private static async Task CreateOnUnixAsync(string tempPath, string path, ReadOnlyMemory<byte> bytes, UnixFileMode? replaced, Func<string, Task>? created, CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (replaced is not null)
            options.UnixCreateMode = PrivateFile;
        var stream = new FileStream(tempPath, options);
        await using (stream.ConfigureAwait(false))
        {
            UnixFileMode? mode = replaced is { } kept ? await ReplacementModeAsync(path, tempPath, kept, cancellationToken).ConfigureAwait(false) : null;
            if (created is not null)
                await created(tempPath).ConfigureAwait(false);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (mode is { } final)
                File.SetUnixFileMode(stream.SafeFileHandle, final);
        }
    }

    /// <summary>Creates a temporary file with its bytes on Windows, with the given access rules: set while the file is
    /// still empty, by its path, so that the folder's inherited rules are applied as to any file (a file created with rules
    /// of its own inherits none).</summary>
    /// <param name="tempPath">The temporary file.</param>
    /// <param name="bytes">Its bytes.</param>
    /// <param name="access">Its access rules, or <see langword="null"/> for the folder's inherited ones.</param>
    /// <param name="created">Called once it has its rules, before its content is written; for tests.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is written.</returns>
    [SupportedOSPlatform("windows")]
    private static async Task CreateOnWindowsAsync(string tempPath, ReadOnlyMemory<byte> bytes, FileSecurity? access, Func<string, Task>? created, CancellationToken cancellationToken)
    {
        var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            if (access is not null)
                new FileInfo(tempPath).SetAccessControl(access);
            if (created is not null)
                await created(tempPath).ConfigureAwait(false);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Returns a file's permissions, or <see langword="null"/> when it does not exist.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its permissions (<see cref="PermissionBits"/>).</returns>
    [UnsupportedOSPlatform("windows")]
    internal static UnixFileMode? ModeOf(string path)
    {
        try
        {
            return File.GetUnixFileMode(path) & PermissionBits;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Returns the mode of a replacement: the replaced file's, unless the replacement belongs to another group
    /// and the replaced file's group and other users have different permissions (<see cref="NarrowedMode"/>).</summary>
    /// <param name="path">The replaced file.</param>
    /// <param name="tempPath">The replacement.</param>
    /// <param name="mode">The replaced file's permissions.</param>
    /// <param name="cancellationToken">A token to cancel the read of the groups.</param>
    /// <returns>The replacement's mode.</returns>
    [UnsupportedOSPlatform("windows")]
    internal static async Task<UnixFileMode> ReplacementModeAsync(string path, string tempPath, UnixFileMode mode, CancellationToken cancellationToken)
    {
        if (NarrowedMode(mode) == mode)
            return mode;

        var entries = await ExclusiveFileGate.ReadEntriesAsync([path, tempPath], cancellationToken).ConfigureAwait(false);
        return entries[0].Gid == entries[1].Gid ? mode : NarrowedMode(mode);
    }

    /// <summary>Returns the mode a replacement in another group gets: the members of the replaced file's group become
    /// other users, and the members of the replacement's group never had the old group's permissions, so both groups and
    /// other users get only what the old group and other users both had. Nobody gains access; some may lose it.</summary>
    /// <param name="mode">The replaced file's permissions.</param>
    /// <returns>The narrowed permissions; <paramref name="mode"/> itself when its group and other users have the same
    /// permissions.</returns>
    internal static UnixFileMode NarrowedMode(UnixFileMode mode)
        => (mode & ~(GroupBits | OtherBits))
            | Shared(mode, UnixFileMode.GroupRead, UnixFileMode.OtherRead)
            | Shared(mode, UnixFileMode.GroupWrite, UnixFileMode.OtherWrite)
            | Shared(mode, UnixFileMode.GroupExecute, UnixFileMode.OtherExecute);

    /// <summary>Returns a permission for the group and other users when a mode gives it to both, else none.</summary>
    /// <param name="mode">The mode.</param>
    /// <param name="group">The permission for the group.</param>
    /// <param name="other">The same permission for other users.</param>
    /// <returns>Both permissions, or <see cref="UnixFileMode.None"/>.</returns>
    private static UnixFileMode Shared(UnixFileMode mode, UnixFileMode group, UnixFileMode other)
        => (mode & group) is not UnixFileMode.None && (mode & other) is not UnixFileMode.None ? group | other : UnixFileMode.None;

    /// <summary>Reads a file's access rules.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its access rules.</returns>
    [SupportedOSPlatform("windows")]
    private static FileSecurity ReadAccess(string path) => new FileInfo(path).GetAccessControl(AccessControlSections.Access);

    /// <summary>
    /// Returns the access rules a replacement of a file gets: the file's own (not inherited) rules, with the file's choice
    /// to inherit the folder's rules or not. None (the folder's, as a new file gets) for a file that does not exist, a file
    /// with only the folder's rules, and a file on a file system without access rules (a FAT drive, or a share such as
    /// <c>\\wsl.localhost</c>, where reading them fails with an <see cref="InvalidOperationException"/> or a
    /// <see cref="NotSupportedException"/>). Its user's only when they cannot be read otherwise, so that a replacement never
    /// opens the content to more users.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="read">Reads a file's access rules (<see cref="ReadAccess"/>, or a stand-in in tests).</param>
    /// <returns>The rules, or <see langword="null"/> for the folder's.</returns>
    [SupportedOSPlatform("windows")]
    internal static FileSecurity? AccessOf(string path, Func<string, FileSecurity> read)
    {
        if (!File.Exists(path))
            return null;

        FileSecurity replaced;
        try
        {
            replaced = read(path);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OwnerOnly();
        }

        var own = replaced.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier));
        if (!replaced.AreAccessRulesProtected && own.Count is 0)
            return null;

        var access = new FileSecurity();
        access.SetAccessRuleProtection(replaced.AreAccessRulesProtected, preserveInheritance: false);
        foreach (FileSystemAccessRule rule in own)
            access.AddAccessRule(rule);
        return access;
    }

    /// <summary>Returns access rules that let only this process's user in.</summary>
    /// <returns>The rules.</returns>
    [SupportedOSPlatform("windows")]
    private static FileSecurity OwnerOnly()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var access = new FileSecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return access;
    }
}
