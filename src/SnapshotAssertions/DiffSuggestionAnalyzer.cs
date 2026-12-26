using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SnapshotAssertions;

/// <summary>
/// Scans the rendered diff from a snapshot mismatch for known volatile patterns
/// (GUID, GUID N-format, ISO 8601 timestamp, Unix epoch milliseconds, elapsed ms) and
/// surfaces <see cref="DiffSuggestion"/> entries recommending applicable built-in
/// scrubbers. Pure: no IO.
/// </summary>
/// <remarks>
/// <para>A pattern whose values are the same on both sides, in the same order, has no hits, so a GUID that did not change
/// itself does not count, not even on a line that differs or moved. Otherwise the values count that the other side does not
/// have, each occurrence: one that the other side has in another place is left out. When the actual side has no new value, and
/// both sides have as many, those on the lines that differ are compared in their order: the ones that differ from the one in
/// the same place count, so the times of <c>load: 5 ms</c> and <c>save: 7 ms</c> do when they swapped places. A line that only
/// moved is not one that differs, also when it has nothing but a value.</para>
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

        var (expected, actual, expectedChanged, actualChanged) = (new List<string>(), new List<string>(), new List<string>(), new List<string>());
        foreach (var range in diff.AsSpan().Split('\n'))
        {
            // Only at the line breaks of the renderer: a form feed, for one, is part of a line there.
            var line = diff.AsSpan()[range].TrimEnd('\r');
            if (line.IsEmpty)
                continue;
            var text = line[1..].ToString();
            switch (line[0])
            {
                case '-':
                    expected.Add(text);
                    expectedChanged.Add(text);
                    break;
                case '+':
                    actual.Add(text);
                    actualChanged.Add(text);
                    break;
                case ' ':
                    expected.Add(text);
                    actual.Add(text);
                    break;
            }
        }

        return Suggest(new Sides(string.Join('\n', expected), string.Join('\n', actual), expectedChanged, actualChanged, AreWholeTexts: false));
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
        var (expectedChanged, actualChanged) = (new List<string>(), new List<string>());
        foreach (var difference in LineAlignment.Compare(expectedLines, actualLines))
        {
            expectedChanged.AddRange(expectedLines.AsSpan()[difference.ExpectedFrom..difference.ExpectedTo]);
            actualChanged.AddRange(actualLines.AsSpan()[difference.ActualFrom..difference.ActualTo]);
        }

        return Suggest(new Sides(expected, actual, expectedChanged, actualChanged, AreWholeTexts: true));
    }

    /// <summary>Returns the lines of one side that differ, without those that the other side has among its own: they
    /// moved.</summary>
    /// <param name="lines">The lines of the side.</param>
    /// <param name="others">Those of the other side.</param>
    /// <returns>The other lines, with a line break between them: no value of a pattern goes over one.</returns>
    private static string WithoutMoved(List<string> lines, List<string> others)
    {
        var left = others.CountBy(static line => line, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
        var kept = new List<string>();
        foreach (var line in lines)
        {
            if (left.TryGetValue(line, out var count) && count > 0)
                left[line] = count - 1;
            else
                kept.Add(line);
        }

        return string.Join('\n', kept);
    }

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
        var candidates = GetCandidates();
        var results = new List<(DiffSuggestion, int)>(candidates.Length);
        for (var i = 0; i < candidates.Length; i++)
        {
            var (name, regex, recommendation) = candidates[i];
            var count = CountDiffering(regex, sides);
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
    /// when the actual side has none of those and both sides have as many values, those on the lines that differ, and did not
    /// only move, that are not the same in the same place.</summary>
    /// <param name="pattern">The pattern.</param>
    /// <param name="sides">The two sides.</param>
    /// <returns>The count, of both sides together.</returns>
    private static int CountDiffering(Regex pattern, Sides sides)
    {
        var expected = ValuesOf(pattern, sides.Expected);
        var actual = ValuesOf(pattern, sides.Actual);
        if (expected.SequenceEqual(actual, StringComparer.Ordinal))
            return 0;

        var added = CountMissing(actual, expected);
        if (added is 0 && expected.Count == actual.Count)
        {
            var before = ValuesOf(pattern, WithoutMoved(sides.ExpectedChanged, sides.ActualChanged));
            var after = ValuesOf(pattern, WithoutMoved(sides.ActualChanged, sides.ExpectedChanged));
            return 2 * before.Zip(after).Count(static pair => !string.Equals(pair.First, pair.Second, StringComparison.Ordinal));
        }

        // In whole texts a value that only the expected one has is no reason for a scrubber, which changes the actual one.
        return added is 0 && sides.AreWholeTexts ? 0 : added + CountMissing(expected, actual);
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
    private static int CountMissing(List<string> values, List<string> others)
    {
        var known = others.ToHashSet(StringComparer.Ordinal);
        return values.Count(value => !known.Contains(value));
    }

    /// <summary>The two sides of a comparison.</summary>
    /// <param name="Expected">The expected text, or the lines of it that a diff shows.</param>
    /// <param name="Actual">The actual text, or the lines of it that a diff shows.</param>
    /// <param name="ExpectedChanged">The lines that only the expected side has.</param>
    /// <param name="ActualChanged">The lines that only the actual side has.</param>
    /// <param name="AreWholeTexts">Whether the first two are whole texts, and not the lines of a diff.</param>
    private sealed record Sides(string Expected, string Actual, List<string> ExpectedChanged, List<string> ActualChanged, bool AreWholeTexts);
}
