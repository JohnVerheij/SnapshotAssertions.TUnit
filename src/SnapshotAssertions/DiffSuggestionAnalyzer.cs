using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SnapshotAssertions;

/// <summary>
/// Scans the rendered diff from a snapshot mismatch for known volatile patterns
/// (GUID, GUID N-format, ISO 8601 timestamp, Unix epoch milliseconds, elapsed ms) and
/// surfaces <see cref="DiffSuggestion"/> entries recommending applicable built-in
/// scrubbers. Pure: no IO.
/// </summary>
/// <remarks>
/// <para>Of the values of a pattern on the lines that differ, those count that the other side does not have, not on a
/// matching line either, each occurrence. When the actual side has no such value, and both sides have as many values, they are
/// compared in their order: those that differ from the one in the same place count, so two elapsed times that swapped places
/// do. A GUID that did not change itself therefore does not count, not even on a line that differs, as long as those lines
/// have the same GUIDs in the same order.</para>
/// <para>The result list is sorted by <see cref="DiffSuggestion.Count"/> descending,
/// stable secondary ordering by pattern declaration order. Patterns with zero hits are
/// omitted. Callers that want to cap the suggestion list at a maximum count (e.g. the
/// top 3 + rollup pattern used by <see cref="SnapshotResult.WriteDescription(System.IO.TextWriter)"/>)
/// apply that cap on top of the analyzer output.</para>
/// </remarks>
public static class DiffSuggestionAnalyzer
{
    /// <summary>
    /// Scans <paramref name="diff"/> for the five built-in volatile patterns and returns
    /// matching scrubber recommendations.
    /// </summary>
    /// <param name="diff">A rendered diff string, typically the <see cref="SnapshotResult.Diff"/>
    /// property. A line that begins with <c>-</c> is on the expected side, one with <c>+</c> on the actual side, and one
    /// with a space (a matching line) on both; other lines are skipped. A line the diff leaves out is not seen, so a value
    /// on it can count as one that the other side does not have. A value that is only on the expected side counts too, where
    /// the message of a mismatch, which has the whole texts, suggests nothing for it. May be empty (yields an empty result
    /// list).</param>
    /// <returns>The list of suggestions, sorted by hit count descending. Empty if the diff is
    /// empty, has no differing lines, or no known pattern has a value that differs.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="diff"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<DiffSuggestion> Analyze(string diff)
    {
        ArgumentNullException.ThrowIfNull(diff);

        var sides = new Sides(new(), new(), new(), AreWholeTexts: false);
        foreach (var range in diff.AsSpan().Split('\n'))
        {
            // Only at the line breaks of the renderer: a form feed, for one, is part of a line there.
            var line = diff.AsSpan()[range].TrimEnd('\r');
            if (line.IsEmpty)
                continue;
            if (line[0] is '-')
                AppendLine(sides.Expected, line[1..]);
            else if (line[0] is '+')
                AppendLine(sides.Actual, line[1..]);
            else if (line[0] is ' ')
                AppendLine(sides.Matching, line[1..]);
        }

        return Suggest(sides);
    }

    /// <summary>Scans two whole texts for the values of the five patterns that differ. The lines are compared as
    /// <see cref="LineDiffRenderer"/> does. A pattern with fewer or more values in the actual text, none of them new, gets no
    /// suggestion: a scrubber changes that text only, and the comparison may already have the one for the pattern.</summary>
    /// <param name="expected">The expected text.</param>
    /// <param name="actual">The actual text.</param>
    /// <returns>The suggestions, sorted as <see cref="Analyze"/> says.</returns>
    internal static IReadOnlyList<DiffSuggestion> Compare(string expected, string actual)
    {
        var expectedLines = LineDiffRenderer.SplitLines(expected);
        var actualLines = LineDiffRenderer.SplitLines(actual);
        var sides = new Sides(new(), new(), new(), AreWholeTexts: true);
        for (var i = 0; i < Math.Max(expectedLines.Length, actualLines.Length); i++)
        {
            if (LineDiffRenderer.LinesMatch(expectedLines, actualLines, i))
            {
                AppendLine(sides.Matching, expectedLines[i]);
                continue;
            }

            if (i < expectedLines.Length)
                AppendLine(sides.Expected, expectedLines[i]);
            if (i < actualLines.Length)
                AppendLine(sides.Actual, actualLines[i]);
        }

        return Suggest(sides);
    }

    /// <summary>Adds a line and a line break: no value of a pattern goes over one.</summary>
    /// <param name="lines">The lines so far.</param>
    /// <param name="line">The line.</param>
    private static void AppendLine(StringBuilder lines, ReadOnlySpan<char> line) => lines.Append(line).Append('\n');

    /// <summary>Returns the suggestions for the lines of a comparison.</summary>
    /// <param name="sides">The lines.</param>
    /// <returns>The suggestions, sorted as <see cref="Analyze"/> says.</returns>
    private static DiffSuggestion[] Suggest(Sides sides)
    {
        var results = CollectMatchingCandidates(sides);
        SortByCountDescendingThenDeclarationOrder(results);
        return ProjectToReadOnlyList(results);
    }

