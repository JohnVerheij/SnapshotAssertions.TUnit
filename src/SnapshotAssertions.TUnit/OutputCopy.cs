using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.TUnit;

/// <summary>
/// The copy of an accepted baseline in the test output directory, which a normal run reads. A build makes it; accept mode
/// brings it up to date as well, so that the next run without a build (<c>dotnet test --no-build</c>) passes. It is copied
/// from the project's file as the build does it, with the bytes, access mode and time of that file, but never read-only, and
/// not from the text of this evaluation: another evaluation with the same name can have accepted a later one.
/// </summary>
/// <param name="baselinePath">The accepted baseline in the project.</param>
/// <param name="copy">The files in the test output directory.</param>
/// <param name="move">Moves the temporary file over the copy, or a stand-in in tests.</param>
internal sealed class OutputCopy(string baselinePath, SnapshotPaths copy, Action<string, string> move)
{
    /// <summary>How often reading or writing may fail: for about one to two seconds, as other file access in accept mode.</summary>
    internal const int MaxFailures = 50;

    private const int RetryDelayMilliseconds = 20;

    /// <summary>
    /// Brings the copy up to date. One that cannot be read or written, such as a read-only file on Windows, is left as it is:
    /// the baseline itself is accepted.
    /// </summary>
    /// <param name="baselinePath">The accepted baseline in the project.</param>
    /// <param name="copy">The files in the test output directory.</param>
    /// <param name="cancellationToken">A token to cancel the update.</param>
    /// <returns>A task that completes when the copy is up to date or was left as it is.</returns>
    internal static Task UpdateAsync(string baselinePath, SnapshotPaths copy, CancellationToken cancellationToken)
        => new OutputCopy(baselinePath, copy, static (source, target) => File.Move(source, target, overwrite: true)).UpdateAsync(cancellationToken);

    /// <summary>
    /// Copies the baseline until the copy is the same. The check after each copy is what makes evaluations that accept one
    /// name at the same time end with the project's text, also in two processes: whoever replaces the copy last sees whether
    /// the baseline is a later one. So only failures are counted, and no copy is the last one without that check; one more is
    /// needed only when yet another evaluation accepted a text meanwhile.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the update.</param>
    /// <returns>A task that completes when the copy is up to date or was left as it is.</returns>
    internal async Task UpdateAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        while (failures < MaxFailures)
        {
            try
            {
                if (await IsUpToDateAsync(cancellationToken).ConfigureAwait(false))
                {
                    File.Delete(copy.ActualFilePath);
                    return;
                }

                Replace();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Another evaluation has one of the files open, or the copy cannot be written at all.
                failures++;
                await Task.Delay(TimeSpan.FromMilliseconds(RetryDelayMilliseconds), TimeProvider.System, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Copies the baseline to a temporary file and moves that over the copy, so that no one reads half a file.</summary>
    private void Replace()
    {
        var directory = Path.GetDirectoryName(copy.ExpectedFilePath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Join(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(baselinePath, temporaryPath);

            // A read-only copy would make the next build fail, and on Windows it could not be deleted here either.
            _ = new FileInfo(temporaryPath) { IsReadOnly = false };
            move(temporaryPath, copy.ExpectedFilePath);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    /// <summary>Returns whether the copy holds the bytes of the baseline.</summary>
    /// <param name="cancellationToken">A token to cancel the reads.</param>
    /// <returns><see langword="true"/> when both files are the same.</returns>
    private async Task<bool> IsUpToDateAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(copy.ExpectedFilePath))
            return false;

        var copied = await ReadAsync(copy.ExpectedFilePath, cancellationToken).ConfigureAwait(false);
        var baseline = await ReadAsync(baselinePath, cancellationToken).ConfigureAwait(false);
        return copied.AsSpan().SequenceEqual(baseline);
    }

    /// <summary>Reads a file, sharing it with every other use, so that another evaluation can replace it meanwhile.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>Its bytes.</returns>
    private static async Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            return buffer.ToArray();
        }
    }
}
