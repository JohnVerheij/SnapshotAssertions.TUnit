using System;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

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
/// file, so that neither opens the content to anyone the replaced file did not. On Windows it gets the replaced file's own
/// access rules (a move would otherwise leave the folder's inherited rules) before anything is written to it. On Linux and
/// macOS it is created for its user only; before anything is written to it, it gets the replaced file's access list
/// (<see cref="UnixAccessLists"/>): an exact copy, or none for a file without one, so that entries the folder passes on to
/// a new file let no one in; and it gets the replaced file's mode before it replaces it. A replacement in another group
/// gets less where the group makes a difference (<see cref="ReplacementModeAsync"/>), and one whose access list cannot be
/// copied is its user's only (<see cref="CopyAccessOnLinuxAsync"/>). A file that does not exist yet, or that another
/// evaluation deletes before its access is read, gets the defaults of the folder and the process, as any new file does. For
/// a link, the replaced file is the file it leads to; the link itself becomes a file.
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

    /// <summary>The refusal for a file that changed while accept mode wrote it, with <c>{0}</c> for the file.</summary>
    private static readonly CompositeFormat ChangedMeanwhile = CompositeFormat.Parse("The file '{0}' changed while accept mode was writing it, as when an editor saves it: nothing was written. Build and run the tests again.");

    /// <summary>The mode a temporary file that replaces a file is created with: its user's only. On Linux an access list that
    /// it then gets sets the mode too.</summary>
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Writes a file atomically, keeping who can read it.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    internal static Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => ReplaceAsync(path, bytes, keepAccess: true, replacing: null, created: null, MoveOver, cancellationToken);

    /// <summary>Writes a file atomically, keeping who can read it, only when it still holds the bytes it was read with: a
    /// file that changed meanwhile (an editor saved it) is not overwritten.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="replacing">The bytes the file was read with.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    /// <exception cref="IOException">The file changed since it was read.</exception>
    internal static Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, byte[] replacing, CancellationToken cancellationToken)
        => ReplaceAsync(path, bytes, keepAccess: true, replacing, created: null, MoveOver, cancellationToken);

    /// <summary>Writes a file atomically with the access of a new file in its folder, whatever the file it replaces had:
    /// for the files in the private lock folder, which take the folder's access.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    internal static Task WriteNewAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => ReplaceAsync(path, bytes, keepAccess: false, replacing: null, created: null, MoveOver, cancellationToken);

    /// <summary>Writes a file atomically.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="keepAccess">Whether the file keeps the access of the file it replaces, or gets that of a new file.</param>
    /// <param name="replacing">The bytes the file was read with, which it must still hold just before it is replaced, or
    /// <see langword="null"/> to replace it whatever it holds. A change in the instant between that check and the replace
    /// is not seen.</param>
    /// <param name="created">Called with the temporary file's path once it has its access and before its content is
    /// written; for tests.</param>
    /// <param name="move">Moves the temporary file over the file: <see cref="MoveOver"/>, or a stand-in in tests, such as
    /// one that fails at first.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    /// <exception cref="IOException">The file changed since it was read.</exception>
    internal static async Task ReplaceAsync(string path, ReadOnlyMemory<byte> bytes, bool keepAccess, byte[]? replacing, Func<string, Task>? created, Action<string, string> move, CancellationToken cancellationToken)
    {
        var tempPath = Path.Join(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            if (OperatingSystem.IsWindows())
                await CreateOnWindowsAsync(tempPath, bytes, keepAccess ? AccessOf(path, ReadAccess) : null, created, cancellationToken).ConfigureAwait(false);
            else
                await CreateOnUnixAsync(tempPath, path, bytes, keepAccess ? AccessOnUnix(path) : null, created, cancellationToken).ConfigureAwait(false);

            var changed = false;
            await SnapshotEvaluator.RetryTransientAsync(
                async () =>
                {
                    // Checked before each attempt: an editor can save the file while another process blocks the move.
                    changed = replacing is not null && !await HoldsAsync(path, replacing, cancellationToken).ConfigureAwait(false);
                    if (!changed)
                        move(tempPath, path);
                },
                path,
                cancellationToken).ConfigureAwait(false);
            if (changed)
                throw new IOException(string.Format(CultureInfo.InvariantCulture, ChangedMeanwhile, MessageText.EscapeLineBreaks(path)));
        }
        finally
        {
            // On success the temporary file was moved away; on a failed or canceled write or move this removes it.
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    /// <summary>Moves a file over another one.</summary>
    /// <param name="source">The file to move.</param>
    /// <param name="target">The file it replaces, or the path of a new one.</param>
    private static void MoveOver(string source, string target) => File.Move(source, target, overwrite: true);

    /// <summary>Returns whether a file holds the given bytes. The read shares the file with every other use, so that it
    /// neither fails on a file that an editor has open nor makes the editor's save fail.</summary>
    /// <param name="path">The file.</param>
    /// <param name="bytes">The bytes.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns><see langword="true"/> when it holds exactly these bytes.</returns>
    private static async Task<bool> HoldsAsync(string path, byte[] bytes, CancellationToken cancellationToken)
        => (await BaselineReader.ReadAllBytesSharedAsync(path, cancellationToken).ConfigureAwait(false)).AsSpan().SequenceEqual(bytes);

    /// <summary>
    /// Creates a temporary file with its bytes on Linux or macOS. When it replaces a file, it is created for its user
    /// only, gets the replaced file's access list while it is still empty (<see cref="CopyAccessAsync"/>), and its final
    /// mode once it is written. Both are set through its own handle (<c>fchmod</c> for the mode), so that a link that
    /// another user puts in its place cannot turn the change onto another file.
    /// </summary>
    /// <param name="tempPath">The temporary file.</param>
    /// <param name="path">The file it replaces.</param>
    /// <param name="bytes">Its bytes.</param>
    /// <param name="replaced">The replaced file's access, or <see langword="null"/> for that of a new file.</param>
    /// <param name="created">Called once it is created, before its content is written; for tests.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is written.</returns>
    [UnsupportedOSPlatform("windows")]
    private static async Task CreateOnUnixAsync(string tempPath, string path, ReadOnlyMemory<byte> bytes, UnixAccess? replaced, Func<string, Task>? created, CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (replaced is not null)
            options.UnixCreateMode = PrivateFile;
        var stream = new FileStream(tempPath, options);
        await using (stream.ConfigureAwait(false))
        {
            UnixFileMode? mode = replaced is { } kept ? await CopyAccessAsync(path, tempPath, stream.SafeFileHandle, kept, cancellationToken).ConfigureAwait(false) : null;
            if (created is not null)
                await created(tempPath).ConfigureAwait(false);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (mode is { } final)
                File.SetUnixFileMode(stream.SafeFileHandle, final);
        }
    }

    /// <summary>Gives an empty temporary file the access list of the file it replaces, and returns the mode to give it once
    /// it is written.</summary>
    /// <param name="path">The replaced file.</param>
    /// <param name="tempPath">The temporary file.</param>
    /// <param name="temporary">The temporary file, open.</param>
    /// <param name="replaced">The replaced file's access.</param>
    /// <param name="cancellationToken">A token to cancel the read of the groups.</param>
    /// <returns>The replacement's mode.</returns>
    /// <exception cref="IOException">The access list cannot be read or set (macOS).</exception>
    [UnsupportedOSPlatform("windows")]
    private static Task<UnixFileMode> CopyAccessAsync(string path, string tempPath, SafeFileHandle temporary, UnixAccess replaced, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux())
            return CopyAccessOnLinuxAsync(path, tempPath, temporary, replaced, cancellationToken);

        if (OperatingSystem.IsMacOS())
            UnixAccessLists.CopyOnMac(path, temporary);
        return ReplacementModeAsync(path, tempPath, replaced.Mode, cancellationToken);
    }

    /// <summary>
    /// The access of a replacement on Linux. An access list there goes with the file's group: the mode's permissions for the
    /// group are then the most that the list gives to anyone but the owner, not what the group itself has. So a replacement
    /// in another group does not get the list, and is its user's only. So is one whose list cannot be read or set, as in a
    /// container whose user namespace has no number for a user in the list: a failing test still gets its actual file, and
    /// no one gains access. That mode also shuts out every entry of a list that could not be removed.
    /// </summary>
    /// <param name="path">The replaced file.</param>
    /// <param name="tempPath">The temporary file.</param>
    /// <param name="temporary">The temporary file, open.</param>
    /// <param name="replaced">The replaced file's access.</param>
    /// <param name="cancellationToken">A token to cancel the read of the groups.</param>
    /// <returns>The replacement's mode.</returns>
    [SupportedOSPlatform("linux")]
    internal static async Task<UnixFileMode> CopyAccessOnLinuxAsync(string path, string tempPath, SafeFileHandle temporary, UnixAccess replaced, CancellationToken cancellationToken)
    {
        if (replaced is { ListRead: true, List: { } list }
            && await InOneGroupAsync(path, tempPath, cancellationToken).ConfigureAwait(false)
            && UnixAccessLists.TryWriteOnLinux(temporary, list))
        {
            return replaced.Mode;
        }

        var removed = UnixAccessLists.TryWriteOnLinux(temporary, list: null);
        return removed && replaced is { ListRead: true, List: null }
            ? await ReplacementModeAsync(path, tempPath, replaced.Mode, cancellationToken).ConfigureAwait(false)
            : replaced.Mode & ~(GroupBits | OtherBits);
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

    /// <summary>The access of a file on Linux or macOS.</summary>
    /// <param name="Mode">Its permissions (<see cref="PermissionBits"/>).</param>
    /// <param name="ListRead">Whether its access list could be read; <see langword="true"/> on macOS, where
    /// <see cref="UnixAccessLists.CopyOnMac"/> reads it.</param>
    /// <param name="List">Its access list on Linux, or <see langword="null"/> without one.</param>
    internal readonly record struct UnixAccess(UnixFileMode Mode, bool ListRead, byte[]? List);

    /// <summary>Returns the access of a file on Linux or macOS, or <see langword="null"/> when it does not exist. The list is
    /// read first: when another evaluation deletes the file between the two reads, there is no file whose access to keep.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its access.</returns>
    [UnsupportedOSPlatform("windows")]
    private static UnixAccess? AccessOnUnix(string path)
    {
        byte[]? list = null;
        var read = !OperatingSystem.IsLinux() || UnixAccessLists.TryReadOnLinux(path, out list);
        return ModeOf(path) is { } mode ? new UnixAccess(mode, read, list) : null;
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

    /// <summary>Returns the mode of the replacement of a file without an access list: the replaced file's, or a narrower one
    /// (<see cref="NarrowedMode"/>) when the replacement belongs to another group. The groups are read only when the two
    /// differ.</summary>
    /// <param name="path">The replaced file.</param>
    /// <param name="tempPath">The replacement.</param>
    /// <param name="mode">The replaced file's permissions.</param>
    /// <param name="cancellationToken">A token to cancel the read of the groups.</param>
    /// <returns>The replacement's mode.</returns>
    [UnsupportedOSPlatform("windows")]
    private static async Task<UnixFileMode> ReplacementModeAsync(string path, string tempPath, UnixFileMode mode, CancellationToken cancellationToken)
    {
        var narrowed = NarrowedMode(mode);
        return narrowed == mode || await InOneGroupAsync(path, tempPath, cancellationToken).ConfigureAwait(false) ? mode : narrowed;
    }

    /// <summary>Returns whether a file, or the file a link leads to, belongs to the same group as its replacement. Not when
    /// that cannot be told: the file was deleted meanwhile, or this process may not open it.</summary>
    /// <param name="path">The replaced file.</param>
    /// <param name="tempPath">The replacement.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns><see langword="true"/> when both belong to one group.</returns>
    [UnsupportedOSPlatform("windows")]
    internal static async Task<bool> InOneGroupAsync(string path, string tempPath, CancellationToken cancellationToken)
    {
        try
        {
            var entries = await ExclusiveFileGate.ReadEntriesAsync([TargetOf(path), tempPath], cancellationToken).ConfigureAwait(false);
            return entries[0].Gid == entries[1].Gid;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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

    /// <summary>Returns the file that a link leads to in the end, or the file itself when it is not a link.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The path of the file whose access counts.</returns>
    private static string TargetOf(string path) => File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;

    /// <summary>Reads the access rules of a file, or of the file a link leads to.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its access rules.</returns>
    [SupportedOSPlatform("windows")]
    private static FileSecurity ReadAccess(string path) => new FileInfo(TargetOf(path)).GetAccessControl(AccessControlSections.Access);

    /// <summary>
    /// Returns the access rules a replacement of a file gets: the file's own (not inherited) rules, with the file's choice
    /// to inherit the folder's rules or not. None (the folder's, as a new file gets) for a file that does not exist, a file
    /// with only the folder's rules, and a file on a file system without access rules (a FAT drive, or a share such as
    /// <c>\\wsl.localhost</c>, where reading them fails with an <see cref="InvalidOperationException"/> or a
    /// <see cref="NotSupportedException"/>). Its user's only when they cannot be read otherwise, so that a replacement never
    /// opens the content to more users; but the folder's when the file is gone by then (another evaluation deleted it).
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
            return File.Exists(path) ? OwnerOnly() : null;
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
