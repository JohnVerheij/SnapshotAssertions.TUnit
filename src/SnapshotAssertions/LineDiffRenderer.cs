using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace SnapshotAssertions;

/// <summary>
/// Renders a simple per-line comparison between two strings for use in assertion failure
/// messages. Output uses unified-diff-style line prefixes (<c>-</c> for expected,
/// <c>+</c> for actual), shows up to three matching lines before and after a difference with the line numbers of the
/// others (a single other line is shown itself), and is truncated to the first 20 differing lines, so that a large
/// snapshot does not produce an overwhelming wall of text.
/// </summary>
/// <remarks>
/// The renderer is intentionally naive: lines are compared in lockstep by position, with no
/// attempt at longest-common-subsequence alignment. For typical snapshot use (PublicApiGenerator
/// output, rendered audit logs) this produces a useful diff. Consumers needing a
/// well-aligned, insertion-aware diff should rely on the <c>.expected.txt</c> /
/// <c>.actual.txt</c> file paths in the failure message and run their preferred external diff
/// tool against the two files.
/// </remarks>
public static class LineDiffRenderer
{
    /// <summary>The maximum number of differing lines emitted before truncation. Matching
    /// (context) lines are not counted toward this limit.</summary>
    public const int MaxDifferingLines = 20;

    /// <summary>The number of matching lines shown before and after a difference.</summary>
    private const int ContextLines = 3;

    /// <summary>Renders a line-by-line diff between <paramref name="expected"/> and <paramref name="actual"/>. A final line
    /// break that both have is not shown as an empty last line. When the texts use other kinds of line endings, or a line that
    /// is the same in the same place has another one, a last line says so and names those of each side, as the lines do not
    /// show them.</summary>
    /// <param name="expected">The expected baseline content.</param>
    /// <param name="actual">The actual content produced by the test.</param>
    /// <returns>A multi-line diff string, with each line prefixed by <c> </c> (context),
    /// <c>-</c> (expected only), or <c>+</c> (actual only). Two or more matching lines that are further than three lines
    /// from a difference are one line with their line numbers (<c>... (lines 1-42 match)</c>). Truncated when the number
    /// of differing lines exceeds <see cref="MaxDifferingLines"/>.</returns>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    public static string Render(string expected, string actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        var expectedLines = SplitLines(expected);
        var actualLines = SplitLines(actual);
        if (expectedLines[^1].Length is 0 && actualLines[^1].Length is 0)
        {
            expectedLines = expectedLines[..^1];
            actualLines = actualLines[..^1];
        }

        var linesDiffer = WriteLines(writer, expectedLines, actualLines, firstLine: 1);
        var (expectedEndings, actualEndings) = (LineEndingsOf(expected), LineEndingsOf(actual));
        if (EndingsDiffer(expectedEndings, actualEndings, i => LinesMatch(expectedLines, actualLines, i)))
            EmitLineEndingHint(writer, expectedEndings, actualEndings, linesDiffer);

