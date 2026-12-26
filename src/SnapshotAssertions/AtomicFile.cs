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

    /// <summary>One turn per full path. Two paths that lead to one file (through a link, or in another case on Windows and
    /// macOS) have two, and then try again as two processes do.</summary>
    private static readonly ConcurrentDictionary<string, Turn> Turns = new(StringComparer.Ordinal);

    /// <summary>Moves a file, the first path, over another one or to the path of a new one, the second.</summary>
    internal static readonly Action<string, string> MoveOver = static (source, target) => File.Move(source, target, overwrite: true);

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
    /// failing test (<see cref="ActualFile"/>).</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    internal static Task WriteNewAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => InTurnAsync(path, new AtomicWrite(path, bytes, keepAccess: false, replacing: null, created: null, MoveOver).RunAsync, cancellationToken);

    /// <summary>As <see cref="WriteNewAsync(string, ReadOnlyMemory{byte}, CancellationToken)"/>, and says which write time the
    /// file got.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="move">Moves the temporary file over the file: <see cref="MoveOver"/>, or a stand-in in tests.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>The write time (UTC) that the file got.</returns>
    internal static async Task<DateTime> WriteNewAsync(string path, ReadOnlyMemory<byte> bytes, Action<string, string> move, CancellationToken cancellationToken)
    {
        var written = default(DateTime);
        await InTurnAsync(path, new AtomicWrite(path, bytes, keepAccess: false, replacing: null, created: null, MoveAndNote).RunAsync, cancellationToken).ConfigureAwait(false);
        return written;

        void MoveAndNote(string source, string target)
        {
            // A move keeps the write time. After it, another process can have replaced the file already.
            written = File.GetLastWriteTimeUtc(source);
            move(source, target);
        }
    }

    /// <summary>Runs a change of a file once the changes of that file that started earlier in this process are done.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="change">The change, called with <paramref name="cancellationToken"/>. It must not change the file through
    /// this class: that waits for this turn to end.</param>
    /// <param name="cancellationToken">A token to cancel the wait and the change.</param>
    /// <returns>A task that completes when the change is made.</returns>
    internal static async Task InTurnAsync(string path, Func<CancellationToken, Task> change, CancellationToken cancellationToken)
    {
        var turn = TurnOf(path);
        var failuresBefore = turn.Failures;
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        var together = turn.FailuresInARowSince(failuresBefore) >= MostFailuresInARow;
        if (together)
            turn.Release();
        try
        {
            await ChangeAsync(turn, change, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Returns the turn of a file.</summary>
    /// <param name="path">The path of the file.</param>
    /// <returns>The turn, the same one for each change of that path.</returns>
    private static Turn TurnOf(string path) => Turns.GetOrAdd(Path.GetFullPath(path), static _ => new Turn());

    /// <summary>Runs a change and notes in the turn of its file whether it was made or failed.</summary>
    /// <param name="turn">The turn of the file.</param>
    /// <param name="change">The change.</param>
    /// <param name="cancellationToken">A token to cancel the change.</param>
    /// <returns>A task that completes when the change is made.</returns>
    private static async Task ChangeAsync(Turn turn, Func<CancellationToken, Task> change, CancellationToken cancellationToken)
    {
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
    }

    /// <summary>The turn of one file: a change waits for it, and releases it when it is done.</summary>
    private sealed class Turn() : SemaphoreSlim(1, 1)
    {
        /// <summary>Held while the counts are read or changed: changes that go ahead together can end at the same
        /// moment.</summary>
        private readonly Lock _counting = new();

        /// <summary>The value of <see cref="Failures"/>.</summary>
        private long _failures;

        /// <summary>What <see cref="Failures"/> was when a change was last made.</summary>
        private long _failuresWhenMade;

        /// <summary>How many changes failed. It only goes up, so that a change can count those that failed while it
        /// waited.</summary>
        public long Failures
        {
            get
            {
                lock (_counting)
                    return _failures;
            }
        }

        /// <summary>Returns how many of the changes since a moment failed after the last one that was made.</summary>
        /// <param name="failures">What <see cref="Failures"/> was at that moment.</param>
        /// <returns>The number of failures in a row.</returns>
        public long FailuresInARowSince(long failures)
        {
            lock (_counting)
                return _failures - Math.Max(failures, _failuresWhenMade);
        }

        /// <summary>Notes that a change was made.</summary>
        public void ChangeMade()
        {
            lock (_counting)
                _failuresWhenMade = _failures;
        }

        /// <summary>Notes that a change failed.</summary>
        public void ChangeFailed()
        {
            lock (_counting)
                _failures++;
        }
    }
}
