using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace SnapshotAssertions;

/// <summary>
/// Renders the lines that differ between two strings for use in assertion failure
/// messages. Output uses unified-diff-style line prefixes (<c>-</c> for expected,
/// <c>+</c> for actual), shows up to three matching lines before and after a difference with the line numbers of the
/// others (a single other line is shown itself), and is truncated to the first 20 differing lines, so that a large
/// snapshot does not produce an overwhelming wall of text.
/// </summary>
/// <remarks>
/// An added or removed line is one difference: the lines after it still match. When more than 1,000 lines in total have to
/// be removed and added, the lines are compared by their place instead, apart from the same lines at the start and the end.
/// </remarks>
public static class LineDiffRenderer
{
    /// <summary>The maximum number of differing lines emitted before truncation. Matching
    /// (context) lines are not counted toward this limit.</summary>
    public const int MaxDifferingLines = 20;

    /// <summary>The number of matching lines shown before and after a difference.</summary>
    private const int ContextLines = 3;

    /// <summary>Renders the lines that differ between <paramref name="expected"/> and <paramref name="actual"/>. A final line
    /// break that both have is not shown as an empty last line. When the texts use other kinds of line endings, or a matching
    /// line has another one, a last line says so and names those of each side, as the lines do not show them.</summary>
    /// <param name="expected">The expected baseline content.</param>
    /// <param name="actual">The actual content produced by the test.</param>
    /// <returns>A multi-line diff string, with each line prefixed by <c> </c> (context),
    /// <c>-</c> (expected only), or <c>+</c> (actual only). Lines that were replaced by as many others come in pairs; with
    /// more or fewer others the expected ones come first, unless they do not all fit. Two or more matching lines that are
    /// further than three lines from a difference are one line with their line numbers in the expected text
    /// (<c>... (lines 1-42 match)</c>). Truncated when the number of differing lines exceeds
    /// <see cref="MaxDifferingLines"/>.</returns>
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

        var differences = LineAlignment.Compare(expectedLines, actualLines);
        WriteLines(writer, expectedLines, actualLines, differences, firstLine: 1);
        var (expectedEndings, actualEndings) = (LineEndingsOf(expected), LineEndingsOf(actual));
        if (EndingsDiffer(expectedEndings, actualEndings, LineAlignment.SameLines(differences, expectedLines.Length)))
            EmitLineEndingHint(writer, expectedEndings, actualEndings, linesDiffer: differences.Count > 0);

