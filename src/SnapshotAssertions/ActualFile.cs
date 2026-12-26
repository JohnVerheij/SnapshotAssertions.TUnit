using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// The actual file of a snapshot: a test that fails writes it, and a test that passes deletes it, unless the message of a
/// failing test points to it. Tests can share one: two tests with the same snapshot name, or two target frameworks with the
/// same path. So it stays while a test of this run that failed on it has not passed since, and when another process wrote it
/// after this one started, except when that happens between the look at an older file and its delete. The next run in which the
/// snapshot matches deletes it.
/// </summary>
internal sealed class ActualFile
{
    /// <summary>One per full path, for the paths that this process wrote or found a file at.</summary>
    private static readonly ConcurrentDictionary<string, ActualFile> Files = new(StringComparer.Ordinal);

    /// <summary>When this process started (UTC).</summary>
    private static readonly DateTime Started = ReadStart();

    /// <summary>The full path of the file.</summary>
    private readonly string _path;

    /// <summary>Held while a test is noted and while the file is deleted, so that no test fails between the look at
    /// <see cref="_failed"/> and the delete.</summary>
    private readonly Lock _gate = new();

    /// <summary>The tests that failed on this file and did not pass since, <see langword="null"/> for an unknown one.</summary>
    private readonly HashSet<string?> _failed = new(StringComparer.Ordinal);

    /// <summary>The write time of the file after this process wrote it last (UTC).</summary>
    private DateTime? _written;

    /// <summary>Initializes the state of one file. Only <see cref="At"/> creates instances.</summary>
    /// <param name="path">The full path of the file.</param>
    private ActualFile(string path) => _path = path;

    /// <summary>Writes the actual output of a failing test atomically, with the access of a new file in its folder.</summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="bytes">The file's new bytes.</param>
    /// <param name="test">The ID of the test, or <see langword="null"/> when it is not known: then the file stays for as long
    /// as this process runs.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is written.</returns>
    internal static async Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, string? test, CancellationToken cancellationToken)
    {
        // The test is noted first: another one that passes while the write waits or runs leaves the file alone.
        var file = At(path);
        file.NoteFailed(test);
        await AtomicFile.WriteNewAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        await SnapshotEvaluator.RetryTransientAsync(file.NoteWritten, file._path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the file when it is there and no failing test needs it, trying again while it is in use.</summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="test">The ID of the test that passed, or <see langword="null"/> when it is not known. When it failed
    /// before (an earlier attempt of a retried test), it does not need the file any more.</param>
    /// <param name="cancellationToken">A token to cancel the delete.</param>
    /// <returns>A task that completes when the file is gone, or is left for a failing test.</returns>
    internal static Task DeleteAsync(string path, string? test, CancellationToken cancellationToken)
    {
        // Most tests pass and have no file: they leave no state behind.
        var fullPath = Path.GetFullPath(path);
        if (!Files.TryGetValue(fullPath, out var file) && !File.Exists(fullPath))
            return Task.CompletedTask;

        file ??= At(fullPath);
        file.NotePassed(test);
        return SnapshotEvaluator.RetryTransientAsync(file.DeleteUnlessNeeded, fullPath, cancellationToken);
    }

    /// <summary>Returns the state of a file.</summary>
    /// <param name="path">The path of the file.</param>
    /// <returns>The state, the same one for each test that uses that path.</returns>
    private static ActualFile At(string path) => Files.GetOrAdd(Path.GetFullPath(path), static fullPath => new ActualFile(fullPath));

    /// <summary>Reads when this process started.</summary>
    /// <returns>The moment (UTC).</returns>
    private static DateTime ReadStart()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime();
    }

    /// <summary>Notes that a test failed and needs the file.</summary>
    /// <param name="test">The ID of the test.</param>
    private void NoteFailed(string? test)
    {
        lock (_gate)
            _failed.Add(test);
    }

    /// <summary>Notes the write time of the file, which tells it apart from one that another process writes later.</summary>
    private void NoteWritten()
    {
        lock (_gate)
            _written = File.GetLastWriteTimeUtc(_path);
    }

    /// <summary>Notes that a test passed. An unknown one can be any test, so what that wrote stays.</summary>
    /// <param name="test">The ID of the test.</param>
    private void NotePassed(string? test)
    {
        if (test is null)
            return;
        lock (_gate)
            _failed.Remove(test);
    }

    /// <summary>Deletes the file when it is of an earlier run, or when this process wrote it last and each test that failed on
    /// it passed since.</summary>
    private void DeleteUnlessNeeded()
    {
        lock (_gate)
        {
            if (_failed.Count > 0)
                return;
            var written = File.GetLastWriteTimeUtc(_path);
            if (written < Started || written == _written)
                File.Delete(_path);
        }
    }
}
