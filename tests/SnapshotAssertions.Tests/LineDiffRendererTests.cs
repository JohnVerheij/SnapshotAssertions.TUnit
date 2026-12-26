using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins the line-by-line diff renderer's prefix conventions and truncation behavior.
/// </summary>
[Category("Smoke")]
[Timeout(5_000)]
internal sealed class LineDiffRendererTests
{
    /// <summary>Identical inputs produce a diff with only the numbers of the lines, without a <c>-</c> or a
    /// <c>+</c> line.</summary>
    [Test]
    public async Task IdenticalInputs_OnlyTheNumbersOfTheLines(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diff = LineDiffRenderer.Render("a\nb\nc\n", "a\nb\nc\n");

        await Assert.That(diff).IsEqualTo("... (lines 1-3 match)" + Environment.NewLine);
    }

    /// <summary>Single-line difference produces one <c>-</c> and one <c>+</c> line.</summary>
    [Test]
    public async Task SingleLineDifference_EmitsMinusAndPlus(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diff = LineDiffRenderer.Render("expected\n", "actual\n");

        await Assert.That(diff).Contains("-expected");
        await Assert.That(diff).Contains("+actual");
    }

    /// <summary>A difference that is only in the line endings (CRLF vs LF) produces no per-line
    /// markers, because the line view consumes the endings. The renderer must then emit an explicit
    /// hint naming each side's endings rather than a "did not match" with a blank diff.</summary>
    [Test]
    public async Task LineEndingOnlyDifference_EmitsHint(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diff = LineDiffRenderer.Render("a\r\nb\r\n", "a\nb\n");

        await Assert.That(diff).Contains("differs only in line endings");
        await Assert.That(diff).Contains("expected: CRLF");
        await Assert.That(diff).Contains("actual: LF");
        await Assert.That(diff).DoesNotContain("-a");
        await Assert.That(diff).DoesNotContain("+a");
    }

    /// <summary>Bare-CR vs LF endings are each named in the hint.</summary>
    [Test]
    public async Task LineEndingOnlyDifference_CrVsLf_NamesBoth(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diff = LineDiffRenderer.Render("a\rb\r", "a\nb\n");

        await Assert.That(diff).Contains("expected: CR,");
        await Assert.That(diff).Contains("actual: LF");
    }

    /// <summary>A side that uses more than one ending style is reported as mixed.</summary>
    [Test]
    public async Task LineEndingOnlyDifference_Mixed_IsReported(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diff = LineDiffRenderer.Render("a\r\nb\nc\n", "a\nb\nc\n");

        await Assert.That(diff).Contains("mixed line endings");
    }

    /// <summary>Line endings that differ besides the lines are named below the diff, also when that one is cut
    /// short.</summary>
    /// <param name="expected">The expected text.</param>
    /// <param name="actual">The actual text.</param>
    /// <param name="endings">What the hint says.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments("a\r\nb\r\n", "a\nc\n", "expected: CRLF, actual: LF")]
    [Arguments("a\nb\n", "a\rc\r", "expected: LF, actual: CR")]
    [Arguments("a\nb\r\n", "a\nc\n", "expected: mixed line endings, actual: LF")]
    [Arguments("a\r\nb\nc\n", "a\nb\r\nX\n", "expected: mixed line endings, actual: mixed line endings")]
    [Arguments("1\n2\n3\n4\n5\n6\n7\n8\n9\n10\n11\n", "a\r\nb\r\nc\r\nd\r\ne\r\nf\r\ng\r\nh\r\ni\r\nj\r\nk\r\n", "expected: LF, actual: CRLF")]
    public async Task LineEndingsBesidesLines_EmitHint(string expected, string actual, string endings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diff = LineDiffRenderer.Render(expected, actual);

        await Assert.That(diff).Contains($"(the line endings differ too, which the line view does not show. {endings}. A snapshot compares them only under LineEndingMode = Ordinal: ");
    }

    /// <summary>No hint about line endings when they are the same, when one side has none, or when a line is added to a text
    /// with more than one ending: each line that stays has its own.</summary>
    /// <param name="expected">The expected text.</param>
    /// <param name="actual">The actual text.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments("a\r\nb\r\n", "a\r\nc\r\n")]
    [Arguments("a\r\nb\n", "a\r\nc\nd\n")]
    [Arguments("GET / HTTP/1.1\r\nHost: x\r\n\r\n{\n}\n", "GET / HTTP/1.1\r\nHost: x\r\nAccept: y\r\n\r\n{\n}\n")]
    [Arguments("a\nb", "a")]
    [Arguments("a", "a\nb")]
    [Arguments("a", "b")]
    public async Task SameLineEndings_EmitNoHint(string expected, string actual, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await Assert.That(LineDiffRenderer.Render(expected, actual)).DoesNotContain("line endings");
    }

    /// <summary>One changed line of a long text shows the three lines before and after it, and the numbers of the
    /// others.</summary>
    [Test]
    public async Task OneDifference_ShowsTheLinesAroundIt(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var expected = Numbered(1, 92);

        var diff = LineDiffRenderer.Render(expected, expected.Replace("line 47\n", "changed\n", StringComparison.Ordinal));

        await Assert.That(Lf(diff)).IsEqualTo(
            "... (lines 1-43 match)\n line 44\n line 45\n line 46\n-line 47\n+changed\n line 48\n line 49\n line 50\n... (lines 51-92 match)\n");
    }

