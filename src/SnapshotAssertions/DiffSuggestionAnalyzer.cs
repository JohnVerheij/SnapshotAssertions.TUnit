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
/// <para>The values of a pattern are compared in their order. When both sides have as many of them, those that differ from
/// the one in the same place on the other side count, so two elapsed times that swapped places do. When one side has more
/// than the other, the values that the other side does not have count, each occurrence. So a GUID that did not change
/// itself does not count, not even on a line that differs.</para>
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
    /// on it can count as one that the other side does not have. May be empty (yields an empty result list).</param>
    /// <returns>The list of suggestions, sorted by hit count descending. Empty if the diff is
    /// empty, has no differing lines, or no known pattern has a value that differs.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="diff"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<DiffSuggestion> Analyze(string diff)
    {
        ArgumentNullException.ThrowIfNull(diff);

        var expected = new StringBuilder();
        var actual = new StringBuilder();
        foreach (var range in diff.AsSpan().Split('\n'))
        {
            // Only at the line breaks of the renderer: a form feed, for one, is part of a line there.
            var line = diff.AsSpan()[range].TrimEnd('\r');
            if (line.IsEmpty)
                continue;
            if (line[0] is '-' or ' ')
                expected.Append(line[1..]).Append('\n');
            if (line[0] is '+' or ' ')
                actual.Append(line[1..]).Append('\n');
        }

        return Compare(expected.ToString(), actual.ToString());
    }

    /// <summary>Scans two whole texts for the values of the five patterns that differ.</summary>
    /// <param name="expected">The expected text.</param>
    /// <param name="actual">The actual text.</param>
    /// <returns>The suggestions, sorted as <see cref="Analyze"/> says.</returns>
    internal static IReadOnlyList<DiffSuggestion> Compare(string expected, string actual)
    {
        var results = CollectMatchingCandidates(expected, actual);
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

    private static List<(DiffSuggestion Suggestion, int Order)> CollectMatchingCandidates(string expected, string actual)
    {
        var candidates = GetCandidates();
        var results = new List<(DiffSuggestion, int)>(candidates.Length);
        for (var i = 0; i < candidates.Length; i++)
        {
            var (name, regex, recommendation) = candidates[i];
            var count = CountDiffering(regex, expected, actual);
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

    /// <summary>Counts the values of a pattern that differ between two texts: in the same place when both have as many, and
    /// otherwise those that the other text does not have.</summary>
    /// <param name="pattern">The pattern.</param>
    /// <param name="expected">The expected text.</param>
    /// <param name="actual">The actual text.</param>
    /// <returns>The count, of both texts together.</returns>
    private static int CountDiffering(Regex pattern, string expected, string actual)
    {
        var expectedValues = ValuesOf(pattern, expected);
        var actualValues = ValuesOf(pattern, actual);
        return expectedValues.Count == actualValues.Count
            ? 2 * expectedValues.Zip(actualValues).Count(static pair => !string.Equals(pair.First, pair.Second, StringComparison.Ordinal))
            : CountMissing(expectedValues, actualValues) + CountMissing(actualValues, expectedValues);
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

    /// <summary>Counts the values that are not among those of the other text.</summary>
    /// <param name="values">The values.</param>
    /// <param name="others">The other text's values.</param>
    /// <returns>The count.</returns>
    private static int CountMissing(List<string> values, List<string> others)
    {
        var known = others.ToHashSet(StringComparer.Ordinal);
        return values.Count(value => !known.Contains(value));
    }
}
