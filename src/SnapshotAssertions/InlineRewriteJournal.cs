using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// What accept mode did to one source file since the text a build compiled, shared by every test process of that build
/// (such as the runs of the target frameworks of one <c>dotnet test</c>) through a file next to the source file's lock
/// file: the compiled text's checksum (a copy of that text is kept next to the journal) and the checksum of the file after
/// the last rewrite. A process whose build compiled that text, and that finds the file with that last checksum, finds a
/// call by its place among the calls of the compiled text. Read and written only under the source file's gate.
/// </summary>
internal sealed class InlineRewriteJournal
{
    /// <summary>The first line of a journal file, with its format version.</summary>
    private const string Header = "SnapshotAssertions inline rewrite journal 4";

    /// <summary>Initializes a journal.</summary>
    /// <param name="baseChecksum">The checksum of the compiled text it starts from.</param>
    /// <param name="checksum">The checksum of the file now.</param>
    /// <param name="isNew">Whether its copy of the compiled text must still be written.</param>
    internal InlineRewriteJournal(string baseChecksum, string checksum, bool isNew)
    {
        BaseChecksum = baseChecksum;
        Checksum = checksum;
        IsNew = isNew;
    }

    /// <summary>The checksum of the compiled text the rewrites start from.</summary>
    internal string BaseChecksum { get; }

    /// <summary>The checksum of the file after the last rewrite.</summary>
    internal string Checksum { get; set; }

    /// <summary>Whether the copy of the compiled text must still be written.</summary>
    internal bool IsNew { get; private set; }

    /// <summary>Returns the path of the copy of the compiled text kept next to a journal file.</summary>
    /// <param name="journalPath">The journal file.</param>
    /// <returns>The copy's path.</returns>
    internal static string BasePath(string journalPath) => journalPath + ".base";

    /// <summary>Reads a journal file.</summary>
    /// <param name="path">The journal file.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The journal, or <see langword="null"/> when the file does not exist or is not a whole journal.</returns>
    internal static async Task<InlineRewriteJournal?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return null;

        var lines = await File.ReadAllLinesAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        return lines.Length is 3 && string.Equals(lines[0], Header, StringComparison.Ordinal)
            && TryValue(lines[1], "base ", out var baseChecksum) && TryValue(lines[2], "checksum ", out var checksum)
            ? new InlineRewriteJournal(baseChecksum, checksum, isNew: false)
            : null;
    }

    /// <summary>Writes the copy of the compiled text, when the journal is new, through a temporary file.</summary>
    /// <param name="path">The journal file.</param>
    /// <param name="compiledText">The compiled text's bytes.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the copy is written.</returns>
    internal async Task WriteBaseAsync(string path, byte[] compiledText, CancellationToken cancellationToken)
    {
        if (!IsNew)
            return;

        await DocumentBlockEvaluator.WriteAtomicAsync(BasePath(path), compiledText, cancellationToken).ConfigureAwait(false);
        IsNew = false;
    }

    /// <summary>Writes the journal file through a temporary file, so that a reader never sees it half written.</summary>
    /// <param name="path">The journal file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the journal is written.</returns>
    internal Task WriteAsync(string path, CancellationToken cancellationToken)
    {
        var text = Header + "\nbase " + BaseChecksum + "\nchecksum " + Checksum + "\n";
        return DocumentBlockEvaluator.WriteAtomicAsync(path, Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    /// <summary>Reads the value of a <c>name value</c> line.</summary>
    /// <param name="line">The line.</param>
    /// <param name="prefix">The name and its space.</param>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when the line has the name and a value.</returns>
    private static bool TryValue(string line, string prefix, out string value)
    {
        value = line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..] : string.Empty;
        return value.Length > 0;
    }
}
