using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SnapshotAssertions;

/// <summary>
/// Renders the scrubber suggestions of a failure description, shared by <see cref="SnapshotResult"/> and
/// <see cref="InlineSnapshotResult"/>.
/// </summary>
internal static class DiffSuggestionWriter
{
    /// <summary>
    /// Top-of-suggestion-list cap. Wider diffs that match many patterns would print one
    /// suggestion block per pattern; the cap keeps the failure message scannable. When
    /// suggestions exceed the cap, the surplus is rolled up into an "and N more"
    /// summary line that points consumers at <see cref="Scrubbers.Common"/>.
    /// </summary>
    private const int SuggestionDisplayCap = 3;

    /// <summary>
    /// Renders the scrubber suggestions of a mismatch: a blank line, a header with the number of values, up to three
    /// suggestion lines, and a roll-up or chain hint.
    /// </summary>
    /// <param name="suggestions">The suggestions, most hits first.</param>
    /// <returns>The text to show below the diff, or an empty string without a suggestion.</returns>
    internal static string Render(IReadOnlyList<DiffSuggestion> suggestions)
    {
        if (suggestions.Count is 0)
            return string.Empty;

        var text = new StringBuilder().AppendLine();
        AppendLine(text, $"{(suggestions.Count is 1 ? "Suggestion" : "Suggestions")}: {Header(suggestions.Sum(static s => s.Count), suggestions.Count)}");
        foreach (var suggestion in suggestions.Take(SuggestionDisplayCap))
            AppendLine(text, $"  - {suggestion.Count} {(suggestion.Count is 1 ? "match" : "matches")} for {suggestion.PatternName}. {suggestion.Recommendation}");

        if (suggestions.Count > SuggestionDisplayCap)
            AppendRollup(text, suggestions.Count - SuggestionDisplayCap, suggestions.Skip(SuggestionDisplayCap).Sum(static s => s.Count));
        else if (suggestions.Count > 1)
            text.AppendLine("  Or use the curated chain: .WithScrubber(Scrubbers.Common)");
        return text.ToString();
    }

    /// <summary>Returns how many values the suggestions are about.</summary>
    /// <param name="values">The number of values.</param>
    /// <param name="patterns">The number of patterns.</param>
    /// <returns>The sentence.</returns>
    private static string Header(int values, int patterns)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{values} {(values is 1 ? "value that differs matches" : "values that differ match")} {(patterns is 1 ? "a known volatile pattern" : "known volatile patterns")}.");

    /// <summary>Appends the line for the patterns past the cap.</summary>
    /// <param name="text">The text.</param>
    /// <param name="patterns">The number of patterns.</param>
    /// <param name="hits">The number of their hits.</param>
    private static void AppendRollup(StringBuilder text, int patterns, int hits)
        => AppendLine(
            text,
            $"  ... and {patterns} more pattern {(patterns is 1 ? "type" : "types")} ({hits} {(hits is 1 ? "hit" : "hits")}). Consider .WithScrubber(Scrubbers.Common)");

    /// <summary>Appends a line, with its numbers in the invariant culture.</summary>
    /// <param name="text">The text.</param>
    /// <param name="line">The line.</param>
    private static void AppendLine(StringBuilder text, FormattableString line) => text.AppendLine(line.ToString(CultureInfo.InvariantCulture));
}