        return writer.ToString();
    }

    /// <summary>Renders the same diff for lines that are already split, such as the lines between a document's markers:
    /// each line is shown as it is, and no line-ending hint is added, as the line breaks are not part of the lines.</summary>
    /// <param name="expectedLines">The expected lines.</param>
    /// <param name="actualLines">The actual lines.</param>
    /// <param name="firstLine">The number of the first line, for the line numbers of matching lines that are left
    /// out.</param>
    /// <returns>The diff, truncated like <see cref="Render"/>.</returns>
    internal static string RenderLines(string[] expectedLines, string[] actualLines, int firstLine)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        WriteLines(writer, expectedLines, actualLines, firstLine);
        return writer.ToString();
    }

    /// <summary>Writes the per-line comparison and, when it was cut short, the truncation footer.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="expectedLines">The expected lines.</param>
    /// <param name="actualLines">The actual lines.</param>
    /// <param name="firstLine">The number of the first line.</param>
    /// <returns>Whether a line differs.</returns>
    private static bool WriteLines(StringWriter writer, string[] expectedLines, string[] actualLines, int firstLine)
    {
        var state = new DiffState();
        var matchingFrom = 0;
        var max = Math.Max(expectedLines.Length, actualLines.Length);
        for (var i = 0; i < max; i++)
        {
            if (LinesMatch(expectedLines, actualLines, i))
                continue;

            if (!state.Truncated)
                WriteMatchingLines(writer, expectedLines, matchingFrom, i, state.DifferingEmitted < MaxDifferingLines, firstLine);
            EmitDifference(writer, expectedLines, actualLines, i, ref state);
            matchingFrom = i + 1;
        }

        if (state.Truncated)
            EmitTruncationFooter(writer, state.TotalDiffering);
        else
            WriteMatchingLines(writer, expectedLines, matchingFrom, max, differenceFollows: false, firstLine);
        return state.TotalDiffering > 0;
    }

    /// <summary>Returns whether both sides have a line and the two are equal.</summary>
    /// <param name="expectedLines">The expected lines.</param>
    /// <param name="actualLines">The actual lines.</param>
    /// <param name="i">The line's index.</param>
    /// <returns><see langword="true"/> for a matching line.</returns>
    internal static bool LinesMatch(string[] expectedLines, string[] actualLines, int i)
        => i < expectedLines.Length && i < actualLines.Length && string.Equals(expectedLines[i], actualLines[i], StringComparison.Ordinal);

    /// <summary>Writes a run of matching lines: those within <see cref="ContextLines"/> of a shown difference, and one line
    /// with the numbers of the others. One line is not left out, as the line that says so is as long.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="lines">The expected lines.</param>
    /// <param name="from">The index of the first line of the run; above 0, a difference precedes it.</param>
    /// <param name="to">The index after its last line.</param>
    /// <param name="differenceFollows">Whether a difference that is shown follows it.</param>
    /// <param name="firstLine">The number of the first line of the text.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "MA0045:Do not use blocking calls in a sync method (need to make calling method async)", Justification = "TextWriter writes are dispatched against an in-memory StringWriter; no IO occurs and making the helper async would propagate Task-returning signatures with no benefit.")]
    private static void WriteMatchingLines(StringWriter writer, string[] lines, int from, int to, bool differenceFollows, int firstLine)
    {
        var hiddenFrom = from > 0 ? from + ContextLines : from;
        var hiddenTo = differenceFollows ? to - ContextLines : to;
        if (hiddenTo - hiddenFrom < 2)
        {
            hiddenFrom = to;
            hiddenTo = to;
        }

        for (var i = from; i < hiddenFrom; i++)
            WriteLine(writer, ' ', lines[i]);
        if (hiddenTo > hiddenFrom)
            writer.WriteLine(string.Format(CultureInfo.InvariantCulture, "... (lines {0}-{1} match)", firstLine + hiddenFrom, firstLine + hiddenTo - 1));
        for (var i = hiddenTo; i < to; i++)
            WriteLine(writer, ' ', lines[i]);
    }

    /// <summary>Counts a difference and writes its lines while the limit allows it: each write checks the limit, so that a
    /// replaced line (one <c>-</c> and one <c>+</c> line) cannot go over it by one.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="expectedLines">The expected lines.</param>
    /// <param name="actualLines">The actual lines.</param>
    /// <param name="i">The line's index.</param>
    /// <param name="state">The state so far.</param>
    private static void EmitDifference(StringWriter writer, string[] expectedLines, string[] actualLines, int i, ref DiffState state)
    {
        var hasExpected = i < expectedLines.Length;
        var hasActual = i < actualLines.Length;
        state.TotalDiffering += hasExpected ? 1 : 0;
        state.TotalDiffering += hasActual ? 1 : 0;
        if (state.Truncated || (hasExpected && !TryEmitDifferingLine(writer, '-', expectedLines[i], ref state)))
            return;
        if (hasActual)
            TryEmitDifferingLine(writer, '+', actualLines[i], ref state);
    }

    private static bool TryEmitDifferingLine(StringWriter writer, char prefix, string content, ref DiffState state)
    {
        if (state.DifferingEmitted >= MaxDifferingLines)
        {
            state.Truncated = true;
            return false;
        }
        WriteLine(writer, prefix, content);
        state.DifferingEmitted++;
        return true;
    }

    // The diff renderer is intentionally synchronous: callers pass an in-memory StringWriter
    // (the implementation in Render and the standard consumer pattern), there is no IO behind
    // the TextWriter. Meziantou MA0045 fires generically on TextWriter.Write / .WriteLine
    // without inspecting the underlying writer; the async variants would force the method
    // signature to Task-returning for zero IO benefit. Suppress at the methods that emit
    // small literal fragments.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "MA0045:Do not use blocking calls in a sync method (need to make calling method async)", Justification = "TextWriter writes are dispatched against an in-memory StringWriter; no IO occurs and making the helper async would propagate Task-returning signatures with no benefit.")]
    private static void EmitTruncationFooter(TextWriter writer, int totalDiffering)
    {
        writer.Write("... (truncated; ");
        writer.Write(totalDiffering.ToString(CultureInfo.InvariantCulture));
        writer.Write(" differing line(s) in total, showing first ");
        writer.Write(MaxDifferingLines.ToString(CultureInfo.InvariantCulture));
        writer.WriteLine(")");
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "MA0045:Do not use blocking calls in a sync method (need to make calling method async)", Justification = "TextWriter writes are dispatched against an in-memory StringWriter; no IO occurs and making the helper async would propagate Task-returning signatures with no benefit.")]
    private static void WriteLine(TextWriter writer, char prefix, string content)
    {
        writer.Write(prefix);
        writer.WriteLine(content);
    }

    /// <summary>Writes what the diff cannot show, as its lines have no line endings: that those are the only difference, or
    /// that they differ besides the lines. It names the endings of each side.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="expected">The endings of the expected text.</param>
    /// <param name="actual">The endings of the actual text, which are other ones.</param>
    /// <param name="linesDiffer">Whether a line differs too.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "MA0045:Do not use blocking calls in a sync method (need to make calling method async)", Justification = "TextWriter writes are dispatched against an in-memory StringWriter; no IO occurs and making the helper async would propagate Task-returning signatures with no benefit.")]
    private static void EmitLineEndingHint(TextWriter writer, List<string> expected, List<string> actual, bool linesDiffer)
    {
        writer.Write(linesDiffer
            ? "(the line endings differ too, which the line view does not show. expected: "
            : "(no per-line differences: the content differs only in line endings, which the line view does not show. expected: ");
        writer.Write(Describe(expected));
        writer.Write(", actual: ");
        writer.Write(Describe(actual));
        writer.WriteLine(". A snapshot compares them only under LineEndingMode = Ordinal: leave LineEndingMode at its default (NormalizeToLF) to ignore them, or enforce one ending with a .gitattributes 'eol=lf' rule.)");
    }

    /// <summary>Whether the line endings of two texts differ: in their kinds, or on a line that both have in the same place. A
    /// text of one line without an ending has none to compare.</summary>
    /// <param name="expected">The endings of the expected text.</param>
    /// <param name="actual">The endings of the actual text.</param>
    /// <param name="isTheSameLine">Whether both texts have the same line in a place, by its index.</param>
    /// <returns>Whether they do.</returns>
    private static bool EndingsDiffer(List<string> expected, List<string> actual, Func<int, bool> isTheSameLine)
        => expected.Count > 0 && actual.Count > 0
            && (!string.Equals(Describe(expected), Describe(actual), StringComparison.Ordinal)
                || Enumerable.Range(0, Math.Min(expected.Count, actual.Count)).Any(i => !string.Equals(expected[i], actual[i], StringComparison.Ordinal) && isTheSameLine(i)));

    /// <summary>Names the line endings of a text.</summary>
    /// <param name="endings">The ending of each line; at least one.</param>
    /// <returns>The name.</returns>
    private static string Describe(List<string> endings)
        => endings.TrueForAll(ending => string.Equals(ending, endings[0], StringComparison.Ordinal)) ? endings[0] : "mixed line endings";

    /// <summary>Returns the ending of each line of a text that has one. A CR and an LF after it are one ending.</summary>
    /// <param name="content">The text.</param>
    /// <returns>The endings: <c>CRLF</c>, <c>LF</c> or <c>CR</c>.</returns>
    private static List<string> LineEndingsOf(string content)
    {
        var endings = new List<string>();
        for (var i = 0; i < content.Length; i++)
        {
            if (content[i] is '\n')
                endings.Add(i > 0 && content[i - 1] is '\r' ? "CRLF" : "LF");
            else if (content[i] is '\r' && (i + 1 == content.Length || content[i + 1] is not '\n'))
                endings.Add("CR");
        }

        return endings;
    }

    /// <summary>Splits a text at its line breaks: CRLF, LF and CR.</summary>
    /// <param name="content">The text.</param>
    /// <returns>The lines; the last one is empty when the text ends in a line break.</returns>
    internal static string[] SplitLines(string content)
        => content.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);

    [StructLayout(LayoutKind.Auto)]
    private struct DiffState
    {
        public int DifferingEmitted;
        public int TotalDiffering;
        public bool Truncated;
    }
}
