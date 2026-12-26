using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins <see cref="DiffSuggestionAnalyzer.Analyze(string)"/>: detection of the five built-in
/// volatile patterns (GUID canonical, GUID N-format, ISO 8601 timestamp, Unix epoch
/// milliseconds, elapsed ms) inside the differing lines of a rendered diff. Also pins the
/// stable sort (count descending; secondary by declaration order) and the no-match,
/// null-input, and context-line-only edge cases. The smart-diff suggestion rendering inside
/// <c>SnapshotResult.WriteDescription</c> (top-3 cap + rollup) is covered separately.
/// </summary>
[Category("Smoke")]
[Timeout(5_000)]
internal sealed class DiffSuggestionAnalyzerTests
{
    [Test]
    public async Task NullDiff_ThrowsArgumentNull(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Assert.That(() => DiffSuggestionAnalyzer.Analyze(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task EmptyDiff_ReturnsEmptyList(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = DiffSuggestionAnalyzer.Analyze(string.Empty);
        await Assert.That(result.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DiffWithOnlyContextLines_ReturnsEmptyList(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Lines without a leading +/- marker are on both sides, so no value on them differs.
        var diff = " unchanged line one\n unchanged line two\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DiffWithMatchingPatternsInContextLines_NotSurfaced(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // A GUID that appears in a context line (no +/- marker) should NOT trigger a
        // suggestion because it didn't contribute to the mismatch.
        var diff = " context line with guid=11111111-2222-3333-4444-555555555555\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(0);
    }

    /// <summary>A value that both sides have is not the difference: next to a changed one, on a matching line, or on a line
    /// that moved.</summary>
    [Test]
    public async Task DiffWithTheSameValueOnBothSides_NotSurfaced(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string Id = "11111111-2222-3333-4444-555555555555";

        await Assert.That(DiffSuggestionAnalyzer.Analyze($"-order={Id} objects=3\n+order={Id} objects=2\n")).IsEmpty();
        await Assert.That(DiffSuggestionAnalyzer.Analyze($" order={Id}\n-objects=3\n+objects=2 of {Id}\n")).IsEmpty();
        await Assert.That(DiffSuggestionAnalyzer.Analyze($"-order={Id}\n+started\n-took 42ms\n+order={Id}\n+took 42ms\n")).IsEmpty();
    }

    /// <summary>In a diff too, values that changed places on lines that stay count, and lines that only moved do not.</summary>
    /// <param name="diff">The diff.</param>
    /// <param name="counts">The number of values that differ, when there is a suggestion.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("-load: 5 ms\n+load: 7 ms\n-save: 7 ms\n+save: 5 ms\n", "4")]
    [Arguments("-load: 5 ms\n-save: 7 ms\n end\n+save: 7 ms\n+load: 5 ms\n", "")]
    public async Task DiffWithTheSameValuesInAnotherOrder_CountsOnlyChangedLines(string diff, string counts, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var suggestions = DiffSuggestionAnalyzer.Analyze(diff);

        await Assert.That(string.Join(' ', suggestions.Select(static suggestion => suggestion.Count))).IsEqualTo(counts);
    }

    /// <summary>Of the values on a differing line only those that the other side does not have count, each occurrence.</summary>
    [Test]
    public async Task DiffWithOneSidedValues_CountsOnlyThose(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string Fixed = "11111111-2222-3333-4444-555555555555";

        var suggestions = DiffSuggestionAnalyzer.Analyze(
            $"-{Fixed} 22222222-2222-3333-4444-555555555555\n+{Fixed} 33333333-2222-3333-4444-555555555555 33333333-2222-3333-4444-555555555555\n");

        await Assert.That(suggestions.Single()).IsEqualTo(new DiffSuggestion("GUID", 3, "Consider .WithScrubber(Scrubbers.Guid)"));
    }

    /// <summary>A value that changed counts, also when the other side has the new one in another place: small times repeat
    /// easily. One on a matching line does not, whatever is added and removed around it.</summary>
    /// <param name="expected">The expected text.</param>
    /// <param name="actual">The actual text.</param>
    /// <param name="pattern">The pattern that is suggested.</param>
    /// <param name="count">The number of values that differ.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("load: 5 ms\nsave: 5 ms\nmax: 7 ms\n", "load: 7 ms\nsave: 5 ms\nmax: 7 ms\n", "elapsed-ms value", 2)]
    [Arguments("load: 0 ms\nsave: 1 ms\n", "load: 1 ms\nsave: 0 ms\n", "elapsed-ms value", 4)]
    [Arguments("first=11111111-2222-3333-4444-555555555555\nsecond=22222222-2222-3333-4444-555555555555\n", "first=22222222-2222-3333-4444-555555555555\nsecond=11111111-2222-3333-4444-555555555555\n", "GUID", 4)]
    [Arguments("a=11111111-2222-3333-4444-555555555555\nb=22222222-2222-3333-4444-555555555555\nc=33333333-2222-3333-4444-555555555555\n", "a=44444444-2222-3333-4444-555555555555\nb=11111111-2222-3333-4444-555555555555\nc=22222222-2222-3333-4444-555555555555\n", "GUID", 2)]
    [Arguments("a=11111111-2222-3333-4444-555555555555\nb=11111111-2222-3333-4444-555555555555\nc=22222222-2222-3333-4444-555555555555\n", "a=11111111-2222-3333-4444-555555555555\nb=22222222-2222-3333-4444-555555555555\nc=22222222-2222-3333-4444-555555555555\n", "GUID", 2)]
    [Arguments("start\nfixed 5 ms\nremoved 7 ms\n", "added 9 ms\nfixed 5 ms\nend\n", "elapsed-ms value", 2)]
    [Arguments("fixed 5 ms\nend\n", "fixed 5 ms\nadded 5 ms, 9 ms\n", "elapsed-ms value", 1)]
    [Arguments("fixed 5 ms\nremoved 5 ms, 7 ms\n", "fixed 5 ms\nadded 9 ms\n", "elapsed-ms value", 2)]
    [Arguments("took 5 ms\nwaited 7 ms\nend\n", "took 5 ms\nwaited 8 ms\n", "elapsed-ms value", 2)]
    [Arguments("load: 5 ms\nwait: 5 ms\nsave: 7 ms\n", "load: 7 ms\nwait: 5 ms\nsave: 5 ms\n", "elapsed-ms value", 4)]
    [Arguments("a: 5 ms\nb: 7 ms\nc: 9 ms\nend\n", "b: 9 ms\nc: 7 ms\nend\na: 5 ms\n", "elapsed-ms value", 4)]
    [Arguments("a: 5 ms\nb: 7 ms\nb: 7 ms\nc\n", "c\nb: 7 ms\na: 7 ms\nb: 5 ms\n", "elapsed-ms value", 4)]
    [Arguments("load: 5 ms\nsave: 7 ms\nmax: 7 ms\n", "new\nload: 7 ms\nsave: 5 ms\nmax: 7 ms\n", "elapsed-ms value", 4)]
    public async Task Compare_ChangedToAValueFromElsewhere_Counts(string expected, string actual, string pattern, int count, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var suggestion = DiffSuggestionAnalyzer.Compare(expected, actual).Single();

        await Assert.That(suggestion.PatternName).IsEqualTo(pattern);
        await Assert.That(suggestion.Count).IsEqualTo(count);
    }

    /// <summary>The values of lines that only moved did not change: also when they are in another order after that, when one of
    /// the moved lines meets an equal one in its new place, and when a line has nothing but its value. Neither did values that
    /// went to another line around a line that stays.</summary>
    /// <param name="expected">The expected text.</param>
    /// <param name="actual">The actual text.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("a: 5 ms\nb\nc\n", "c\nb\na: 5 ms\n")]
    [Arguments("first\nsecond\nopen 5 ms\nopen 7 ms\nopen 5 ms\n", "open 5 ms\nopen 7 ms\nopen 5 ms\n")]
    [Arguments("open 5 ms\nopen 7 ms\nopen 5 ms\n", "first\nsecond\nopen 5 ms\nopen 7 ms\nopen 5 ms\n")]
    [Arguments("a: 5 ms\nb: 7 ms\nc\n", "a\nb: 7 ms\nc: 5 ms\n")]
    [Arguments("a: 5 ms\nb: 7 ms\nc\n", "b: 7 ms\nc\na: 5 ms\n")]
    [Arguments("b: 7 ms\nc\na: 5 ms\n", "a: 5 ms\nb: 7 ms\nc\n")]
    [Arguments("a: 5 ms\nb: 7 ms\nc: 9 ms\n", "c: 9 ms\nb: 7 ms\na: 5 ms\n")]
    [Arguments("a: 5 ms\na: 5 ms\nb: 7 ms\nc\n", "c\nb: 7 ms\na: 5 ms\na: 5 ms\n")]
    [Arguments("5 ms\n7 ms\n", "7 ms\n5 ms\n")]
    [Arguments("load:\n  5 ms\nsave:\n  7 ms\n", "load:\n  7 ms\nsave:\n  5 ms\n")]
    public async Task Compare_MovedLine_NotSurfaced(string expected, string actual, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        await Assert.That(DiffSuggestionAnalyzer.Compare(expected, actual)).IsEmpty();
    }

    /// <summary>A pattern without a new value in the actual text gets no suggestion: the scrubber for it has nothing to
    /// change, as when the comparison already has it.</summary>
    /// <param name="expected">The expected text.</param>
    /// <param name="actual">The actual text.</param>
    /// <param name="suggestions">How many suggestions there are.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("took 5 ms\n", "took <elapsed-ms>\n", 0)]
    [Arguments("took <elapsed-ms>\n", "took 5 ms\n", 1)]
    [Arguments("started\nremoved 7 ms\n", "started\n", 0)]
    [Arguments("started\n", "started\nadded 7 ms\n", 1)]
    [Arguments("load: 5 ms\nremoved 7 ms\n", "load: 5 ms\nadded 5 ms, 5 ms\n", 0)]
    public async Task Compare_NeedsANewValueInTheActualText(string expected, string actual, int suggestions, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        await Assert.That(DiffSuggestionAnalyzer.Compare(expected, actual)).Count().IsEqualTo(suggestions);
    }

    /// <summary>A diff has the line breaks of the renderer: another one, such as a form feed, is part of a line.</summary>
    /// <param name="separator">The character.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments('\f')]
    [Arguments('\u0085')]
    [Arguments('\u2028')]
    [Arguments('\u2029')]
    public async Task Analyze_OtherLineBreakInALine_IsPartOfTheLine(char separator, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var suggestions = DiffSuggestionAnalyzer.Analyze(
            $"-page{separator}id=11111111-2222-3333-4444-555555555555\n+page{separator}id=22222222-2222-3333-4444-555555555555\n");

        await Assert.That(suggestions.Single()).IsEqualTo(new DiffSuggestion("GUID", 2, "Consider .WithScrubber(Scrubbers.Guid)"));
    }

    /// <summary>A diff without a known pattern yields no suggestion.</summary>
    [Test]
    public async Task DiffWithNoKnownPatterns_ReturnsEmptyList(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var diff = "-actual one\n+actual two\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DiffWithSingleGuidInDifferingLine_ReturnsOneSuggestion(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var diff = "-id=11111111-2222-3333-4444-555555555555\n+id=22222222-2222-3333-4444-555555555555\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(1);
        await Assert.That(result[0].PatternName).IsEqualTo("GUID");
        await Assert.That(result[0].Count).IsEqualTo(2);
        await Assert.That(result[0].Recommendation).IsEqualTo("Consider .WithScrubber(Scrubbers.Guid)");
    }

    [Test]
    public async Task DiffWithGuidNFormat_DetectedSeparatelyFromCanonical(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // GuidN's 32-hex regex picks up N-format strings; canonical Guid's hyphenated regex
        // picks up the 8-4-4-4-12 form. Both appear in suggestions independently.
        var diff = "-canonical=11111111-2222-3333-4444-555555555555\n" +
                   "+nformat=f47ac10b58cc4372a5670e02b2c3d479\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(2);
        // Sort is count-desc with declaration order as tiebreaker; both have count=1, so
        // canonical Guid (declared first) wins the tie.
        await Assert.That(result[0].PatternName).IsEqualTo("GUID");
        await Assert.That(result[1].PatternName).IsEqualTo("GUID (N-format)");
    }

    [Test]
    public async Task DiffWithIso8601Timestamp_Detected(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var diff = "-at=2026-05-07T13:45:30Z\n+at=2026-05-07T13:46:00Z\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(1);
        await Assert.That(result[0].PatternName).IsEqualTo("ISO 8601 timestamp");
        await Assert.That(result[0].Count).IsEqualTo(2);
    }

    [Test]
    public async Task DiffWithUnixEpochMillis_Detected(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var diff = "-epoch=1714999530000\n+epoch=1714999531000\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(1);
        await Assert.That(result[0].PatternName).IsEqualTo("Unix epoch milliseconds");
        await Assert.That(result[0].Count).IsEqualTo(2);
    }

    [Test]
    public async Task DiffWithElapsedMs_Detected(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var diff = "-took 42ms\n+took 99ms\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(1);
        await Assert.That(result[0].PatternName).IsEqualTo("elapsed-ms value");
        await Assert.That(result[0].Count).IsEqualTo(2);
    }

    [Test]
    public async Task DiffWithAllFivePatterns_ReturnsAllFiveSorted(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // All five patterns hit exactly once each. With equal counts, declaration order
        // wins: GUID, GUID-N, ISO 8601, Unix epoch ms, elapsed-ms.
        var diff = "-canonical=11111111-2222-3333-4444-555555555555\n" +
                   "-nformat=f47ac10b58cc4372a5670e02b2c3d479\n" +
                   "-at=2026-05-07T13:45:30Z\n" +
                   "-epoch=1714999530000\n" +
                   "-took 42ms\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(5);
        await Assert.That(result[0].PatternName).IsEqualTo("GUID");
        await Assert.That(result[1].PatternName).IsEqualTo("GUID (N-format)");
        await Assert.That(result[2].PatternName).IsEqualTo("ISO 8601 timestamp");
        await Assert.That(result[3].PatternName).IsEqualTo("Unix epoch milliseconds");
        await Assert.That(result[4].PatternName).IsEqualTo("elapsed-ms value");
    }

    [Test]
    public async Task DiffWithUnequalCounts_SortedByCountDescending(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 3 GUIDs, 2 timestamps, 1 elapsed-ms: result must be ordered 3, 2, 1.
        var diff = "-g=11111111-2222-3333-4444-555555555555\n" +
                   "-g=22222222-2222-3333-4444-555555555555\n" +
                   "-g=33333333-2222-3333-4444-555555555555\n" +
                   "-at=2026-05-07T13:45:30Z\n" +
                   "-at=2026-05-07T13:46:00Z\n" +
                   "-took 42ms\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(3);
        await Assert.That(result[0].Count).IsEqualTo(3);
        await Assert.That(result[0].PatternName).IsEqualTo("GUID");
        await Assert.That(result[1].Count).IsEqualTo(2);
        await Assert.That(result[1].PatternName).IsEqualTo("ISO 8601 timestamp");
        await Assert.That(result[2].Count).IsEqualTo(1);
        await Assert.That(result[2].PatternName).IsEqualTo("elapsed-ms value");
    }

    [Test]
    public async Task DiffWithCrlfLineEndings_PatternStillDetected(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var diff = "-id=11111111-2222-3333-4444-555555555555\r\n+id=22222222-2222-3333-4444-555555555555\r\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(1);
        await Assert.That(result[0].Count).IsEqualTo(2);
    }

    [Test]
    public async Task DiffWithoutTrailingNewline_FinalLineStillScanned(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // The last differing line lacks a terminating \n; the analyzer must still scan it.
        var diff = "-id=11111111-2222-3333-4444-555555555555";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(1);
        await Assert.That(result[0].Count).IsEqualTo(1);
    }

    [Test]
    public async Task DiffWithMixedContextAndDifferingLines_OnlyDifferingScanned(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Context line has a GUID that's IGNORED; differing line has one that's counted.
        var diff = " context guid=11111111-2222-3333-4444-555555555555\n" +
                   "-removed guid=22222222-2222-3333-4444-555555555555\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(1);
        await Assert.That(result[0].Count).IsEqualTo(1);
    }

    [Test]
    public async Task DiffWithBlankDifferingLine_SkippedGracefully(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // A line with only a marker but no content (e.g. "-" or "+" then newline) is
        // emitted by LineDiffRenderer for blank-line differences. Analyzer must tolerate.
        var diff = "-\n+\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DiffWithLeadingEmptyLine_EmptyRangeBranchSkipped(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // A diff that starts with a bare newline produces an empty-range call into
        // the loop over the lines (start == end at i == 0). Pins the early-return on the
        // empty-range guard.
        var diff = "\n-id=11111111-2222-3333-4444-555555555555\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(1);
        await Assert.That(result[0].PatternName).IsEqualTo("GUID");
        await Assert.That(result[0].Count).IsEqualTo(1);
    }

    /// <summary>The scan joins the differing lines with line feeds, so a number that ends one differing line must not
    /// pair with a word <c>ms</c> that starts the next one and count as an elapsed time.</summary>
    [Test]
    public async Task DiffWithNumberAtLineEndThenMsAtNextLineStart_NoElapsedSuggestion(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var diff = "-retries 3\n+retries 4\n+ms: shown here\n";
        var result = DiffSuggestionAnalyzer.Analyze(diff);
        await Assert.That(result.Count).IsEqualTo(0);
    }
}
