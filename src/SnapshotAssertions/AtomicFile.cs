using System;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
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
/// The new file keeps who can read and write the file it replaces, and the temporary file lets no one in whom that file
/// did not let in when its access was last copied. On Windows it gets the replaced file's access rules
/// (<see cref="WindowsReplacementAccess"/>; a move would otherwise leave the folder's inherited rules) before anything
/// is written to it. On Linux and macOS it is created for its user only; before anything is written to it, it gets the
/// replaced file's access list (<see cref="UnixAccessLists"/>), or none for a file without one, so that entries the
/// folder passes on to a new file let no one in; and it gets the replaced file's mode before it replaces it. On Linux
/// the list is closed until then (<see cref="UnixAccessLists.ClosedOnLinux"/>). On macOS an entry that the folder passes
/// on holds from the creation until the list is replaced: whom it lets in could open the file in that instant, and keep
/// it open. A replacement in another group gets less where the group makes a difference
/// (<see cref="ReplacementModeAsync"/>), and one whose access list cannot be copied is its user's only
/// (<see cref="CopyAccessOnLinuxAsync"/>). The access is copied again just before each attempt to replace the file, so
/// that a change of it meanwhile is kept; only a change during that copy, or between it and the replace, is not. A file
/// that does not exist yet, or that another evaluation deletes before its access is read, gets the defaults of the folder
/// and the process, as any new file does; one that is deleted later gets the access that was read. For a link, the
/// replaced file is the file it leads to; the link itself becomes a file.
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

    /// <summary>How often the access of a file is read at most until two reads agree. Two or three times is enough when it
    /// changes once meanwhile; a file whose access is another one each time is not replaced. Just before the replacement
    /// that is a failure like any other there, so it is tried again (<see cref="MoveIntoPlaceAsync"/>).</summary>
    internal const int MaxAccessRounds = 100;

    /// <summary>The mode a temporary file that replaces a file has until it is written: its user's only.</summary>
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
    /// <see langword="null"/> to replace it whatever it holds. A change of the file or its access in the instant between that
    /// check and the replace is not seen.</param>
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
                await ReplaceOnWindowsAsync(path, tempPath, bytes, keepAccess, replacing, created, move, cancellationToken).ConfigureAwait(false);
            else
                await ReplaceOnUnixAsync(path, tempPath, bytes, keepAccess, replacing, created, move, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // On success the temporary file was moved away; on a failed or canceled write or move this removes it.
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    /// <summary>Moves a written temporary file over the file it replaces, trying again while another process blocks that. The
    /// access is copied and the file checked before each attempt: both can change while the move is blocked.</summary>
    /// <param name="path">The file.</param>
    /// <param name="tempPath">The temporary file.</param>
    /// <param name="replacing">The bytes the file must still hold, or <see langword="null"/>.</param>
    /// <param name="copyAccess">Gives the temporary file the access that the file has now.</param>
    /// <param name="move">Moves the temporary file over the file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    /// <exception cref="IOException">The file changed since it was read.</exception>
    private static async Task MoveIntoPlaceAsync(string path, string tempPath, byte[]? replacing, Func<Task> copyAccess, Action<string, string> move, CancellationToken cancellationToken)
    {
        var changed = false;
        await SnapshotEvaluator.RetryTransientAsync(
            async () =>
            {
                await copyAccess().ConfigureAwait(false);
                changed = replacing is not null && !await HoldsAsync(path, replacing, cancellationToken).ConfigureAwait(false);
                if (!changed)
                    move(tempPath, path);
            },
            path,
            cancellationToken).ConfigureAwait(false);
        if (changed)
            throw Changed(path);
    }

    /// <summary>Returns the exception for a file that changed while accept mode was writing it.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The exception.</returns>
    private static IOException Changed(string path)
        => new(string.Format(CultureInfo.InvariantCulture, ChangedMeanwhile, MessageText.EscapeLineBreaks(path)));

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
    /// Writes a file atomically on Linux or macOS. The temporary file of a file that exists is created for its user only, gets
    /// that file's access list while it is still empty (<see cref="CopyAccessAsync"/>), and its access again, now with its
    /// mode, once it is written. Both are set through its own handle (<c>fchmod</c> for the mode), so that a link that
    /// another user puts in its place cannot turn the change onto another file.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="tempPath">The temporary file.</param>
    /// <param name="bytes">Its bytes.</param>
    /// <param name="keepAccess">Whether the file keeps its access, or gets that of a new file.</param>
    /// <param name="replacing">The bytes the file must still hold, or <see langword="null"/>.</param>
    /// <param name="created">Called once the temporary file is created, before its content is written; for tests.</param>
    /// <param name="move">Moves the temporary file over the file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    [UnsupportedOSPlatform("windows")]
    private static async Task ReplaceOnUnixAsync(string path, string tempPath, ReadOnlyMemory<byte> bytes, bool keepAccess, byte[]? replacing, Func<string, Task>? created, Action<string, string> move, CancellationToken cancellationToken)
    {
        var replaced = keepAccess ? AccessOnUnix(path, cancellationToken) : null;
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
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            await MoveIntoPlaceAsync(path, tempPath, replacing, CopyAccessAgainAsync, move, cancellationToken).ConfigureAwait(false);

            // Closed to everyone else first, so that a list that is removed does not leave its mask as the group's permissions.
            async Task CopyAccessAgainAsync()
            {
                if (mode is null)
                    return;

                File.SetUnixFileMode(stream.SafeFileHandle, PrivateFile);
                if (AccessOnUnix(path, cancellationToken) is { } now)
                    mode = await CopyAccessAsync(path, tempPath, stream.SafeFileHandle, now, cancellationToken).ConfigureAwait(false);
                File.SetUnixFileMode(stream.SafeFileHandle, mode.Value);
            }
        }
    }

    /// <summary>Gives a temporary file that only its user can open the access list of the file it replaces, and returns the
    /// mode to give it once it is written.</summary>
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

        return OperatingSystem.IsMacOS()
            ? CopyAccessOnMacAsync(path, tempPath, temporary, replaced.Mode, cancellationToken)
            : ReplacementModeAsync(path, tempPath, replaced.Mode, cancellationToken);
    }

    /// <summary>The access of a replacement on macOS, whose access list does not depend on the mode.</summary>
    /// <param name="path">The replaced file.</param>
    /// <param name="tempPath">The temporary file.</param>
    /// <param name="temporary">The temporary file, open.</param>
    /// <param name="mode">The replaced file's mode.</param>
    /// <param name="cancellationToken">A token to cancel the copy and the read of the groups.</param>
    /// <returns>The replacement's mode.</returns>
    /// <exception cref="IOException">The access list cannot be read or set, or the mode keeps changing.</exception>
    [SupportedOSPlatform("macos")]
    private static Task<UnixFileMode> CopyAccessOnMacAsync(string path, string tempPath, SafeFileHandle temporary, UnixFileMode mode, CancellationToken cancellationToken)
        => ReplacementModeAsync(
            path,
            tempPath,
            ModeAroundCopy(path, mode, () => UnixAccessLists.CopyOnMac(path, temporary), () => ModeOf(path), cancellationToken),
            cancellationToken);

    /// <summary>Copies a file's access list, again as long as the file's mode is another one after it than before: a mode with
    /// the list of another moment could let in someone whom neither moment did, such as an old mode without the entry that
    /// kept a user out. Only a mode that changes and changes back during one copy is not seen.</summary>
    /// <param name="path">The file.</param>
    /// <param name="mode">Its mode before the first copy.</param>
    /// <param name="copyList">Copies the list.</param>
    /// <param name="readMode">Reads the mode, or <see langword="null"/> when the file does not exist.</param>
    /// <param name="cancellationToken">A token to cancel the copy.</param>
    /// <returns>The mode that goes with the list. When the file is deleted meanwhile, the list that was copied can be none for
    /// that reason: the mode is then the owner's part only.</returns>
    /// <exception cref="IOException">The mode is another one after each copy (<see cref="MaxAccessRounds"/>).</exception>
    internal static UnixFileMode ModeAroundCopy(string path, UnixFileMode mode, Action copyList, Func<UnixFileMode?> readMode, CancellationToken cancellationToken)
    {
        for (var round = 0; round < MaxAccessRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            copyList();
            if (readMode() is not { } after)
                return mode & ~(GroupBits | OtherBits);

            if (after == mode)
                return mode;

            mode = after;
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw Changed(path);
    }

    /// <summary>
    /// The access of a replacement on Linux. A list sets the mode too, so it is set closed
    /// (<see cref="UnixAccessLists.ClosedOnLinux"/>): opened for an instant, it could let in someone who then keeps the
    /// file open and reads what is written to it. The mode that this returns opens it. An access list goes with the
    /// file's group: the mode's permissions for the group are then the most that the list gives to anyone but the owner,
    /// not what the group itself has. So a replacement in another group does not get the list, and is its user's only.
    /// So is one whose list cannot be read or set, as in a container whose user namespace has no number for a user in
    /// the list: a failing test still gets its actual file, and no one gains access. That mode also shuts out every
    /// entry of a list that could not be removed.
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
            && await InOneGroupAsync(path, tempPath, replaced.Mode, cancellationToken).ConfigureAwait(false)
            && UnixAccessLists.TryWriteOnLinux(temporary, UnixAccessLists.ClosedOnLinux(list)))
        {
            return replaced.Mode;
        }

        var removed = UnixAccessLists.TryWriteOnLinux(temporary, list: null);
        return removed && replaced is { ListRead: true, List: null }
            ? await ReplacementModeAsync(path, tempPath, replaced.Mode, cancellationToken).ConfigureAwait(false)
            : replaced.Mode & ~(GroupBits | OtherBits);
    }

    /// <summary>Writes a file atomically on Windows. The temporary file gets its access rules while it is still empty, and
    /// again before each attempt to replace the file when that file's rules changed meanwhile.</summary>
    /// <param name="path">The file.</param>
    /// <param name="tempPath">The temporary file.</param>
    /// <param name="bytes">Its bytes.</param>
    /// <param name="keepAccess">Whether the file keeps its access rules, or gets those of a new file.</param>
    /// <param name="replacing">The bytes the file must still hold, or <see langword="null"/>.</param>
    /// <param name="created">Called once the temporary file has its rules, before its content is written; for tests.</param>
    /// <param name="move">Moves the temporary file over the file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    [SupportedOSPlatform("windows")]
    private static async Task ReplaceOnWindowsAsync(string path, string tempPath, ReadOnlyMemory<byte> bytes, bool keepAccess, byte[]? replacing, Func<string, Task>? created, Action<string, string> move, CancellationToken cancellationToken)
    {
        var access = keepAccess ? new WindowsReplacementAccess(path, tempPath) : null;
        var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            access?.Give();
            if (created is not null)
                await created(tempPath).ConfigureAwait(false);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        await MoveIntoPlaceAsync(path, tempPath, replacing, CopyAccessAgainAsync, move, cancellationToken).ConfigureAwait(false);

        Task CopyAccessAgainAsync()
        {
            access?.Give();
            return Task.CompletedTask;
        }
    }

    /// <summary>The access of a file on Linux or macOS.</summary>
    /// <param name="Mode">Its permissions (<see cref="PermissionBits"/>).</param>
    /// <param name="ListRead">Whether its access list could be read; <see langword="true"/> on macOS, where
    /// <see cref="UnixAccessLists.CopyOnMac"/> reads it.</param>
    /// <param name="List">Its access list on Linux, or <see langword="null"/> without one.</param>
    internal readonly record struct UnixAccess(UnixFileMode Mode, bool ListRead, byte[]? List);

    /// <summary>Returns the access of a file on Linux or macOS, or <see langword="null"/> when it does not exist.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>Its access.</returns>
    /// <exception cref="IOException">The access keeps changing.</exception>
    [UnsupportedOSPlatform("windows")]
    private static UnixAccess? AccessOnUnix(string path, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux())
            return AccessOnLinux(path, cancellationToken);

        return ModeOf(path) is { } mode ? new UnixAccess(mode, ListRead: true, List: null) : null;
    }

    /// <summary>Returns the access of a file on Linux, or <see langword="null"/> when it does not exist.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>Its access.</returns>
    /// <exception cref="IOException">The access keeps changing.</exception>
    [SupportedOSPlatform("linux")]
    private static UnixAccess? AccessOnLinux(string path, CancellationToken cancellationToken)
        => ListAndMode(path, () => (UnixAccessLists.TryReadOnLinux(path, out var list), list), () => ModeOf(path), cancellationToken);

    /// <summary>
    /// Returns a file's access list and mode as they were at one moment, or <see langword="null"/> when the file does not
    /// exist. The system gives them in two reads, and a mode from another moment would open an entry that the list keeps
    /// closed. So the mode of a file with a list comes from the list itself, which has it
    /// (<see cref="UnixAccessLists.ModeOnLinux"/>). Without a list, the mode could be that of a list that came and went
    /// meanwhile, which gives the group more than it has: both are read until two rounds in a row are the same. Only a
    /// list that comes and goes between the two reads of both rounds is not seen. Linux has no read that gives both, and
    /// no one can do that but the file's owner and root, who can give the group that access anyway.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="readList">Reads the list: whether that succeeded, and the list or <see langword="null"/> for none.</param>
    /// <param name="readMode">Reads the mode, or <see langword="null"/> when the file does not exist.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The access. Bytes that are no list count as a list that cannot be read.</returns>
    /// <exception cref="IOException">The access is another one in each round (<see cref="MaxAccessRounds"/>).</exception>
    [SupportedOSPlatform("linux")]
    internal static UnixAccess? ListAndMode(string path, Func<(bool Read, byte[]? List)> readList, Func<UnixFileMode?> readMode, CancellationToken cancellationToken)
    {
        UnixAccess? before = null;
        for (var round = 0; round < MaxAccessRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (read, list) = readList();
            if (list is not null && UnixAccessLists.ModeOnLinux(list) is { } listed)
                return new UnixAccess(listed, ListRead: true, list);

            if (readMode() is not { } mode)
                return null;

            var now = new UnixAccess(mode, ListRead: read && list is null, List: null);
            if (now == before)
                return now;

            before = now;
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw Changed(path);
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
        return narrowed == mode || await InOneGroupAsync(path, tempPath, mode, cancellationToken).ConfigureAwait(false) ? mode : narrowed;
    }

    /// <summary>Returns whether a file, or the file a link leads to, belongs to the same group as its replacement. Not when
    /// that cannot be told: the file was deleted meanwhile, or this process may not open it. Nor when its mode, which the
    /// system gives together with its group, is another one than was read before: the permissions of that mode could be
    /// those of another group.</summary>
    /// <param name="path">The replaced file.</param>
    /// <param name="tempPath">The replacement.</param>
    /// <param name="mode">The replaced file's permissions, as read before.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns><see langword="true"/> when both belong to one group.</returns>
    [UnsupportedOSPlatform("windows")]
    internal static async Task<bool> InOneGroupAsync(string path, string tempPath, UnixFileMode mode, CancellationToken cancellationToken)
    {
        try
        {
            var entries = await ExclusiveFileGate.ReadEntriesAsync([TargetOf(path), tempPath], cancellationToken).ConfigureAwait(false);
            return entries[0].Gid == entries[1].Gid && (entries[0].Mode & PermissionBits) == mode;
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
    internal static string TargetOf(string path) => File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
}
