using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// Writes a file so that a reader never sees it half written: a temporary file is moved over it, which publishes the old or
/// the new content, never a mix (<see cref="AtomicWrite"/>); on Windows a reader can find no file for an instant
/// (<see cref="FileLookup"/>). The changes of one file in this process take turns; the last one wins. Without that, on
/// Windows, many tests that share a snapshot name block each other: a file cannot be replaced while the write before it still
/// has it open. Another process (the run of another target framework) can still be in the way at that moment, which the move
/// rides out by trying again.
/// </summary>
internal static class AtomicFile
{
    /// <summary>After how many failed changes in a row, while it waits, a change goes ahead without its turn. On a file that
    /// cannot be written each change fails after a second or two, so that many of them would otherwise fail one after the
    /// other.</summary>
    private const int MostFailuresInARow = 3;

    /// <summary>One turn per file (full path, case-insensitive). Two paths that lead to one file through a link have two,
    /// and then try again as two processes do.</summary>
    private static readonly ConcurrentDictionary<string, Turn> Turns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Moves a file, the first path, over another one or to the path of a new one, the second.</summary>
    private static readonly Action<string, string> MoveOver = static (source, target) => File.Move(source, target, overwrite: true);

    /// <summary>Writes a file atomically, keeping who can read it.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    /// <exception cref="IOException">The file was there and is gone, or its access keeps changing.</exception>
    internal static Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => InTurnAsync(path, new AtomicWrite(path, bytes, keepAccess: true, replacing: null, created: null, MoveOver).RunAsync, cancellationToken);

    /// <summary>Writes a file atomically, keeping who can read it, only when it still holds the bytes it was read with: a
    /// file that changed meanwhile (an editor saved it) is not overwritten.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="replacing">The bytes the file was read with.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    /// <exception cref="IOException">The file changed since it was read.</exception>
    internal static Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, byte[] replacing, CancellationToken cancellationToken)
        => InTurnAsync(path, new AtomicWrite(path, bytes, keepAccess: true, replacing, created: null, MoveOver).RunAsync, cancellationToken);

    /// <summary>Writes a file atomically with the access of a new file in its folder, whatever the file it replaces had, if
    /// there is one: for the files in the private lock folder, which take the folder's access, and for the actual output of a
    /// failing test, which another evaluation can delete meanwhile.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    internal static Task WriteNewAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => InTurnAsync(path, new AtomicWrite(path, bytes, keepAccess: false, replacing: null, created: null, MoveOver).RunAsync, cancellationToken);

    /// <summary>Deletes a file when it is there, trying again while another evaluation replaces it.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="cancellationToken">A token to cancel the delete.</param>
    /// <returns>A task that completes when there is no file.</returns>
    internal static Task DeleteIfExistsAsync(string path, CancellationToken cancellationToken)
        => File.Exists(path)
            ? InTurnAsync(path, token => SnapshotEvaluator.RetryTransientAsync(() => File.Delete(path), path, token), cancellationToken)
            : Task.CompletedTask;

    /// <summary>Runs a change of a file once the changes of that file that started earlier in this process are done.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="change">The change, called with <paramref name="cancellationToken"/>. It must not change the file through
    /// this class: that waits for this turn to end.</param>
    /// <param name="cancellationToken">A token to cancel the wait and the change.</param>
    /// <returns>A task that completes when the change is made.</returns>
    internal static async Task InTurnAsync(string path, Func<CancellationToken, Task> change, CancellationToken cancellationToken)
    {
        var turn = Turns.GetOrAdd(Path.GetFullPath(path), static _ => new Turn());
        var failuresBefore = turn.Failures;
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        var together = turn.Failures - failuresBefore >= MostFailuresInARow;
        if (together)
            turn.Release();
        try
        {
            await change(cancellationToken).ConfigureAwait(false);
            turn.ChangeMade();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            turn.ChangeFailed();
            throw;
        }
        finally
        {
            if (!together)
                turn.Release();
        }
    }

    /// <summary>Returns the file that a link leads to in the end, or the file itself when it is not a link.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The path of the file whose access counts.</returns>
    internal static string TargetOf(string path) => File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;

    /// <summary>The turn of one file: a change waits for it, and releases it when it is done.</summary>
    private sealed class Turn() : SemaphoreSlim(1, 1)
    {
        /// <summary>The value of <see cref="Failures"/>.</summary>
        private int _failures;

        /// <summary>How many changes failed since the last one that was made.</summary>
        public int Failures => Volatile.Read(ref _failures);

        /// <summary>Notes that a change was made.</summary>
        public void ChangeMade() => Volatile.Write(ref _failures, 0);

        /// <summary>Notes that a change failed.</summary>
        public void ChangeFailed() => Interlocked.Increment(ref _failures);
    }
}
