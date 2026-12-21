using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// What accept mode did to one source file since the text a build compiled, shared by every test process of that build
/// (such as the runs of the target frameworks of one <c>dotnet test</c>) through a file next to the source file's lock
/// file: the compiled text's checksum (a copy of that text is kept next to the journal), the calls a process passed with
/// their compiled value, and the checksum of the file after the last rewrite. A process whose build compiled that text,
/// and that finds the file with that last checksum, finds a call by its place among the calls of the compiled text.
/// Read and written only under the source file's gate.
/// </summary>
internal sealed class InlineRewriteJournal
{
    /// <summary>The first line of a journal file, with its format version.</summary>
    private const string Header = "SnapshotAssertions inline rewrite journal 3";

    /// <summary>Initializes a journal of no rewrites.</summary>
    /// <param name="baseChecksum">The checksum of the compiled text it starts from.</param>
    /// <param name="checksum">The checksum of the file now.</param>
    /// <param name="isNew">Whether no journal file holds it yet, so that its copy of the compiled text must be written
    /// with it.</param>
    internal InlineRewriteJournal(string baseChecksum, string checksum, bool isNew)
    {
        BaseChecksum = baseChecksum;
        Checksum = checksum;
        IsNew = isNew;
    }

    /// <summary>The checksum of the compiled text the rewrites start from.</summary>
    internal string BaseChecksum { get; }

    /// <summary>The places (among the calls of the compiled text) of the calls a process passed with their compiled
    /// value, which no rewrite may change.</summary>
    internal HashSet<int> Kept { get; } = [];

    /// <summary>The checksum of the file after the last rewrite.</summary>
    internal string Checksum { get; set; }

    /// <summary>Whether no journal file holds this journal yet.</summary>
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
        return Parse(await File.ReadAllLinesAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Writes the journal file through a temporary file, so that a reader never sees it half written; for a new
    /// journal, first the copy of the compiled text.</summary>
    /// <param name="path">The journal file.</param>
    /// <param name="compiledText">The compiled text's bytes, written as the copy when the journal is new.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the journal is written.</returns>
    internal async Task WriteAsync(string path, byte[] compiledText, CancellationToken cancellationToken)
    {
        if (IsNew)
        {
            await DocumentBlockEvaluator.WriteAtomicAsync(BasePath(path), compiledText, cancellationToken).ConfigureAwait(false);
            IsNew = false;
        }

        var builder = new StringBuilder().Append(Header).Append('\n').Append("base ").Append(BaseChecksum).Append('\n');
        foreach (var place in Kept)
            builder.Append(CultureInfo.InvariantCulture, $"keep {place}\n");
        builder.Append("checksum ").Append(Checksum).Append('\n');
        await DocumentBlockEvaluator.WriteAtomicAsync(path, Encoding.UTF8.GetBytes(builder.ToString()), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Parses the lines of a journal file: the header, the base checksum, kept calls, and the checksum as the
    /// last line, so that a journal cut short is not one.</summary>
    /// <param name="lines">The lines.</param>
    /// <returns>The journal, or <see langword="null"/> when the lines are not a whole journal.</returns>
    private static InlineRewriteJournal? Parse(string[] lines)
    {
        if (lines.Length < 3 || !string.Equals(lines[0], Header, StringComparison.Ordinal)
            || !TryValue(lines[1], "base ", out var baseChecksum) || !TryValue(lines[^1], "checksum ", out var checksum))
        {
            return null;
        }

        var journal = new InlineRewriteJournal(baseChecksum, checksum, isNew: false);
        for (var i = 2; i < lines.Length - 1; i++)
        {
            if (!TryValue(lines[i], "keep ", out var value) || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var place))
                return null;
            journal.Kept.Add(place);
        }

        return journal;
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
