using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// Writes a file so that a reader never sees it half written: a temporary file is moved over it, which publishes the old or
/// the new content, never a mix (<see cref="AtomicWrite"/>); on Windows a reader can find no file for an instant
/// (<see cref="FileLookup"/>). Parallel writers of one file (the test processes of two target
/// frameworks) can meet a transient sharing failure on Windows, which the move rides out by trying again; the last writer
/// wins.
/// </summary>
internal static class AtomicFile
{
    /// <summary>Writes a file atomically, keeping who can read it.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    /// <exception cref="IOException">The file was there and is gone, or its access keeps changing.</exception>
    internal static Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => new AtomicWrite(path, bytes, keepAccess: true, replacing: null, created: null, MoveOver).RunAsync(cancellationToken);

    /// <summary>Writes a file atomically, keeping who can read it, only when it still holds the bytes it was read with: a
    /// file that changed meanwhile (an editor saved it) is not overwritten.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="replacing">The bytes the file was read with.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    /// <exception cref="IOException">The file changed since it was read.</exception>
    internal static Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, byte[] replacing, CancellationToken cancellationToken)
        => new AtomicWrite(path, bytes, keepAccess: true, replacing, created: null, MoveOver).RunAsync(cancellationToken);

    /// <summary>Writes a file atomically with the access of a new file in its folder, whatever the file it replaces had, if
    /// there is one: for the files in the private lock folder, which take the folder's access, and for the actual output of a
    /// failing test, which another evaluation can delete meanwhile.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    internal static Task WriteNewAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => new AtomicWrite(path, bytes, keepAccess: false, replacing: null, created: null, MoveOver).RunAsync(cancellationToken);

    /// <summary>Moves a file over another one.</summary>
    /// <param name="source">The file to move.</param>
    /// <param name="target">The file it replaces, or the path of a new one.</param>
    private static void MoveOver(string source, string target) => File.Move(source, target, overwrite: true);

    /// <summary>Returns the file that a link leads to in the end, or the file itself when it is not a link.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The path of the file whose access counts.</returns>
    internal static string TargetOf(string path) => File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
}
