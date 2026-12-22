using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SnapshotAssertions;

/// <summary>
/// Runs a read-compare-write of one file while no other such run on that file holds it: a gate per file in this
/// process, then a lock file per file, opened without sharing, for the other test processes (such as the run of
/// another target framework). Shared by the document-block and the inline-snapshot writers.
/// </summary>
internal static class ExclusiveFileGate
{
    /// <summary>The attempts to open the lock file, 20 milliseconds apart: about 30 seconds, enough for another process to
    /// finish its own comparison and write of the file.</summary>
    private const int LockAttempts = 1500;

    /// <summary>The prefix of a lock file's name. One lock file per file for every writer, so that a document block and
    /// an inline snapshot written into one file by two processes wait for each other; the prefix is the one document
    /// blocks used before inline snapshots.</summary>
    private const string LockPrefix = "document-";

    /// <summary>The mode of the lock folder: its user may read, write and enter it, no one else.</summary>
    private const UnixFileMode UserOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>The most links a path may pass through, as on Linux.</summary>
    private const int MaxLinks = 40;

    /// <summary>The file in which Linux shows a process's user IDs.</summary>
    private const string ProcessStatusFile = "/proc/self/status";

    /// <summary>The modes that let others than its owner write in a folder.</summary>
    private const UnixFileMode WritableByOthers = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;

    /// <summary>One gate per file (full path, case-insensitive), so that runs on a file within a process wait here
    /// rather than on its lock file.</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Lets one caller at a time resolve the lock folder (<see cref="LockFolderAsync"/>).</summary>
    private static readonly SemaphoreSlim ResolveGate = new(1, 1);

    /// <summary>The lock folder of this process, once resolved. A failure (the user's name cannot be read, or the wait is
    /// canceled) is not kept, so the next evaluation tries again.</summary>
    private static string? s_lockFolder;