    /// <summary>Lines between two differences are left out from the second on that is further than three lines from both: the
    /// line that says so replaces one line only at a loss.</summary>
    /// <param name="second">The line of the second difference; the first is on line 1.</param>
    /// <param name="between">The text between the two.</param>
    [Test]
    [Arguments(2, "")]
    [Arguments(4, " line 2\n line 3\n")]
    [Arguments(8, " line 2\n line 3\n line 4\n line 5\n line 6\n line 7\n")]
    [Arguments(9, " line 2\n line 3\n line 4\n line 5\n line 6\n line 7\n line 8\n")]
    [Arguments(10, " line 2\n line 3\n line 4\n... (lines 5-6 match)\n line 7\n line 8\n line 9\n")]
    public async Task TwoDifferences_LeaveOutTwoLinesOrMore(int second, string between, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var expected = Numbered(1, second);

        var diff = LineDiffRenderer.Render(
            expected,
            expected.Replace("line 1\n", "x\n", StringComparison.Ordinal).Replace($"line {second.ToString(CultureInfo.InvariantCulture)}\n", "y\n", StringComparison.Ordinal));

        await Assert.That(Lf(diff)).IsEqualTo($"-line 1\n+x\n{between}-line {second.ToString(CultureInfo.InvariantCulture)}\n+y\n");
    }

    /// <summary>A final line break that both texts have is not a line: a line added at the end is the only difference. One that
    /// one of them has is.</summary>
    /// <param name="expected">The expected text.</param>
    /// <param name="actual">The actual text.</param>
    /// <param name="diff">The diff.</param>
    [Test]
    [Arguments("a\n", "a\nb\n", " a\n+b\n")]
    [Arguments("a\n", "", "-a\n")]
    [Arguments("a\n", "a", " a\n-\n")]
    [Arguments("a", "a\n", " a\n+\n")]
    [Arguments("a\n\n", "a\n", " a\n-\n")]
    [Arguments("", "", "")]
    [Arguments("a\nb\n", "a\nb\n", "... (lines 1-2 match)\n")]
    public async Task FinalLineBreak_IsShownWhenOneSideHasIt(string expected, string actual, string diff, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await Assert.That(Lf(LineDiffRenderer.Render(expected, actual))).IsEqualTo(diff);
    }

    /// <summary>After the last difference that is shown, the matching lines up to the first that is not are left out as those at
    /// the end are, and the footer follows.</summary>
    [Test]
    public async Task Truncated_ShowsTheLinesAfterTheLastShownDifference(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var changed = string.Concat(Enumerable.Range(1, 10).Select(static i => $"x{i.ToString(CultureInfo.InvariantCulture)}\n"));

        var diff = LineDiffRenderer.Render(Numbered(1, 30), changed + Numbered(11, 29) + "last\n");

        await Assert.That(Lf(diff)).EndsWith(
            "-line 10\n+x10\n line 11\n line 12\n line 13\n... (lines 14-29 match)\n... (truncated; 22 differing line(s) in total, showing first 20)\n");
    }

    /// <summary>Returns the lines <c>line N</c> of a range, each with a line break.</summary>
    private static string Numbered(int first, int last)
        => string.Concat(Enumerable.Range(first, last - first + 1).Select(static i => $"line {i.ToString(CultureInfo.InvariantCulture)}\n"));

    private static string Lf(string text) => text.ReplaceLineEndings("\n");

    /// <summary>When the number of differing lines exceeds the limit, the output is
    /// truncated with a count-summary footer.</summary>
    [Test]
    public async Task ManyDifferences_Truncated(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sb = new System.Text.StringBuilder();
        var sb2 = new System.Text.StringBuilder();
        for (var i = 0; i < 30; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"expected{i}\n");
            sb2.Append(CultureInfo.InvariantCulture, $"actual{i}\n");
        }

        var diff = LineDiffRenderer.Render(sb.ToString(), sb2.ToString());

        await Assert.That(diff).Contains("(truncated;");
        await Assert.That(diff).Contains("differing line(s)");
    }

    /// <summary>Null arguments throw.</summary>
    [Test]
    public void NullArguments_Throw(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.Throws<ArgumentNullException>(() => LineDiffRenderer.Render(null!, "x"));
        Assert.Throws<ArgumentNullException>(() => LineDiffRenderer.Render("x", null!));
    }

    /// <summary>Expected has more lines than actual: trailing expected-only lines render with
    /// a <c>-</c> prefix and no matching <c>+</c> line. Pins the <c>hasActual = false</c> ternary
    /// branch in <c>AccumulateDifferingTotal</c> and the <c>if (hasActual)</c> false branch in
    /// <c>EmitDifferingPair</c>.</summary>
    [Test]
    public async Task ExpectedLongerThanActual_TrailingExpectedLinesEmitMinusOnly(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diff = LineDiffRenderer.Render("a\nb\nc\n", "a\n");

        await Assert.That(diff).Contains("-b");
        await Assert.That(diff).Contains("-c");
        await Assert.That(diff).DoesNotContain("+b");
        await Assert.That(diff).DoesNotContain("+c");
    }

    /// <summary>Actual has more lines than expected: trailing actual-only lines render with a
    /// <c>+</c> prefix and no matching <c>-</c> line. Pins the <c>hasExpected = false</c>
    /// ternary branch and the <c>if (hasExpected && ...)</c> short-circuit-false path in
    /// <c>EmitDifferingPair</c>.</summary>
    [Test]
    public async Task ActualLongerThanExpected_TrailingActualLinesEmitPlusOnly(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diff = LineDiffRenderer.Render("a\n", "a\nb\nc\n");

        await Assert.That(diff).Contains("+b");
        await Assert.That(diff).Contains("+c");
        await Assert.That(diff).DoesNotContain("-b");
        await Assert.That(diff).DoesNotContain("-c");
    }
}
