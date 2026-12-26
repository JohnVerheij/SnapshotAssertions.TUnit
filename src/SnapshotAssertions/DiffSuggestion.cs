namespace SnapshotAssertions;

/// <summary>
/// One scrubber recommendation surfaced by <see cref="DiffSuggestionAnalyzer"/> on a
/// snapshot-mismatch diff. The analyzer looks in both sides of the diff for the values of known
/// volatile patterns (GUID canonical, GUID N-format, ISO 8601 timestamps, Unix epoch
/// milliseconds, elapsed milliseconds) and emits one suggestion per pattern with at
/// least one value that differs, ordered by hit count descending.
/// </summary>
/// <param name="PatternName">A human-readable name for the matched pattern
/// (e.g. <c>"GUID"</c>, <c>"ISO 8601 timestamp"</c>, <c>"elapsed-ms value"</c>). Used in
/// the rendered failure-message suggestion line.</param>
/// <param name="Count">Number of the pattern's values that differ, on both sides together.
/// Strictly positive: patterns without one are not surfaced.</param>
/// <param name="Recommendation">A consumer-facing recommendation string suitable for
/// direct inclusion in the failure message (e.g. <c>"Consider .WithScrubber(Scrubbers.Guid)"</c>).
/// </param>
public sealed record DiffSuggestion(string PatternName, int Count, string Recommendation);