    /// <summary>
    /// Runs <paramref name="action"/> while it holds the file's gate in this process and its lock file. The lock file
    /// stays, for the next run: removing it after use would let two processes on a system with advisory locks hold the
    /// lock at once.
    /// </summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="fullPath">The full path of the file.</param>
    /// <param name="action">The read-compare-write, called with the path to read and write the file at: the one the lock is
    /// for (<see cref="LockKey"/>), so that a link in <paramref name="fullPath"/> that leads elsewhere by then does not turn
    /// the write onto a file that another run holds.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <returns>The result of <paramref name="action"/>.</returns>
    /// <exception cref="IOException">Another process held the lock file for the whole wait, or the lock folder fails a
    /// check of <see cref="EnsureLockFolderAsync"/>.</exception>
    /// <exception cref="UnauthorizedAccessException">The lock folder cannot be written, or the lock file cannot be
    /// opened.</exception>
    internal static async Task<T> RunAsync<T>(string fullPath, Func<string, Task<T>> action, CancellationToken cancellationToken)
    {
        var key = LockKey(fullPath);
        var gate = Gates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        SafeFileHandle? lockHandle = null;
        SafeFileHandle? folderPin = null;
        try
        {
            var folder = await LockFolderAsync(cancellationToken).ConfigureAwait(false);
            await EnsureLockFolderAsync(folder, cancellationToken).ConfigureAwait(false);
            if (OperatingSystem.IsWindows())
            {
                // Pins the checked folder for the write: while the handle is open, neither it nor a folder above it can
                // be renamed or replaced. Checked again once pinned, so that the folder written in is the one checked.
                folderPin = WindowsLockFolder.Pin(folder);
                await EnsureLockFolderAsync(folder, cancellationToken).ConfigureAwait(false);
            }

            var lockPath = LockFilePath(folder, key);
            ExceptionDispatchInfo? denied = null;
            await SnapshotEvaluator.RetryTransientAsync(
                () =>
                {
                    // Another holder shows as an IOException, which passes by waiting; a refused access does not, so it
                    // ends the wait at once instead of after the whole wait.
                    try
                    {
                        lockHandle = File.OpenHandle(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    }
                    catch (UnauthorizedAccessException exception)
                    {
                        denied = ExceptionDispatchInfo.Capture(exception);
                    }
                },
                lockPath,
                LockAttempts,
                cancellationToken).ConfigureAwait(false);
            denied?.Throw();
            return await action(key).ConfigureAwait(false);
        }
        finally
        {
            lockHandle?.Dispose();
            folderPin?.Dispose();
            gate.Release();
        }
    }

    /// <summary>
    /// Returns the path of a file's lock file: in the lock folder (<see cref="LockFolderAsync"/>), named after the prefix
    /// and a hash of the file's key (<see cref="LockKey"/>) in upper case, so that the spellings of one path on a
    /// case-insensitive file system share it.
    /// </summary>
    /// <param name="folder">The lock folder.</param>
    /// <param name="key">The file's key.</param>
    /// <returns>The lock file's path.</returns>
    internal static string LockFilePath(string folder, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant()));
        return Path.Combine(folder, LockPrefix + Convert.ToHexString(hash, 0, 16) + ".lock");
    }

    /// <summary>
    /// Returns the key a file's gate, lock file and journal are named after: its full path with its folder as the system
    /// resolves it (through links and junctions; on Windows also short names and substituted drives), so that one file
    /// reached through two folder paths has one lock. On Windows a folder that does not exist is kept as it is; on Linux
    /// and macOS the part of its path that exists is resolved. Two hard links to one file, or one file under two mount
    /// points, still have two keys.
    /// </summary>
    /// <param name="fullPath">The full path of the file.</param>
    /// <returns>The key.</returns>
    /// <exception cref="IOException">The folder's path passes through more than <see cref="MaxLinks"/> links.</exception>
    internal static string LockKey(string fullPath)
    {
        var folder = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(folder))
            return fullPath;

        var physical = OperatingSystem.IsWindows() ? WindowsFinalPath.Of(folder) ?? folder : PhysicalPath(folder);
        return Path.Join(physical, Path.GetFileName(fullPath));
    }

    /// <summary>Returns the folder of the lock files and the inline-snapshot journals, resolved once per process: the
    /// first of the <see cref="LockFolders"/> that passes the checks of <see cref="EnsureLockFolderAsync"/>, else the
    /// <see cref="TemporaryLockFolder"/>. Whichever it is, it is checked again before each use.</summary>
    /// <param name="cancellationToken">A token to cancel the wait for another caller's resolution.</param>
    /// <returns>The folder's path.</returns>
    internal static async Task<string> LockFolderAsync(CancellationToken cancellationToken)
        => Volatile.Read(ref s_lockFolder) ?? await ResolveOnceAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Resolves the lock folder for this process's environment, the first time only.</summary>
    /// <param name="cancellationToken">A token to cancel the wait for another caller's resolution.</param>
    /// <returns>The folder's path.</returns>
    private static async Task<string> ResolveOnceAsync(CancellationToken cancellationToken)
    {
        await ResolveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var candidates = LockFolders(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("XDG_CACHE_HOME"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            var resolved = Volatile.Read(ref s_lockFolder) ?? await FinalLockFolderAsync(candidates, DefaultTemporaryLockFolder, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref s_lockFolder, resolved);
            return resolved;
        }
        finally
        {
            ResolveGate.Release();
        }
    }

    /// <summary>Returns the first lock folder that passes the checks (<see cref="ResolveLockFolderAsync"/>), on Windows by its
    /// final path (<see cref="WindowsLockFolder.Resolve"/>).</summary>
    /// <param name="candidates">The lock folders to try, in order.</param>
    /// <param name="temporary">Returns the lock folder in the temporary folder.</param>
    /// <param name="cancellationToken">A token to cancel the checks.</param>
    /// <returns>The folder's path.</returns>
    internal static async Task<string> FinalLockFolderAsync(IReadOnlyList<string> candidates, Func<string> temporary, CancellationToken cancellationToken)
    {
        var folder = await ResolveLockFolderAsync(candidates, temporary, candidate => EnsureLockFolderAsync(candidate, cancellationToken)).ConfigureAwait(false);
        return OperatingSystem.IsWindows() ? WindowsLockFolder.Resolve(folder) : folder;
    }

    /// <summary>
    /// Returns the lock folders to try in the user's own folders, as the lock folder holds copies of source files and a
    /// temporary folder can be shared between users (on Linux it is; on Windows when <c>TMP</c> points to a shared folder):
    /// on Linux and macOS <c>SnapshotAssertions</c> in <c>$XDG_CACHE_HOME</c> when that is an absolute path, then in
    /// <c>.cache</c> of the home folder when that is an absolute path other than the root; on Windows
    /// <c>SnapshotAssertions</c> in the local application data folder of the user's profile when that is an absolute path.
    /// </summary>
    /// <param name="windows">Whether the system is Windows.</param>
    /// <param name="cacheHome">The <c>XDG_CACHE_HOME</c> variable, or <see langword="null"/>.</param>
    /// <param name="home">The home folder, or <see langword="null"/> or empty without one.</param>
    /// <param name="localAppData">The local application data folder, or <see langword="null"/> or empty without one.</param>
    /// <returns>The folders, in the order to try them.</returns>
    internal static List<string> LockFolders(bool windows, string? cacheHome, string? home, string? localAppData)
    {
        var folders = new List<string>();
        if (windows)
            AddIfRooted(folders, localAppData, "SnapshotAssertions");
        else
            AddUnixLockFolders(folders, cacheHome, home);
        return folders;
    }

    /// <summary>Adds the lock folders of Linux and macOS (<see cref="LockFolders"/>).</summary>
    /// <param name="folders">The folders to try.</param>
    /// <param name="cacheHome">The <c>XDG_CACHE_HOME</c> variable, or <see langword="null"/>.</param>
    /// <param name="home">The home folder, or <see langword="null"/> or empty without one.</param>
    private static void AddUnixLockFolders(List<string> folders, string? cacheHome, string? home)
    {
        AddIfRooted(folders, cacheHome, "SnapshotAssertions");
        if (!string.Equals(Path.TrimEndingDirectorySeparator(home ?? ""), "/", StringComparison.Ordinal))
            AddIfRooted(folders, home, Path.Combine(".cache", "SnapshotAssertions"));
    }

    /// <summary>Adds a folder under a base folder when the base is an absolute path.</summary>
    /// <param name="folders">The folders to try.</param>
    /// <param name="baseFolder">The base folder, or <see langword="null"/> or empty without one.</param>
    /// <param name="relative">The folder under it.</param>
    private static void AddIfRooted(List<string> folders, string? baseFolder, string relative)
    {
        if (!string.IsNullOrEmpty(baseFolder) && Path.IsPathRooted(baseFolder))
            folders.Add(Path.Combine(baseFolder, relative));
    }

    /// <summary>Returns this process's lock folder in the temporary folder (<see cref="TemporaryLockFolder"/>): in the
    /// temporary folder of the process, named after the user (<see cref="UserName()"/>).</summary>
    /// <returns>The folder's path.</returns>
    internal static string DefaultTemporaryLockFolder() => TemporaryLockFolder(Path.GetTempPath(), UserName());

    /// <summary>Returns the lock folder in the temporary folder: <c>SnapshotAssertions-&lt;user&gt;</c>, one per user.</summary>
    /// <param name="temporaryFolder">The temporary folder.</param>
    /// <param name="user">The user's name.</param>
    /// <returns>The folder's path.</returns>
    internal static string TemporaryLockFolder(string temporaryFolder, string user) => Path.Combine(temporaryFolder, "SnapshotAssertions-" + user);

    /// <summary>Returns the first lock folder that passes the checks (a home or cache folder can be read-only, hold a
    /// folder that a run as another user left behind, or be set to a folder that other users share), else the one in
    /// the temporary folder.</summary>
    /// <param name="candidates">The lock folders to try, in order.</param>
    /// <param name="temporary">Returns the lock folder in the temporary folder, called only when no candidate can be
    /// used.</param>
    /// <param name="ensure">Creates a folder, or checks the one that is there: <see cref="EnsureLockFolderAsync"/>, or a
    /// stand-in in tests.</param>
    /// <returns>The folder's path.</returns>
    internal static async Task<string> ResolveLockFolderAsync(IReadOnlyList<string> candidates, Func<string> temporary, Func<string, Task> ensure)
    {
        foreach (var candidate in candidates)
        {
            try
            {
                await ensure(candidate).ConfigureAwait(false);
                return candidate;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Not usable: the next one.
            }
        }

        return temporary();
    }

    /// <summary>
    /// Creates the lock folder, or checks the one that is there, before each use. On a system with Unix file modes the
    /// lock folder holds copies of source files (the inline-snapshot journals) and can be in a folder that other users
    /// share (the temporary folder, or a cache folder set to one), so it is used only when it is this user's own and no
    /// other user can replace it (<see cref="EnsurePrivateFolderAsync"/>). The files in it need no mode of their own, as no
    /// other user can reach them.
    /// </summary>
    /// <param name="folder">The lock folder.</param>
    /// <param name="cancellationToken">A token to cancel the check.</param>
    /// <returns>A task that completes when the folder is checked.</returns>
    /// <exception cref="IOException">The folder is a link, belongs to another user, cannot be made private, or is under a
    /// folder where another user can rename or replace it; on macOS also when an access list of the folder or a folder on
    /// its path allows access, or cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be created or written.</exception>
    internal static async Task EnsureLockFolderAsync(string folder, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsLockFolder.Ensure(folder);
            return;
        }

        var user = await UserIdAsync(ProcessStatusFile, cancellationToken).ConfigureAwait(false);
        Func<string, bool>? allowsAccess = OperatingSystem.IsMacOS() ? MacAccessLists.AllowsAccess : null;
        await EnsurePrivateFolderAsync(folder, File.SetUnixFileMode, user, allowsAccess, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The checks of <see cref="EnsureLockFolderAsync"/> on a system with Unix file modes, in this order: when the lock
    /// folder or folders on its way are missing, the folders on the path of the one that will hold them must not let
    /// another user rename or replace what they hold (<see cref="ReplaceableProblem"/>), and the missing folders are then
    /// created one by one for their user only (a folder that <see cref="Directory.CreateDirectory(string, UnixFileMode)"/>
    /// creates on the way gets the default mode); the lock folder must be a folder rather than a link, and belong to this
    /// process's user (<see cref="ForeignFolderProblem"/>); the folders on its path are checked again; on macOS no access
    /// list of the lock folder or a folder on its path may allow access (<see cref="AccessListProblem"/>); this process
    /// must be able to write in it; and one that others can read or enter is made private.
    /// </summary>
    /// <param name="folder">The lock folder.</param>
    /// <param name="setMode">Sets a folder's mode: <see cref="File.SetUnixFileMode(string, UnixFileMode)"/>, or a
    /// stand-in in tests, such as one that cannot change it.</param>
    /// <param name="user">The effective user ID of this process (<see cref="UserIdAsync"/>), or a stand-in in
    /// tests.</param>
    /// <param name="allowsAccess">Whether the access list of a folder allows access: <see cref="MacAccessLists.AllowsAccess"/>
    /// on macOS, <see langword="null"/> where the mode shows access lists (Linux), or a stand-in in tests.</param>
    /// <param name="cancellationToken">A token to cancel the check.</param>
    /// <returns>A task that completes when the folder is checked.</returns>
    /// <exception cref="IOException">The folder is a link, belongs to another user, cannot be made private, or is under a
    /// folder where another user can rename or replace it; on macOS also when an access list of the folder or a folder on
    /// its path allows access, or cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be created or written.</exception>
    [UnsupportedOSPlatform("windows")]
    internal static async Task EnsurePrivateFolderAsync(string folder, Action<string, UnixFileMode> setMode, int user, Func<string, bool>? allowsAccess, CancellationToken cancellationToken)
    {
        folder = Path.GetFullPath(folder);
        var missing = MissingFolders(folder, out var existing);
        if (missing.Count > 0)
        {
            var holders = FoldersOnPath(existing);
            var holderStatuses = await ReadStatusesAsync(holders, cancellationToken).ConfigureAwait(false);
            ThrowIfProblem(ReplaceableProblem(folder, holders, holderStatuses, user) ?? AccessListProblem(folder, Folders(holders, holderStatuses), allowsAccess));
            foreach (var level in missing)
                Directory.CreateDirectory(level, UserOnly);
        }

        List<string> paths = [folder, .. FoldersOnPath(Path.GetDirectoryName(folder)!)];
        var statuses = await ReadStatusesAsync(paths, cancellationToken).ConfigureAwait(false);

        // The folders on the path before the lock folder: an access list that the lock folder inherited names its source.
        ThrowIfProblem(ForeignFolderProblem(folder, statuses[0], user)
            ?? ReplaceableProblem(folder, paths[1..], statuses[1..], user)
            ?? AccessListProblem(folder, [.. Folders(paths[1..], statuses[1..]), folder], allowsAccess));
        CheckWritable(folder);
        MakePrivate(folder, statuses[0].Mode, setMode);
    }

    /// <summary>Returns the folders on the way to a folder that do not exist yet, from the top, and the deepest one that
    /// does.</summary>
    /// <param name="folder">The folder, a full path.</param>
    /// <param name="existing">The deepest folder on the way that exists, or the folder itself.</param>
    /// <returns>The missing folders, the folder itself last; none when it exists.</returns>
    internal static List<string> MissingFolders(string folder, out string existing)
    {
        var missing = new List<string>();
        existing = folder;
        while (!Directory.Exists(existing))
        {
            missing.Insert(0, existing);
            existing = Path.GetDirectoryName(existing)!;
        }

        return missing;
    }

    /// <summary>
    /// Returns why a lock folder is not this user's own, or <see langword="null"/>: it is a link, or it belongs to another
    /// user. Checked before anything is written in it or its mode is changed: the root user, and a process with the
    /// capability to, can write in a folder of another user and change its mode, and on macOS an access list can let
    /// another user write in a folder whose mode does not show it.
    /// </summary>
    /// <param name="folder">The lock folder.</param>
    /// <param name="status">Its status.</param>
    /// <param name="user">The effective user ID of this process.</param>
    /// <returns>The problem, or <see langword="null"/>.</returns>
    internal static string? ForeignFolderProblem(string folder, FolderStatus status, int user)
    {
        if (status.IsLink)
            return Message("The lock folder '{0}' is a link. SnapshotAssertions keeps copies of source files there, so it uses only a folder of its own: remove the link.", folder);

        return status.OwnerId != user
            ? Message("The lock folder '{0}' belongs to another user. SnapshotAssertions keeps copies of source files there, so it uses only a folder of its own: remove the folder, or point XDG_CACHE_HOME (or, for the temporary folder, TMPDIR) to a folder of your own.", folder)
            : null;
    }

    /// <summary>
    /// Returns why another user could rename or replace the lock folder, or a folder on its path, or
    /// <see langword="null"/>. Each folder on the path must belong to this user or the root user, and let only its owner
    /// write in it unless it has the sticky bit (as the shared temporary folder has), with which only the owner of an
    /// entry, the folder's owner and the root user may rename the entry. A link on the path must belong to this user or
    /// the root user too; its mode means nothing.
    /// </summary>
    /// <param name="folder">The lock folder.</param>
    /// <param name="onPath">The folders on its path (<see cref="FoldersOnPath"/>).</param>
    /// <param name="statuses">Their statuses, in the same order.</param>
    /// <param name="user">The effective user ID of this process.</param>
    /// <returns>The problem, or <see langword="null"/>.</returns>
    internal static string? ReplaceableProblem(string folder, IReadOnlyList<string> onPath, IReadOnlyList<FolderStatus> statuses, int user)
    {
        for (var i = 0; i < onPath.Count; i++)
        {
            var status = statuses[i];
            var owned = status.OwnerId == user || status.OwnerId is 0;
            var guarded = status.IsLink || (status.Mode & WritableByOthers) is UnixFileMode.None || status.Mode.HasFlag(UnixFileMode.StickyBit);
            if (!owned || !guarded)
                return string.Format(CultureInfo.InvariantCulture, "The lock folder '{0}' is under '{1}', where another user could put a folder of their own in its place. SnapshotAssertions keeps copies of source files in the lock folder, so it uses only one that no other user can reach: point XDG_CACHE_HOME (or, for the temporary folder, TMPDIR) to a folder of your own.", MessageText.EscapeLineBreaks(folder), MessageText.EscapeLineBreaks(onPath[i]));
        }

        return null;
    }

    /// <summary>
    /// Returns why an access list lets others into the lock folder or a folder on its path, or <see langword="null"/>: on
    /// macOS an entry that allows something can let another user read the lock folder, or rename or replace what a folder
    /// on its path holds, whatever the mode says. An entry that denies only takes access away.
    /// </summary>
    /// <param name="folder">The lock folder.</param>
    /// <param name="folders">The folders on the lock folder's path (not the links), then the lock folder when it
    /// exists.</param>
    /// <param name="allowsAccess">Whether the access list of a folder allows access, or <see langword="null"/> where the
    /// mode shows access lists.</param>
    /// <returns>The problem, or <see langword="null"/>.</returns>
    internal static string? AccessListProblem(string folder, IReadOnlyList<string> folders, Func<string, bool>? allowsAccess)
    {
        if (allowsAccess is null)
            return null;

        foreach (var path in folders)
        {
            if (!allowsAccess(path))
                continue;

            return string.Equals(path, folder, StringComparison.Ordinal)
                ? Message("The lock folder '{0}' has an access list that allows access (an allow entry), which its mode does not show. SnapshotAssertions keeps copies of source files there, so it uses only a folder that no other user can reach: remove the access list (chmod -N), or point XDG_CACHE_HOME (or, for the temporary folder, TMPDIR) to a folder of your own.", folder)
                : string.Format(CultureInfo.InvariantCulture, "The lock folder '{0}' is under '{1}', whose access list allows access (an allow entry), which can let another user in. SnapshotAssertions keeps copies of source files in the lock folder, so it uses only one that no other user can reach: point XDG_CACHE_HOME (or, for the temporary folder, TMPDIR) to a folder of your own.", MessageText.EscapeLineBreaks(folder), MessageText.EscapeLineBreaks(path));
        }

        return null;
    }

    /// <summary>Returns the paths that are folders, leaving out the links.</summary>
    /// <param name="paths">The paths.</param>
    /// <param name="statuses">Their statuses, in the same order.</param>
    /// <returns>The folders.</returns>
    private static List<string> Folders(List<string> paths, FolderStatus[] statuses)
    {
        var folders = new List<string>();
        for (var i = 0; i < paths.Count; i++)
        {
            if (!statuses[i].IsLink)
                folders.Add(paths[i]);
        }

        return folders;
    }

    /// <summary>
    /// Returns the folders and links that a process passes to reach a folder, as the system resolves the path: from the
    /// root, one name at a time; a link's target in its place, an absolute one from the root and a relative one from the
    /// folder that holds the link; <c>..</c> to the folder that holds the folder reached so far. Their owners and modes
    /// decide whether another user can rename or replace what is on the way. The path is first made full as .NET does,
    /// which takes <c>..</c> in it as text; only in a link's target does the system follow it.
    /// </summary>
    /// <param name="path">The folder, which must exist.</param>
    /// <returns>The root, each folder and link passed and the folder reached, each once.</returns>
    /// <exception cref="IOException">The path passes through more than <see cref="MaxLinks"/> links, as in a loop.</exception>
    [UnsupportedOSPlatform("windows")]
    internal static List<string> FoldersOnPath(string path)
    {
        var reached = new List<string> { "/" };
        Walk(path, reached);
        return reached;
    }

    /// <summary>Returns the path of a folder as the system resolves it, the walk of <see cref="FoldersOnPath"/>: links
    /// followed, <c>..</c> in a link's target taken from the folder reached. A missing folder on the way is taken as a
    /// name.</summary>
    /// <param name="path">The folder.</param>
    /// <returns>The folder reached.</returns>
    /// <exception cref="IOException">The path passes through more than <see cref="MaxLinks"/> links, as in a loop.</exception>
    [UnsupportedOSPlatform("windows")]
    internal static string PhysicalPath(string path) => Walk(path, reached: null);

    /// <summary>Walks a path as the system resolves it (<see cref="FoldersOnPath"/>).</summary>
    /// <param name="path">The folder.</param>
    /// <param name="reached">Collects each folder and link passed, once; or <see langword="null"/>.</param>
    /// <returns>The folder reached.</returns>
    /// <exception cref="IOException">The path passes through more than <see cref="MaxLinks"/> links.</exception>
    [UnsupportedOSPlatform("windows")]
    private static string Walk(string path, List<string>? reached)
    {
        var names = new Stack<string>();
        PushNames(names, Path.GetFullPath(path));
        var current = "/";
        var links = 0;
        while (names.TryPop(out var name))
        {
            if (DotStep(name, current) is { } dotted)
            {
                current = dotted;
                continue;
            }

            var next = Path.Join(current, name);
            if (reached is not null && !reached.Contains(next))
                reached.Add(next);
            current = new DirectoryInfo(next).LinkTarget is { } target ? FollowLink(names, current, target, path, ++links) : next;
        }

        return current;
    }

    /// <summary>Returns the folder that <c>.</c> or <c>..</c> leads to from a folder: the folder itself, or the folder
    /// that holds it (the root for the root).</summary>
    /// <param name="name">The name.</param>
    /// <param name="current">The folder reached so far.</param>
    /// <returns>The folder, or <see langword="null"/> for any other name.</returns>
    private static string? DotStep(string name, string current)
    {
        if (string.Equals(name, ".", StringComparison.Ordinal))
            return current;
        return string.Equals(name, "..", StringComparison.Ordinal) ? Path.GetDirectoryName(current) ?? current : null;
    }

    /// <summary>Puts a link's target in place of the link: its names are walked next, from the root for an absolute
    /// target and from the folder that holds the link for a relative one.</summary>
    /// <param name="names">The names to walk.</param>
    /// <param name="current">The folder that holds the link.</param>
    /// <param name="target">The link's target.</param>
    /// <param name="path">The path being walked, for the message.</param>
    /// <param name="links">The links passed so far, this one included.</param>
    /// <returns>The folder to walk the target's names from.</returns>
    /// <exception cref="IOException">The path passes through more than <see cref="MaxLinks"/> links.</exception>
    private static string FollowLink(Stack<string> names, string current, string target, string path, int links)
    {
        if (links > MaxLinks)
            throw new IOException(Message("The path '{0}' passes through too many links.", path));
        PushNames(names, target);
        return Path.IsPathRooted(target) ? "/" : current;
    }

    /// <summary>Pushes the names of a path, so that its first name is popped first.</summary>
    /// <param name="names">The names to walk.</param>
    /// <param name="path">The path.</param>
    private static void PushNames(Stack<string> names, string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length - 1; i >= 0; i--)
            names.Push(parts[i]);
    }

    /// <summary>
    /// Returns the effective user ID of this process: on Linux from the process's status file; else, or when that cannot
    /// be read, the owner of a new folder in the temporary folder, as a folder belongs to the user whose process makes it.
    /// No other user can swap that folder before it is read: the temporary folder is the user's own (macOS) or has the
    /// sticky bit.
    /// </summary>
    /// <param name="statusFile">The process's status file: <c>/proc/self/status</c>, or a stand-in in tests.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The user ID, as a tar entry records it.</returns>
    [UnsupportedOSPlatform("windows")]
    internal static async Task<int> UserIdAsync(string statusFile, CancellationToken cancellationToken)
    {
        string[]? lines;
        try
        {
            lines = await File.ReadAllLinesAsync(statusFile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            lines = null;
        }

        if (EffectiveUserId(lines) is { } user)
            return user;

        var probe = Directory.CreateTempSubdirectory("SnapshotAssertions-");
        try
        {
            return (await ReadStatusesAsync([probe.FullName], cancellationToken).ConfigureAwait(false))[0].OwnerId;
        }
        finally
        {
            probe.Delete();
        }
    }

    /// <summary>Reads the effective user ID from the <c>Uid:</c> line of a Linux process status (real, effective, saved
    /// and file-system IDs), as a tar entry records an ID: as an <see cref="int"/>, so that IDs above
    /// <see cref="int.MaxValue"/> compare alike.</summary>
    /// <param name="lines">The status's lines, or <see langword="null"/> when it cannot be read.</param>
    /// <returns>The ID, or <see langword="null"/> without a readable one.</returns>
    internal static int? EffectiveUserId(IReadOnlyList<string>? lines)
    {
        if (lines is null)
            return null;

        foreach (var line in lines)
        {
            if (!line.StartsWith("Uid:", StringComparison.Ordinal))
                continue;
            var ids = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            return ids.Length > 2 && uint.TryParse(ids[2], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? int.CreateTruncating(id) : null;
        }

        return null;
    }

    /// <summary>Reads the statuses of folders without following a link at the end of a path (as <c>lstat</c> does), from
    /// their tar entries (<see cref="ReadEntriesAsync"/>).</summary>
    /// <param name="paths">The folders.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>Their statuses, in the same order.</returns>
    [UnsupportedOSPlatform("windows")]
    internal static async Task<FolderStatus[]> ReadStatusesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
        => Array.ConvertAll(await ReadEntriesAsync(paths, cancellationToken).ConfigureAwait(false), StatusOf);

    /// <summary>
    /// Reads the tar entries of files or folders, without following a link at the end of a path (as <c>lstat</c> does).
    /// .NET has no API that reads a file's owner or group; a tar entry that <see cref="TarWriter"/> writes from a file on
    /// a system with Unix file modes records the file's type, owner ID, group ID and mode. The archive is kept in memory,
    /// with a file's content.
    /// </summary>
    /// <param name="paths">The files or folders.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>Their entries, in the same order.</returns>
    [UnsupportedOSPlatform("windows")]
    internal static async Task<TarEntry[]> ReadEntriesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var archive = new MemoryStream();
        await using var disposeArchive = archive.ConfigureAwait(false);
        var writer = new TarWriter(archive, TarEntryFormat.Pax, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            foreach (var path in paths)
                await writer.WriteEntryAsync(path, "entry", cancellationToken).ConfigureAwait(false);
        }

        archive.Position = 0;
        var reader = new TarReader(archive);
        await using var disposeReader = reader.ConfigureAwait(false);
        var entries = new TarEntry[paths.Count];
        for (var i = 0; i < entries.Length; i++)
            entries[i] = (await reader.GetNextEntryAsync(cancellationToken: cancellationToken).ConfigureAwait(false))!;
        return entries;
    }

    /// <summary>Returns the status that a tar entry records.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The status: a link for anything but a folder, which a path that leads to a folder is only when it is a
    /// link to one.</returns>
    private static FolderStatus StatusOf(TarEntry entry) => new(entry.EntryType is not TarEntryType.Directory, entry.Uid, entry.Mode);

    /// <summary>Checks that this process can write in a folder, with a file of a random name (so that processes that
    /// check at once do not meet) that is deleted when it is closed.</summary>
    /// <param name="folder">The folder.</param>
    /// <exception cref="IOException">The folder cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be written.</exception>
    internal static void CheckWritable(string folder)
    {
        using var probe = File.OpenHandle(Path.Combine(folder, "write-check-" + Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
    }

    /// <summary>Makes a lock folder that others can read or enter private, and checks that it now is: on a file system
    /// without Unix file modes (such as a Windows drive under WSL) a change of mode does nothing.</summary>
    /// <param name="folder">The lock folder.</param>
    /// <param name="mode">Its mode.</param>
    /// <param name="setMode">Sets a folder's mode.</param>
    /// <exception cref="IOException">The folder cannot be made private.</exception>
    [UnsupportedOSPlatform("windows")]
    private static void MakePrivate(string folder, UnixFileMode mode, Action<string, UnixFileMode> setMode)
    {
        if ((mode & ~UserOnly) is UnixFileMode.None)
            return;

        const string NotPrivate = "The lock folder '{0}' can be read or entered by other users, and its mode cannot be changed. SnapshotAssertions keeps copies of source files there: point XDG_CACHE_HOME (or, for the temporary folder, TMPDIR) to a folder of your own on a file system with Unix file modes.";
        try
        {
            setMode(folder, UserOnly);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException(Message(NotPrivate, folder), exception);
        }

        if ((File.GetUnixFileMode(folder) & ~UserOnly) is not UnixFileMode.None)
            throw new IOException(Message(NotPrivate, folder));
    }

    /// <summary>Throws a problem with the lock folder.</summary>
    /// <param name="problem">The problem, or <see langword="null"/> for none.</param>
    /// <exception cref="IOException">There is a problem.</exception>
    private static void ThrowIfProblem(string? problem)
    {
        if (problem is not null)
            throw new IOException(problem);
    }

    /// <summary>Formats a message about a lock folder.</summary>
    /// <param name="format">The message, with <c>{0}</c> for the folder.</param>
    /// <param name="folder">The lock folder.</param>
    /// <returns>The message.</returns>
    private static string Message(string format, string folder) => string.Format(CultureInfo.InvariantCulture, format, MessageText.EscapeLineBreaks(folder));

    /// <summary>Returns the name of the user the lock folder is named after: the account name, else the <c>USER</c>
    /// variable (a process whose user ID has no account entry, as in some containers, has no account name), else
    /// <c>user</c>.</summary>
    /// <returns>The name.</returns>
    internal static string UserName()
        => UserName(Environment.UserName, Environment.GetEnvironmentVariable("USER"));

    /// <summary>Picks the user name from the account name and the <c>USER</c> variable.</summary>
    /// <param name="accountName">The account name, empty when the user has no account entry.</param>
    /// <param name="userVariable">The <c>USER</c> variable, or <see langword="null"/>.</param>
    /// <returns>The first of the two that is not empty, else <c>user</c>.</returns>
    internal static string UserName(string accountName, string? userVariable)
    {
        if (!string.IsNullOrEmpty(accountName))
            return accountName;

        return string.IsNullOrEmpty(userVariable) ? "user" : userVariable;
    }

    /// <summary>The status of a folder that the lock folder's checks read (<see cref="ReadStatusesAsync"/>).</summary>
    /// <param name="IsLink">Whether the path is a link rather than a folder.</param>
    /// <param name="OwnerId">The user ID of its owner.</param>
    /// <param name="Mode">Its mode, with the sticky bit.</param>
    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct FolderStatus(bool IsLink, int OwnerId, UnixFileMode Mode);
}
