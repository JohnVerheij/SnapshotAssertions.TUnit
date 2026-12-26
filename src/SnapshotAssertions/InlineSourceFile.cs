using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// Tells whether the source file of an inline snapshot changed since the build, for the message of a failing comparison:
/// the test then still has the expected text of the build, as in a run without a build after accept mode wrote the value
/// into the call.
/// </summary>
internal static class InlineSourceFile
{
    /// <summary>The largest file that is read, 16 MiB. A source file is far smaller, and a failing test should not read a huge
    /// file that is at its path now.</summary>
    internal const int MaxLength = 16 * 1024 * 1024;

    /// <summary>Compares the file with the checksum the compiler recorded for it. A file that is not on this machine, cannot
    /// be read, is larger than <see cref="MaxLength"/>, or has no SHA-256 in the PDBs counts as unchanged: the answer only adds
    /// to a message.</summary>
    /// <param name="recordedPath">The path as <c>[CallerFilePath]</c> recorded it.</param>
    /// <param name="baseDirectory">The folder to search up from for a mapped source path.</param>
    /// <param name="cancellationToken">A token to cancel the reads.</param>
    /// <returns><see langword="true"/> when the file is not the text the build compiled. Other line endings alone are no
    /// change: the tests can run in another checkout than the build, with other Git settings. A file that was compiled with
    /// mixed line endings is the exception: a checksum does not tell which lines had which ending.</returns>
    internal static async Task<bool> ChangedSinceBuildAsync(string recordedPath, string baseDirectory, CancellationToken cancellationToken)
    {
        if (SourcePathResolver.Resolve(recordedPath, baseDirectory) is not { } fullPath)
            return false;
        var recorded = await CompiledSourceChecksums.FindAsync(recordedPath, cancellationToken).ConfigureAwait(false);
        if (recorded is not { State: RecordedChecksumState.Sha256 } compiled)
            return false;

        try
        {
            var bytes = await BaselineReader.ReadAtMostAsync(fullPath, MaxLength, cancellationToken).ConfigureAwait(false);
            return bytes is not null && !IsCompiled(bytes, compiled.Value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether bytes have the checksum of the build, as they are or with all their line endings as LF or as
    /// CRLF.</summary>
    /// <param name="bytes">The bytes of the file.</param>
    /// <param name="checksum">The checksum of the build.</param>
    /// <returns>Whether they have.</returns>
    private static bool IsCompiled(byte[] bytes, string checksum)
    {
        // A file in UTF-16 or UTF-32 is read as that, its byte order mark included. In any other one a line ending is one or
        // two bytes of its own, and Latin-1 maps every byte to one character and back.
        var declared = BaselineReader.Detect(bytes).Encoding;
        var encoding = declared is UTF8Encoding ? Encoding.Latin1 : declared;
        var lf = encoding.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
        return Has(bytes) || Has(encoding.GetBytes(lf)) || Has(encoding.GetBytes(lf.Replace("\n", "\r\n", StringComparison.Ordinal)));

        bool Has(byte[] text) => string.Equals(CompiledSourceChecksums.Of(text), checksum, StringComparison.Ordinal);
    }
}
