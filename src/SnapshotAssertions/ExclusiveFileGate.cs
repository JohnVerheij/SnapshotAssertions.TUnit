using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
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
    /// blocks used before inline snapshots, so a process with an earlier version of the package still waits too.</summary>
    private const string LockPrefix = "document-";

    /// <summary>The mode of the lock folder: its user may read, write and enter it, no one else.</summary>
    private const UnixFileMode UserOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>One gate per file (full path, case-insensitive), so that runs on a file within a process wait here
    /// rather than on its lock file.</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runs <paramref name="action"/> while it holds the file's gate in this process and its lock file. The lock file
    /// stays, for the next run: removing it after use would let two processes on a system with advisory locks hold the
    /// lock at once.
    /// </summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="fullPath">The full path of the file.</param>
    /// <param name="action">The read-compare-write.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <returns>The result of <paramref name="action"/>.</returns>
    /// <exception cref="IOException">Another process held the lock file for the whole wait, or the lock folder is a link
    /// or cannot be made private.</exception>
    /// <exception cref="UnauthorizedAccessException">The lock file cannot be opened.</exception>
    internal static async Task<T> RunAsync<T>(string fullPath, Func<Task<T>> action, CancellationToken cancellationToken)
    {
        var gate = Gates.GetOrAdd(fullPath, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        SafeFileHandle? lockHandle = null;
        try
        {
            var lockPath = LockFilePath(fullPath);
            EnsureLockFolder(Path.GetDirectoryName(lockPath)!);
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
            return await action().ConfigureAwait(false);
        }
        finally
        {
            lockHandle?.Dispose();
            gate.Release();
        }
    }

    /// <summary>
    /// Returns the path of a file's lock file: in the <see cref="LockFolder"/>, named after the prefix and a hash of the
    /// file's full path in upper case, so that the spellings of one path on a case-insensitive file system share it.
    /// </summary>
    /// <param name="fullPath">The full path of the file.</param>
    /// <returns>The lock file's path.</returns>
    internal static string LockFilePath(string fullPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()));
        return Path.Combine(LockFolder(), LockPrefix + Convert.ToHexString(hash, 0, 16) + ".lock");
    }

    /// <summary>Returns the folder of the lock files and the inline-snapshot journals: <c>SnapshotAssertions-&lt;user&gt;</c>
    /// in the temporary folder, one per user, as the temporary folder can be shared between users.</summary>
    /// <returns>The folder's path.</returns>
    internal static string LockFolder() => Path.Combine(Path.GetTempPath(), "SnapshotAssertions-" + UserName());

    /// <summary>
    /// Creates the lock folder, or checks the one that is there. On a system with Unix file modes the temporary folder
    /// is shared between users, and the lock folder holds copies of source files (the inline-snapshot journals), so only
    /// its user may read or enter it: a new folder is created so, and a folder that other users can read or enter is
    /// made so. The files in it need no mode of their own, as no other user can reach them. A folder that is a link, or
    /// that cannot be made private because it belongs to another user, is refused.
    /// </summary>
    /// <param name="folder">The lock folder.</param>
    /// <exception cref="IOException">The folder is a link, or cannot be made private.</exception>
    internal static void EnsureLockFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(folder);
        else
            EnsurePrivateFolder(folder, File.SetUnixFileMode);
    }

    /// <summary>The checks of <see cref="EnsureLockFolder"/> on a system with Unix file modes.</summary>
    /// <param name="folder">The lock folder.</param>
    /// <param name="setMode">Sets a folder's mode: <see cref="File.SetUnixFileMode(string, UnixFileMode)"/>, or a
    /// stand-in in tests, which cannot make a folder of another user.</param>
    /// <exception cref="IOException">The folder is a link, or cannot be made private.</exception>
    [UnsupportedOSPlatform("windows")]
    internal static void EnsurePrivateFolder(string folder, Action<string, UnixFileMode> setMode)
    {
        if (Directory.CreateDirectory(folder, UserOnly).LinkTarget is not null)
            throw new IOException(string.Format(CultureInfo.InvariantCulture, "The lock folder '{0}' is a link. SnapshotAssertions keeps copies of source files there, so it uses only a folder of its own: remove the link.", MessageText.EscapeLineBreaks(folder)));
        if ((File.GetUnixFileMode(folder) & ~UserOnly) is UnixFileMode.None)
            return;

        try
        {
            setMode(folder, UserOnly);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException(string.Format(CultureInfo.InvariantCulture, "The lock folder '{0}' can be read or entered by other users and cannot be made private, as it belongs to another user. SnapshotAssertions keeps copies of source files there: remove the folder, or point TMPDIR to a folder of your own.", MessageText.EscapeLineBreaks(folder)), exception);
        }
    }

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
}