        return writer.ToString();
    }

    /// <summary>Renders the same diff for lines that are already split, such as the lines between a document's markers:
    /// each line is shown as it is, and no line-ending hint is added, as the line breaks are not part of the lines.</summary>
    /// <param name="expectedLines">The expected lines.</param>
    /// <param name="actualLines">The actual lines.</param>
    /// <param name="firstLine">The number of the first expected line, for the line numbers of matching lines that are left
    /// out.</param>
    /// <returns>The diff, truncated like <see cref="Render"/>.</returns>
    internal static string RenderLines(string[] expectedLines, string[] actualLines, int firstLine)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        WriteLines(writer, expectedLines, actualLines, LineAlignment.Compare(expectedLines, actualLines), firstLine);
        return writer.ToString();
    }

    /// <summary>Writes the differences with the matching lines around them and, when they were cut short, the truncation
    /// footer.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="expectedLines">The expected lines.</param>
    /// <param name="actualLines">The actual lines.</param>
    /// <param name="differences">The parts in which they differ.</param>
    /// <param name="firstLine">The number of the first expected line.</param>
    private static void WriteLines(StringWriter writer, string[] expectedLines, string[] actualLines, List<LineDifference> differences, int firstLine)
    {
        var state = new DiffState();
        var matching = new MatchingLines(0, 0, AfterDifference: false, BeforeDifference: true);
        foreach (var difference in differences)
        {
            matching = matching with { To = difference.ExpectedFrom, BeforeDifference = state.DifferingEmitted < MaxDifferingLines };
            if (!state.Truncated)
                WriteMatchingLines(writer, expectedLines, matching, firstLine);
            EmitDifference(writer, expectedLines, actualLines, difference, ref state);
            matching = matching with { From = difference.ExpectedTo, AfterDifference = true };
        }

        if (state.Truncated)
            EmitTruncationFooter(writer, state.TotalDiffering);
        else
            WriteMatchingLines(writer, expectedLines, matching with { To = expectedLines.Length, BeforeDifference = false }, firstLine);
    }

    /// <summary>Writes a run of matching lines: those within <see cref="ContextLines"/> of a shown difference, and one line
    /// with the numbers of the others. One line is not left out, as the line that says so is as long.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="lines">The expected lines.</param>
    /// <param name="run">The run.</param>
    /// <param name="firstLine">The number of the first line of the text.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "MA0045:Do not use blocking calls in a sync method (need to make calling method async)", Justification = "TextWriter writes are dispatched against an in-memory StringWriter; no IO occurs and making the helper async would propagate Task-returning signatures with no benefit.")]
    private static void WriteMatchingLines(StringWriter writer, string[] lines, MatchingLines run, int firstLine)
    {
        var hiddenFrom = run.AfterDifference ? run.From + ContextLines : run.From;
        var hiddenTo = run.BeforeDifference ? run.To - ContextLines : run.To;
        if (hiddenTo - hiddenFrom < 2)
        {
            hiddenFrom = run.To;
            hiddenTo = run.To;
        }

        for (var i = run.From; i < hiddenFrom; i++)
            WriteLine(writer, ' ', lines[i]);
        if (hiddenTo > hiddenFrom)
            writer.WriteLine(string.Format(CultureInfo.InvariantCulture, "... (lines {0}-{1} match)", firstLine + hiddenFrom, firstLine + hiddenTo - 1));
        for (var i = hiddenTo; i < run.To; i++)
            WriteLine(writer, ' ', lines[i]);
    }

    /// <summary>Counts the lines of a difference and writes them while the limit allows it. When as many lines came in the place
    /// of others, each one is followed by the one in its place, and so are the lines of a difference that is cut short, so that
    /// it shows lines of both sides when two or more still fit. Otherwise the expected lines come first.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="expectedLines">The expected lines.</param>
    /// <param name="actualLines">The actual lines.</param>
    /// <param name="difference">The difference.</param>
    /// <param name="state">The state so far.</param>
    private static void EmitDifference(StringWriter writer, string[] expectedLines, string[] actualLines, LineDifference difference, ref DiffState state)
    {
        var count = difference.ExpectedCount + difference.ActualCount;
        state.TotalDiffering += count;
        var inPairs = difference.ExpectedCount == difference.ActualCount || count > MaxDifferingLines - state.DifferingEmitted;
        var firstActual = inPairs ? 0 : difference.ExpectedCount;
        for (var i = 0; i < count && !state.Truncated; i++)
        {
            if (i < difference.ExpectedCount)
                EmitDifferingLine(writer, '-', expectedLines[difference.ExpectedFrom + i], ref state);
            if (i >= firstActual && i - firstActual < difference.ActualCount)
                EmitDifferingLine(writer, '+', actualLines[difference.ActualFrom + i - firstActual], ref state);
        }
    }

    /// <summary>Writes a differing line, unless the limit is reached. Each line checks it, so that a pair cannot go over it by
    /// one.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="prefix">The side of the line.</param>
    /// <param name="content">The line.</param>
    /// <param name="state">The state so far.</param>
    private static void EmitDifferingLine(StringWriter writer, char prefix, string content, ref DiffState state)
    {
        if (state.DifferingEmitted >= MaxDifferingLines)
        {
            state.Truncated = true;
            return;
        }

        WriteLine(writer, prefix, content);
        state.DifferingEmitted++;
    }

    /// <summary>Writes that the diff was cut short, and how many lines differ.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="totalDiffering">The number of lines, also those that are not shown.</param>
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

    /// <summary>Writes a line of the diff.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="prefix">What stands before it.</param>
    /// <param name="content">The line.</param>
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

    /// <summary>Whether the line endings of two texts differ: in their kinds, or on a line that both have. A text of one line
    /// without an ending has none to compare.</summary>
    /// <param name="expected">The endings of the expected text.</param>
    /// <param name="actual">The endings of the actual text.</param>
    /// <param name="sameLines">The lines that both texts have, by their index in each.</param>
    /// <returns>Whether they do.</returns>
    private static bool EndingsDiffer(List<string> expected, List<string> actual, IEnumerable<(int Expected, int Actual)> sameLines)
        => expected.Count > 0 && actual.Count > 0
            && (!string.Equals(Describe(expected), Describe(actual), StringComparison.Ordinal)
                || sameLines.Any(line => line.Expected < expected.Count && line.Actual < actual.Count
                    && !string.Equals(expected[line.Expected], actual[line.Actual], StringComparison.Ordinal)));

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

    /// <summary>A run of matching lines.</summary>
    /// <param name="From">The index of its first line.</param>
    /// <param name="To">The index after its last line.</param>
    /// <param name="AfterDifference">Whether it follows a difference.</param>
    /// <param name="BeforeDifference">Whether a difference that is shown follows it.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct MatchingLines(int From, int To, bool AfterDifference, bool BeforeDifference);

    /// <summary>What was written so far.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct DiffState
    {
        /// <summary>How many differing lines were written.</summary>
        public int DifferingEmitted;

        /// <summary>How many lines differ, also those that were not written.</summary>
        public int TotalDiffering;

        /// <summary>Whether a differing line was left out.</summary>
        public bool Truncated;
    }
}
