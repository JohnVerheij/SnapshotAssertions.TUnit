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
/// file: the compiled text's checksum it starts from, the recorded line and line-count change of each rewrite, the calls a
/// process passed with their compiled value, and the checksum of the file after the last rewrite. A process whose build
/// compiled that text, and that finds the file with that last checksum, can move a recorded line by every rewrite above
/// it, whichever process made it. Read and written only under the source file's gate.
/// </summary>
internal sealed class InlineRewriteJournal
{
    /// <summary>The first line of a journal file, with its format version.</summary>
    private const string Header = "SnapshotAssertions inline rewrite journal 2";

    /// <summary>Initializes a journal of no rewrites.</summary>
    /// <param name="baseChecksum">The checksum of the compiled text it starts from.</param>
    /// <param name="checksum">The checksum of the file now.</param>
    internal InlineRewriteJournal(string baseChecksum, string checksum)
    {
        BaseChecksum = baseChecksum;
        Checksum = checksum;
    }

    /// <summary>The checksum of the compiled text the rewrites start from.</summary>
    internal string BaseChecksum { get; }

    /// <summary>The recorded line of each rewritten call and the change in the file's line count it made.</summary>
    internal List<(int Line, int Delta)> Shifts { get; } = [];

    /// <summary>The calls a process passed with their compiled value (<see cref="CallKey"/>), which no rewrite may
    /// change.</summary>
    internal HashSet<string> Kept { get; } = new(StringComparer.Ordinal);

    /// <summary>The checksum of the file after the last rewrite.</summary>
    internal string Checksum { get; set; }

    /// <summary>Returns the key of a call in <see cref="Kept"/>: its recorded line and a hash of its expected
    /// expression.</summary>
    /// <param name="line">The recorded line.</param>
    /// <param name="expression">The expected expression, or <see langword="null"/> for none.</param>
    /// <returns>The key.</returns>
    internal static string CallKey(int line, string? expression)
    {
        var hash = CompiledSourceChecksums.Of(Encoding.UTF8.GetBytes(expression ?? "\0"))[..16];
        return string.Create(CultureInfo.InvariantCulture, $"{line}:{hash}");
    }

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

    /// <summary>Writes the journal file through a temporary file, so that a reader never sees it half written.</summary>
    /// <param name="path">The journal file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the journal is written.</returns>
    internal Task WriteAsync(string path, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder().Append(Header).Append('\n').Append("base ").Append(BaseChecksum).Append('\n');
        foreach (var (line, delta) in Shifts)
            builder.Append(CultureInfo.InvariantCulture, $"shift {line} {delta}\n");
        foreach (var key in Kept)
            builder.Append("keep ").Append(key).Append('\n');
        builder.Append("checksum ").Append(Checksum).Append('\n');
        return DocumentBlockEvaluator.WriteAtomicAsync(path, Encoding.UTF8.GetBytes(builder.ToString()), cancellationToken);
    }

    /// <summary>Parses the lines of a journal file: the header, the base checksum, shifts and kept calls, and the
    /// checksum as the last line, so that a journal cut short is not one.</summary>
    /// <param name="lines">The lines.</param>
    /// <returns>The journal, or <see langword="null"/> when the lines are not a whole journal.</returns>
    private static InlineRewriteJournal? Parse(string[] lines)
    {
        if (lines.Length < 3 || !string.Equals(lines[0], Header, StringComparison.Ordinal)
            || !TryValue(lines[1], "base ", out var baseChecksum) || !TryValue(lines[^1], "checksum ", out var checksum))
        {
            return null;
        }

        var journal = new InlineRewriteJournal(baseChecksum, checksum);
        for (var i = 2; i < lines.Length - 1; i++)
        {
            if (TryValue(lines[i], "keep ", out var key))
                journal.Kept.Add(key);
            else if (TryShift(lines[i], out var shift))
                journal.Shifts.Add(shift);
            else
                return null;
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

    /// <summary>Reads a <c>shift line delta</c> line.</summary>
    /// <param name="text">The line.</param>
    /// <param name="shift">The shift.</param>
    /// <returns><see langword="true"/> when the line is a shift.</returns>
    private static bool TryShift(string text, out (int Line, int Delta) shift)
    {
        shift = default;
        if (!TryValue(text, "shift ", out var value))
            return false;

        var space = value.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0
            || !int.TryParse(value.AsSpan(0, space), NumberStyles.None, CultureInfo.InvariantCulture, out var line)
            || !int.TryParse(value.AsSpan(space + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var delta))
        {
            return false;
        }

        shift = (line, delta);
        return true;
    }
}
