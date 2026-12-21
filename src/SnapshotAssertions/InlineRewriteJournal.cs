using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// The rewrites accept mode made to one source file in this run, shared by every test process (such as the runs of the
/// target frameworks of one <c>dotnet test</c>) through a file next to the source file's lock file: when the journal
/// started, the recorded line and line-count change of each rewrite, and a hash of the source text after the last one.
/// A process that finds the source text with that hash, and a journal started after its build, can move a recorded line
/// by every rewrite above it, whichever process made it. Read and written only under the source file's gate.
/// </summary>
internal sealed class InlineRewriteJournal
{
    /// <summary>The first line of a journal file, with its format version.</summary>
    private const string Header = "SnapshotAssertions inline rewrite journal 1";

    /// <summary>Initializes an empty journal.</summary>
    /// <param name="startedUtc">When it started.</param>
    /// <param name="textHash">The hash of the source text it describes.</param>
    internal InlineRewriteJournal(DateTime startedUtc, string textHash)
    {
        StartedUtc = startedUtc;
        TextHash = textHash;
    }

    /// <summary>When the first rewrite of the run started the journal.</summary>
    internal DateTime StartedUtc { get; }

    /// <summary>The recorded line of each rewritten call and the change in the file's line count it made.</summary>
    internal List<(int Line, int Delta)> Shifts { get; } = [];

    /// <summary>The hash of the source text after the last rewrite (<see cref="Hash"/>).</summary>
    internal string TextHash { get; set; }

    /// <summary>Returns the hash of a source text: SHA-256 of its UTF-16 code units, so that it covers every
    /// character.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The hash, as hexadecimal digits.</returns>
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan())));

    /// <summary>Reads a journal file.</summary>
    /// <param name="path">The journal file.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The journal, or <see langword="null"/> when the file does not exist or is not a journal.</returns>
    internal static async Task<InlineRewriteJournal?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return null;

        return Parse(await File.ReadAllLinesAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Parses the lines of a journal file.</summary>
    /// <param name="lines">The lines.</param>
    /// <returns>The journal, or <see langword="null"/> when the lines are not a journal.</returns>
    private static InlineRewriteJournal? Parse(string[] lines)
    {
        if (lines.Length < 3 || !string.Equals(lines[0], Header, StringComparison.Ordinal)
            || !TryValue(lines[1], "started ", out var started) || !long.TryParse(started, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || !TryValue(lines[2], "hash ", out var hash))
        {
            return null;
        }

        var journal = new InlineRewriteJournal(new DateTime(ticks, DateTimeKind.Utc), hash);
        for (var i = 3; i < lines.Length; i++)
        {
            if (!TryShift(lines[i], out var shift))
                return null;
            journal.Shifts.Add(shift);
        }

        return journal;
    }

    /// <summary>Writes the journal file.</summary>
    /// <param name="path">The journal file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the journal is written.</returns>
    internal Task WriteAsync(string path, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder()
            .Append(Header).Append('\n')
            .Append(CultureInfo.InvariantCulture, $"started {StartedUtc.Ticks}\n")
            .Append(CultureInfo.InvariantCulture, $"hash {TextHash}\n");
        foreach (var (line, delta) in Shifts)
            builder.Append(CultureInfo.InvariantCulture, $"{line} {delta}\n");
        return File.WriteAllTextAsync(path, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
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

    /// <summary>Reads a <c>line delta</c> line.</summary>
    /// <param name="text">The line.</param>
    /// <param name="shift">The shift.</param>
    /// <returns><see langword="true"/> when the line is a shift.</returns>
    private static bool TryShift(string text, out (int Line, int Delta) shift)
    {
        shift = default;
        var space = text.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0
            || !int.TryParse(text.AsSpan(0, space), NumberStyles.None, CultureInfo.InvariantCulture, out var line)
            || !int.TryParse(text.AsSpan(space + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var delta))
        {
            return false;
        }

        shift = (line, delta);
        return true;
    }
}
