using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SnapshotAssertions;

/// <summary>
/// The access of a file on Linux or macOS that accept mode replaces, as it was read. The system gives the parts in separate
/// reads, so that parts of two moments can come together: an old mode with a new access list lets in someone whom neither
/// moment did. So a replacement gets it only when it was read twice with the same result (<see cref="AtomicWrite"/> does
/// that): each part was then the same all the time between the end of the first read and the start of the second. Only a
/// part that changes and changes back in between is not seen.
/// </summary>
/// <param name="Mode">The permissions, without the set-user-ID, set-group-ID and sticky bits, which a replacement does not
/// take over.</param>
/// <param name="ListRead">Whether the access list could be read.</param>
/// <param name="List">The access list as text (<see cref="UnixAccessLists"/>), or <see langword="null"/> without one.</param>
/// <param name="Group">The ID of the file's group, or <see langword="null"/> when it makes no difference (there is no
/// list, and the group has the permissions of other users) or is not known (<see cref="KnownGroupAsync"/>, or this process may
/// not open the file).</param>
[UnsupportedOSPlatform("windows")]
internal readonly record struct UnixReplacementAccess(UnixFileMode Mode, bool ListRead, string? List, int? Group)
{
    /// <summary>The permissions of a mode for the file's group.</summary>
    private const UnixFileMode GroupBits = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;

    /// <summary>The permissions of a mode for other users.</summary>
    private const UnixFileMode OtherBits = UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>The permissions of a mode for the owner.</summary>
    private const UnixFileMode OwnerBits = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>The mode of a file that only its user can read and write.</summary>
    internal const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>The group that stands for every group without a number in the user namespace of a container.</summary>
    private const int GroupWithoutNumber = 65534;

    /// <summary>Reads the access of a file, or of the file a link leads to.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">A token to cancel the read of the group.</param>
    /// <returns>Its access, or <see langword="null"/> when it does not exist.</returns>
    /// <exception cref="IOException">The access list cannot be read (macOS).</exception>
    internal static async Task<UnixReplacementAccess?> OfAsync(string path, CancellationToken cancellationToken)
    {
        var listRead = UnixAccessLists.TryRead(path, out var list);
        if (ModeOf(path) is not { } mode)
            return null;

        var groupCounts = list is not null || NarrowedMode(mode) != mode;
        return new UnixReplacementAccess(mode, listRead, list, groupCounts ? await GroupOfAsync(path, followLink: true, cancellationToken).ConfigureAwait(false) : null);
    }

    /// <summary>
    /// Gives this access to a written temporary file that only its user can open, through the file's own handle
    /// (<c>fchmod</c> for the mode), so that a link that another user puts in its place cannot turn the change onto
    /// another file. A replacement in another group gets less where the group makes a difference
    /// (<see cref="NarrowedMode"/>).
    /// </summary>
    /// <param name="path">The replaced file.</param>
    /// <param name="temporaryPath">The temporary file.</param>
    /// <param name="temporary">The temporary file, open.</param>
    /// <param name="cancellationToken">A token to cancel the read of the group.</param>
    /// <returns><see langword="false"/> when the replaced file has another access list by now (macOS).</returns>
    /// <exception cref="IOException">The access list cannot be read or set (macOS).</exception>
    internal async Task<bool> TryGiveAsync(string path, string temporaryPath, SafeFileHandle temporary, CancellationToken cancellationToken)
    {
        var inOneGroup = Group is { } group && group == await GroupOfAsync(temporaryPath, followLink: false, cancellationToken).ConfigureAwait(false);
        var mode = inOneGroup ? Mode : NarrowedMode(Mode);
        if (OperatingSystem.IsLinux())
            mode = GiveListOnLinux(temporary, inOneGroup) ? mode : mode & OwnerBits;
        if (OperatingSystem.IsMacOS() && !UnixAccessLists.TryCopyOnMac(path, temporary, List))
            return false;
        File.SetUnixFileMode(temporary, mode);
        return true;
    }

    /// <summary>Makes a temporary file that got the access of another file its user's only again, so that its user can delete it:
    /// a list can deny that (macOS). The mode goes first, so that no one gets in whom an entry of the list kept out.</summary>
    /// <param name="path">The replaced file, for the message of a failure.</param>
    /// <param name="temporary">The temporary file, open.</param>
    /// <exception cref="IOException">The access list cannot be removed (macOS).</exception>
    internal static void TakeBack(string path, SafeFileHandle temporary)
    {
        File.SetUnixFileMode(temporary, OwnerOnly);
        if (OperatingSystem.IsMacOS())
            UnixAccessLists.RemoveOnMac(path, temporary);
    }

    /// <summary>
    /// Gives the access list to a temporary file on Linux, or removes the entries that the folder passed on when there is
    /// none. A list goes with the file's group: the mode's permissions for the group are then the most that the list gives to
    /// anyone but the owner, not what the group itself has. So a replacement in another group does not get the list.
    /// </summary>
    /// <param name="temporary">The temporary file, open.</param>
    /// <param name="inOneGroup">Whether it belongs to the replaced file's group.</param>
    /// <returns><see langword="false"/> when the replacement must be its user's only: it does not have the list of the
    /// replaced file, or that is not known. A list cannot be set in a container whose user namespace has no number for a user
    /// in it: a failing test still gets its actual file, and no one gains access. The mode for its user only also shuts out
    /// an entry that could not be removed.</returns>
    [SupportedOSPlatform("linux")]
    internal bool GiveListOnLinux(SafeFileHandle temporary, bool inOneGroup)
        => (List is not null && inOneGroup && UnixAccessLists.TryWriteOnLinux(temporary, List))
            || (UnixAccessLists.TryWriteOnLinux(temporary, list: null) && ListRead && List is null);

    /// <summary>Returns the mode a replacement in another group gets: the members of the replaced file's group become
    /// other users, and the members of the replacement's group never had the old group's permissions, so both groups and
    /// other users get only what the old group and other users both had. Nobody gains access; some may lose it.</summary>
    /// <param name="mode">The replaced file's permissions.</param>
    /// <returns>The narrowed permissions; <paramref name="mode"/> itself when its group and other users have the same
    /// permissions.</returns>
    internal static UnixFileMode NarrowedMode(UnixFileMode mode)
        => (mode & OwnerBits)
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

    /// <summary>Returns a file's permissions, or <see langword="null"/> when it does not exist.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its permissions.</returns>
    private static UnixFileMode? ModeOf(string path)
    {
        try
        {
            return File.GetUnixFileMode(path) & (OwnerBits | GroupBits | OtherBits);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Returns the group of a file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="followLink">Whether a link gives the group of the file it leads to, rather than its own.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The group's ID, or <see langword="null"/> when it is not known: the file was deleted meanwhile, this process
    /// may not open it, or it has no number here (<see cref="KnownGroupAsync"/>).</returns>
    internal static async Task<int?> GroupOfAsync(string path, bool followLink, CancellationToken cancellationToken)
    {
        try
        {
            var group = (await ExclusiveFileGate.ReadEntriesAsync([followLink ? AtomicFile.TargetOf(path) : path], cancellationToken).ConfigureAwait(false))[0].Gid;
            return await KnownGroupAsync(group, "/proc/self/gid_map", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Returns the ID of a group, unless it can stand for every group without a number
    /// (<see cref="GroupWithoutNumber"/>): two files that have it can then belong to different groups. It is a group like the
    /// others when the user namespace of this process has a number for every group, as the one that a system starts with, and
    /// a container without a namespace of its own.</summary>
    /// <param name="group">The ID that the system gives.</param>
    /// <param name="mapPath">The file with the groups that have a number (<c>/proc/self/gid_map</c>; macOS has none).</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The ID, or <see langword="null"/> when it can stand for several groups.</returns>
    /// <exception cref="IOException">The file cannot be read.</exception>
    internal static async Task<int?> KnownGroupAsync(int group, string mapPath, CancellationToken cancellationToken)
    {
        if (group is not GroupWithoutNumber)
            return group;

        var map = await File.ReadAllTextAsync(mapPath, cancellationToken).ConfigureAwait(false);
        return map.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries) is ["0", "0", "4294967295"] ? group : null;
    }
}