    // Ordered candidate list. Declaration order is the secondary sort key when two patterns
    // have the same hit count (preserves Scrubbers.Common's most-specific-first chain order).
    private static (string Name, Regex Regex, string Recommendation)[] GetCandidates() =>
    [
        ("GUID", Scrubbers.GuidPatternRegex, "Consider .WithScrubber(Scrubbers.Guid)"),
        ("GUID (N-format)", Scrubbers.GuidNPatternRegex, "Consider .WithScrubber(Scrubbers.GuidN)"),
        ("ISO 8601 timestamp", Scrubbers.Iso8601PatternRegex, "Consider .WithScrubber(Scrubbers.Iso8601Timestamp)"),
        ("Unix epoch milliseconds", Scrubbers.UnixEpochMillisPatternRegex, "Consider .WithScrubber(Scrubbers.UnixEpochMillis)"),
        ("elapsed-ms value", Scrubbers.ElapsedMsPatternRegex, "Consider .WithScrubber(Scrubbers.ElapsedMs)"),
    ];

    private static List<(DiffSuggestion Suggestion, int Order)> CollectMatchingCandidates(Sides sides)
    {
        var (expected, actual, matching) = (sides.Expected.ToString(), sides.Actual.ToString(), sides.Matching.ToString());
        var candidates = GetCandidates();
        var results = new List<(DiffSuggestion, int)>(candidates.Length);
        for (var i = 0; i < candidates.Length; i++)
        {
            var (name, regex, recommendation) = candidates[i];
            var count = CountDiffering(ValuesOf(regex, expected), ValuesOf(regex, actual), ValuesOf(regex, matching), sides.AreWholeTexts);
            if (count > 0)
            {
                results.Add((new DiffSuggestion(name, count, recommendation), i));
            }
        }
        return results;
    }

    private static void SortByCountDescendingThenDeclarationOrder(List<(DiffSuggestion Suggestion, int Order)> results)
    {
        results.Sort(static (a, b) =>
        {
            var byCount = b.Suggestion.Count.CompareTo(a.Suggestion.Count);
            return byCount is not 0 ? byCount : a.Order.CompareTo(b.Order);
        });
    }

    private static DiffSuggestion[] ProjectToReadOnlyList(List<(DiffSuggestion Suggestion, int Order)> results)
    {
        var ordered = new DiffSuggestion[results.Count];
        for (var i = 0; i < results.Count; i++)
        {
            ordered[i] = results[i].Suggestion;
        }
        return ordered;
    }

    /// <summary>Counts the values of a pattern that differ between the two sides: those that the other side does not have, or,
    /// when the actual side has none of those and both sides have as many values, those that differ in the same place.</summary>
    /// <param name="expected">Those on the lines that only the expected side has.</param>
    /// <param name="actual">Those on the lines that only the actual side has.</param>
    /// <param name="matching">Those on the lines that both have.</param>
    /// <param name="needsActual">Whether the values that only the expected side has need a new one on the actual side to
    /// count.</param>
    /// <returns>The count, of both sides together.</returns>
    private static int CountDiffering(List<string> expected, List<string> actual, List<string> matching, bool needsActual)
    {
        var added = CountMissing(actual, [.. expected, .. matching]);
        if (added is 0 && expected.Count == actual.Count)
            return 2 * expected.Zip(actual).Count(static pair => !string.Equals(pair.First, pair.Second, StringComparison.Ordinal));

        return added is 0 && needsActual ? 0 : added + CountMissing(expected, [.. actual, .. matching]);
    }

    /// <summary>Returns the values of a pattern in a text, in their order.</summary>
    /// <param name="pattern">The pattern.</param>
    /// <param name="text">The text.</param>
    /// <returns>The values.</returns>
    private static List<string> ValuesOf(Regex pattern, string text)
    {
        var values = new List<string>();
        foreach (var match in pattern.EnumerateMatches(text))
            values.Add(text.Substring(match.Index, match.Length));

        return values;
    }

    /// <summary>Counts the values that are not among those of the other side.</summary>
    /// <param name="values">The values.</param>
    /// <param name="others">The other side's values.</param>
    /// <returns>The count.</returns>
    private static int CountMissing(List<string> values, string[] others)
    {
        var known = others.ToHashSet(StringComparer.Ordinal);
        return values.Count(value => !known.Contains(value));
    }

    /// <summary>The lines of a comparison.</summary>
    /// <param name="Expected">Those that only the expected side has.</param>
    /// <param name="Actual">Those that only the actual side has.</param>
    /// <param name="Matching">Those that both have.</param>
    /// <param name="AreWholeTexts">Whether they are all lines of both texts, and not those a diff shows.</param>
    private sealed record Sides(StringBuilder Expected, StringBuilder Actual, StringBuilder Matching, bool AreWholeTexts);
}
