using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins the IO-orchestration behavior of <see cref="SnapshotEvaluator"/>: matched, mismatched,
/// no-baseline, and accept-mode flows. Each test uses a fresh temp directory so runs do not
/// interfere with each other.
/// </summary>
[Category("Smoke")]
[Timeout(10_000)]
internal sealed class SnapshotEvaluatorTests
{
    /// <summary>Matching content + existing baseline produces a Matched outcome and removes
    /// any stale .actual.txt sibling.</summary>
    [Test]
    public async Task MatchingContent_ReturnsMatched(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync("hello\n", expectedContent: "hello\n", cancellationToken).ConfigureAwait(false);

        var result = await SnapshotEvaluator.EvaluateAsync("hello\n", paths, SnapshotOptions.Default,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        await Assert.That(result.IsPass).IsTrue();
        await Assert.That(File.Exists(paths.ActualFilePath)).IsFalse();
    }

    /// <summary>Without an accept-mode override the evaluator consults the environment. Matching content gives the same
    /// outcome whatever the environment says, so this pins the default path without depending on the host.</summary>
    [Test]
    public async Task MatchingContent_NoAcceptOverride_ReturnsMatched(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync("hello\n", expectedContent: "hello\n", cancellationToken).ConfigureAwait(false);

        var result = await SnapshotEvaluator.EvaluateAsync("hello\n", paths, SnapshotOptions.Default, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>The token can be passed positionally after the options (the short form; 0.11.0 refused it with
    /// CS1503), and a canceled token cancels before any file is touched.</summary>
    [Test]
    public async Task PositionalToken_BindsTheShortForm(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync("hello\n", expectedContent: "hello\n", cancellationToken).ConfigureAwait(false);

        var result = await SnapshotEvaluator.EvaluateAsync("hello\n", paths, SnapshotOptions.Default, cancellationToken).ConfigureAwait(false);
        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync().ConfigureAwait(false);
        await Assert.That(async () => await SnapshotEvaluator.EvaluateAsync("other\n", paths, SnapshotOptions.Default, canceled.Token).ConfigureAwait(false))
            .Throws<OperationCanceledException>();
        await Assert.That(File.Exists(paths.ActualFilePath)).IsFalse();
    }

    /// <summary>By default line breaks are normalized: a CRLF baseline (a checkout with other line endings) matches LF
    /// content, and a mixed one does too.</summary>
    [Test]
    [Arguments("a\r\nb\r\n")]
    [Arguments("a\r\nb\n")]
    [Arguments("a\rb\r")]
    public async Task DefaultOptions_BaselineWithOtherLineEndings_Matches(string baseline, CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync("a\nb\n", expectedContent: baseline, cancellationToken).ConfigureAwait(false);

        var result = await SnapshotEvaluator.EvaluateAsync("a\nb\n", paths, SnapshotOptions.Default, false, cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>By default accept mode writes LF line breaks, whatever the content had.</summary>
    [Test]
    public async Task DefaultOptions_Accept_WritesLf(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var paths = new SnapshotPaths(Path.Combine(dir, "lf.expected.txt"), Path.Combine(dir, "lf.actual.txt"));

        var result = await SnapshotEvaluator.EvaluateAsync("a\r\nb\r\n", paths, SnapshotOptions.Default, true, cancellationToken).ConfigureAwait(false);

        await Assert.That(result.IsPass).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken).ConfigureAwait(false)).IsEqualTo("a\nb\n");
    }

    /// <summary>Under <see cref="SnapshotLineEndingMode.Ordinal"/> the line endings still count: CRLF content does not
    /// match an LF baseline, and the actual file keeps the CRLF line breaks.</summary>
    [Test]
    public async Task OrdinalOptions_CrlfVersusLf_MismatchesAndWritesCrlf(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync("a\r\nb\r\n", expectedContent: "a\nb\n", cancellationToken).ConfigureAwait(false);
        var ordinal = SnapshotOptions.Default with { LineEndingMode = SnapshotLineEndingMode.Ordinal };

        var result = await SnapshotEvaluator.EvaluateAsync("a\r\nb\r\n", paths, ordinal, false, cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
        await Assert.That(await File.ReadAllTextAsync(paths.ActualFilePath, cancellationToken).ConfigureAwait(false)).IsEqualTo("a\r\nb\r\n");
    }

    /// <summary>Mismatched content produces a Mismatched outcome with the actual file
    /// written and a non-empty diff.</summary>
    [Test]
    public async Task MismatchedContent_WritesActualAndReturnsMismatched(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync(actualContent: "world\n", expectedContent: "hello\n", cancellationToken).ConfigureAwait(false);

        var result = await SnapshotEvaluator.EvaluateAsync("world\n", paths, SnapshotOptions.Default,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
        await Assert.That(result.IsPass).IsFalse();
        await Assert.That(File.Exists(paths.ActualFilePath)).IsTrue();
        await Assert.That(result.Diff).IsNotNull();
    }

    /// <summary>The suggestions come from the whole texts and not from the diff, which leaves out matching lines and stops
    /// after 20 differing ones.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task MismatchedContent_SuggestionsAreForTheWholeTexts(CancellationToken cancellationToken)
    {
        const string Id = "11111111-2222-3333-4444-555555555555";
        var sameId = $"order {Id}\nb\nc\nd\ne\nf\n";
        var expectedIds = string.Concat(Enumerable.Range(10, 40).Select(static i => $"{i}111111-2222-3333-4444-555555555555\n"));
        var actualIds = string.Concat(Enumerable.Range(50, 40).Select(static i => $"{i}111111-2222-3333-4444-555555555555\n"));

        var leftOut = await DescribeMismatchAsync(sameId + "started\n", sameId + $"started {Id}\n", cancellationToken).ConfigureAwait(false);
        var cutOff = await DescribeMismatchAsync(expectedIds, actualIds, cancellationToken).ConfigureAwait(false);

        await Assert.That(leftOut).Contains("... (lines 1-3 match)").And.DoesNotContain("Suggestion");
        await Assert.That(cutOff).Contains("truncated; 80 differing").And.Contains("80 matches for GUID.");
    }

    /// <summary>No expected file produces a NoBaseline outcome with the actual file written.</summary>
    [Test]
    public async Task NoBaseline_WritesActualAndReturnsNoBaseline(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var paths = new SnapshotPaths(
            Path.Combine(dir, "missing.expected.txt"),
            Path.Combine(dir, "missing.actual.txt"));

        var result = await SnapshotEvaluator.EvaluateAsync("anything\n", paths, SnapshotOptions.Default,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.NoBaseline);
        await Assert.That(result.IsPass).IsFalse();
        await Assert.That(File.Exists(paths.ActualFilePath)).IsTrue();
    }

    /// <summary>Content with a lone surrogate cannot be written as UTF-8: accept mode refuses it with an
    /// <see cref="System.Text.EncoderFallbackException"/> rather than write U+FFFD in its place, the baseline keeps its
    /// bytes, and no temporary file is left.</summary>
    [Test]
    public async Task AcceptMode_LoneSurrogate_Refused(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync(actualContent: "a\uD800b\n", expectedContent: "hello\n", cancellationToken).ConfigureAwait(false);
        var before = await File.ReadAllBytesAsync(paths.ExpectedFilePath, cancellationToken).ConfigureAwait(false);

        await Assert.That(async () => await SnapshotEvaluator.EvaluateAsync("a\uD800b\n", paths, SnapshotOptions.Default,
            acceptModeOverride: true, cancellationToken: cancellationToken).ConfigureAwait(false)).Throws<System.Text.EncoderFallbackException>();

        await Assert.That(await File.ReadAllBytesAsync(paths.ExpectedFilePath, cancellationToken).ConfigureAwait(false)).IsEquivalentTo(before);
        await Assert.That(Directory.GetFiles(Path.GetDirectoryName(paths.ExpectedFilePath)!, "*.tmp")).IsEmpty();
    }

    /// <summary>Accept-mode + mismatch: actual content is written over the expected file and
    /// the outcome is Accepted.</summary>
    [Test]
    public async Task AcceptMode_OverwritesBaselineOnMismatch(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync(actualContent: "world\n", expectedContent: "hello\n", cancellationToken).ConfigureAwait(false);

        var result = await SnapshotEvaluator.EvaluateAsync("world\n", paths, SnapshotOptions.Default,
            acceptModeOverride: true, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(result.IsPass).IsTrue();
        var newExpected = await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken).ConfigureAwait(false);
        await Assert.That(newExpected).IsEqualTo("world\n");
    }

    /// <summary>Accept-mode + no baseline: actual content is written as the new expected file
    /// and the outcome is Accepted.</summary>
    [Test]
    public async Task AcceptMode_BootstrapsMissingBaseline(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var paths = new SnapshotPaths(
            Path.Combine(dir, "bootstrap.expected.txt"),
            Path.Combine(dir, "bootstrap.actual.txt"));

        var result = await SnapshotEvaluator.EvaluateAsync("first\n", paths, SnapshotOptions.Default,
            acceptModeOverride: true, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        var content = await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken).ConfigureAwait(false);
        await Assert.That(content).IsEqualTo("first\n");
    }

    /// <summary>No baseline + accept-mode: the written expected baseline is the normalizer's
    /// output, not the raw subject, so an accepted first-run baseline is already canonical.</summary>
    [Test]
    public async Task AcceptMode_BootstrapsMissingBaseline_WritesNormalizedForm(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var paths = new SnapshotPaths(
            Path.Combine(dir, "normalized.expected.txt"),
            Path.Combine(dir, "normalized.actual.txt"));

        // A normalizer that masks a volatile token. A raw write would persist the volatile
        // input verbatim; the normalized write must persist the masked output instead.
        var options = SnapshotOptions.Default.WithNormalizer(
            text => text.Replace("id=42", "id=<scrubbed>", StringComparison.Ordinal));

        var result = await SnapshotEvaluator.EvaluateAsync("id=42\n", paths, options,
            acceptModeOverride: true, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        var written = await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken).ConfigureAwait(false);
        await Assert.That(written).IsEqualTo("id=<scrubbed>\n");
        await Assert.That(written).DoesNotContain("id=42");
    }

    /// <summary>No baseline (non-accept): the written .actual candidate a consumer renames to
    /// accept is the normalized form, so renaming it commits canonical content.</summary>
    [Test]
    public async Task NoBaseline_WritesNormalizedActualCandidate(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var paths = new SnapshotPaths(
            Path.Combine(dir, "candidate.expected.txt"),
            Path.Combine(dir, "candidate.actual.txt"));

        var options = SnapshotOptions.Default.WithNormalizer(
            text => text.Replace("VOLATILE", "STABLE", StringComparison.Ordinal));

        var result = await SnapshotEvaluator.EvaluateAsync("value=VOLATILE\n", paths, options,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.NoBaseline);
        var candidate = await File.ReadAllTextAsync(paths.ActualFilePath, cancellationToken).ConfigureAwait(false);
        await Assert.That(candidate).IsEqualTo("value=STABLE\n");
    }

    /// <summary>Accept-mode over an existing mismatching baseline writes the normalized subject,
    /// keeping the persisted baseline consistent with what the next comparison reads back.</summary>
    [Test]
    public async Task AcceptMode_OverwriteMismatch_WritesNormalizedForm(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync(actualContent: "id=99\n", expectedContent: "old\n", cancellationToken).ConfigureAwait(false);

        var options = SnapshotOptions.Default.WithNormalizer(
            text => text.Replace("id=99", "id=<scrubbed>", StringComparison.Ordinal));

        var result = await SnapshotEvaluator.EvaluateAsync("id=99\n", paths, options,
            acceptModeOverride: true, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        var written = await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken).ConfigureAwait(false);
        await Assert.That(written).IsEqualTo("id=<scrubbed>\n");
    }

    /// <summary>Mismatch (non-accept): the written .actual candidate is the normalized form, not
    /// the raw subject, so a consumer who renames it to accept commits canonical content. Pins the
    /// mismatch-branch write content, not just that a .actual file appears.</summary>
    [Test]
    public async Task MismatchedContent_WritesNormalizedActualCandidate(CancellationToken cancellationToken)
    {
        // The baseline differs from the normalized actual, so the comparison mismatches and the
        // non-accept branch writes the .actual candidate.
        var (paths, _) = await CreateScenarioAsync(
            actualContent: "value=VOLATILE\n", expectedContent: "value=STABLE-OTHER\n", cancellationToken).ConfigureAwait(false);

        var options = SnapshotOptions.Default.WithNormalizer(
            text => text.Replace("VOLATILE", "STABLE", StringComparison.Ordinal));

        var result = await SnapshotEvaluator.EvaluateAsync("value=VOLATILE\n", paths, options,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
        var candidate = await File.ReadAllTextAsync(paths.ActualFilePath, cancellationToken).ConfigureAwait(false);
        await Assert.That(candidate).IsEqualTo("value=STABLE\n");
        await Assert.That(candidate).DoesNotContain("VOLATILE");
    }

    /// <summary>A matching run deletes the <c>.actual.txt</c> that a mismatch of an earlier run left.</summary>
    [Test]
    public async Task MatchingContent_DeletesStaleActualFile(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync("hello\n", expectedContent: "hello\n", cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(paths.ActualFilePath, "stale\n", cancellationToken).ConfigureAwait(false);
        File.SetLastWriteTimeUtc(paths.ActualFilePath, DateTime.UtcNow.AddDays(-1));

        var result = await SnapshotEvaluator.EvaluateAsync("hello\n", paths, SnapshotOptions.Default,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        await Assert.That(File.Exists(paths.ActualFilePath)).IsFalse();
    }

    /// <summary>A no-baseline write produces the actual file with the normalized content and leaves no
    /// temporary file behind: the atomic temp-then-move write cleans up its temp on success.</summary>
    [Test]
    public async Task NoBaseline_WritesActualAtomically_NoTempLeftBehind(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var paths = new SnapshotPaths(
            Path.Combine(dir, "atomic.expected.txt"),
            Path.Combine(dir, "atomic.actual.txt"));

        var result = await SnapshotEvaluator.EvaluateAsync("payload\n", paths, SnapshotOptions.Default,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.NoBaseline);
        await Assert.That(await File.ReadAllTextAsync(paths.ActualFilePath, cancellationToken).ConfigureAwait(false))
            .IsEqualTo("payload\n");
        await Assert.That(Directory.GetFiles(dir, "*.tmp")).IsEmpty();
    }

    /// <summary>A baseline whose file name is close to the file system's limit for one name (255 characters on NTFS
    /// and ext4) is accepted: the temporary file has a short name of its own, not the target name plus a suffix that
    /// would push it past the limit.</summary>
    [Test]
    public async Task Accept_TargetNameNearTheNameLengthLimit_IsWritten(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var name = new string('n', 250 - ".expected.txt".Length);
        var paths = new SnapshotPaths(
            Path.Combine(dir, name + ".expected.txt"),
            Path.Combine(dir, name + ".actual.txt"));

        var result = await SnapshotEvaluator.EvaluateAsync("payload\n", paths, SnapshotOptions.Default,
            acceptModeOverride: true, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken).ConfigureAwait(false))
            .IsEqualTo("payload\n");
        await Assert.That(Directory.GetFiles(dir, "*.tmp")).IsEmpty();
    }

    /// <summary>Concurrent evaluations writing distinct actual files all succeed without a sharing
    /// violation, exercising the atomic write under parallelism.</summary>
    [Test]
    public async Task ConcurrentEvaluations_DistinctPaths_AllSucceed(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var tasks = new Task<SnapshotResult>[16];
        for (var i = 0; i < tasks.Length; i++)
        {
            var paths = new SnapshotPaths(
                Path.Combine(dir, $"c{i}.expected.txt"),
                Path.Combine(dir, $"c{i}.actual.txt"));
            tasks[i] = SnapshotEvaluator.EvaluateAsync($"item-{i}\n", paths, SnapshotOptions.Default,
                acceptModeOverride: false, cancellationToken: cancellationToken);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        await Assert.That(results.Length).IsEqualTo(16);
        await Assert.That(Directory.GetFiles(dir, "*.tmp")).IsEmpty();
    }

    /// <summary>A failed write cleans up its temp: with the move inside the try/finally, a write that
    /// fails (here because the target path is an existing directory, so the move cannot complete) leaves
    /// no temporary file behind.</summary>
    [Test]
    public async Task FailedWrite_CleansUpTempFile(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        // Make the actual path an existing directory so the temp-then-move write fails at the move.
        var actualPath = Path.Combine(dir, "actual-as-directory");
        Directory.CreateDirectory(actualPath);
        var paths = new SnapshotPaths(Path.Combine(dir, "x.expected.txt"), actualPath);

        // The move onto a directory throws UnauthorizedAccessException on Windows and IOException on
        // Linux, both SystemException; the assertion that matters is that the temp is cleaned up.
        await Assert.That(async () => await SnapshotEvaluator.EvaluateAsync("payload\n", paths,
                SnapshotOptions.Default, acceptModeOverride: false, cancellationToken: cancellationToken))
            .Throws<SystemException>();

        await Assert.That(Directory.GetFiles(dir, "*.tmp")).IsEmpty();
    }

    /// <summary>Forbidden trailing-newline policy: actual content ending with a newline fails against a
    /// compliant baseline. The failure output names the actual side only, and the written .actual.txt
    /// keeps the newline so it shows exactly what the producer emitted.</summary>
    [Test]
    public async Task ForbiddenTrailingNewline_ActualEndsWithNewline_MismatchNamesActualSide(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync(actualContent: "hello\n", expectedContent: "hello", cancellationToken).ConfigureAwait(false);
        var options = SnapshotOptions.Default with { TrailingNewline = SnapshotTrailingNewline.Forbidden };

        var result = await SnapshotEvaluator.EvaluateAsync("hello\n", paths, options,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
        await Assert.That(result.Diff).IsNotNull();
        await Assert.That(result.Diff!).Contains("the actual content ends with a trailing newline");
        await Assert.That(result.Diff!).DoesNotContain("expected baseline ends");
        var written = await File.ReadAllTextAsync(paths.ActualFilePath, cancellationToken).ConfigureAwait(false);
        await Assert.That(written).IsEqualTo("hello\n");
    }

    /// <summary>Forbidden trailing-newline policy: a baseline and actual content that both end with a
    /// newline and are otherwise identical fail (Optional would accept them). The failure output names
    /// both sides.</summary>
    [Test]
    public async Task ForbiddenTrailingNewline_BothSidesEndWithNewline_MismatchNamesBothSides(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync(actualContent: "hello\n", expectedContent: "hello\n", cancellationToken).ConfigureAwait(false);
        var options = SnapshotOptions.Default with { TrailingNewline = SnapshotTrailingNewline.Forbidden };

        var result = await SnapshotEvaluator.EvaluateAsync("hello\n", paths, options,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
        await Assert.That(result.Diff).IsNotNull();
        await Assert.That(result.Diff!).Contains("both the expected baseline and the actual content end with a trailing newline");
    }

    /// <summary>Forbidden trailing-newline policy: a baseline that ends with a newline fails against
    /// compliant actual content, and the failure output names the expected side only.</summary>
    [Test]
    public async Task ForbiddenTrailingNewline_BaselineEndsWithNewline_MismatchNamesExpectedSide(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync(actualContent: "hello", expectedContent: "hello\n", cancellationToken).ConfigureAwait(false);
        var options = SnapshotOptions.Default with { TrailingNewline = SnapshotTrailingNewline.Forbidden };

        var result = await SnapshotEvaluator.EvaluateAsync("hello", paths, options,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
        await Assert.That(result.Diff).IsNotNull();
        await Assert.That(result.Diff!).Contains("the expected baseline ends with a trailing newline");
        await Assert.That(result.Diff!).DoesNotContain("actual content ends");
    }

    /// <summary>Forbidden trailing-newline policy under accept-mode: the accepted baseline is written as
    /// the producer emitted it, trailing newline included, so the next comparison reports the violation
    /// on the baseline instead of a silently rewritten baseline hiding it.</summary>
    [Test]
    public async Task ForbiddenTrailingNewline_AcceptMode_WritesContentAsEmitted(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync(actualContent: "hello\n", expectedContent: "hello", cancellationToken).ConfigureAwait(false);
        var options = SnapshotOptions.Default with { TrailingNewline = SnapshotTrailingNewline.Forbidden };

        var accepted = await SnapshotEvaluator.EvaluateAsync("hello\n", paths, options,
            acceptModeOverride: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(accepted.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        var baseline = await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken).ConfigureAwait(false);
        await Assert.That(baseline).IsEqualTo("hello\n");

        var rerun = await SnapshotEvaluator.EvaluateAsync("hello\n", paths, options,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(rerun.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
    }

    /// <summary>Optional trailing-newline policy is unaffected by the Forbidden tightening: a baseline
    /// and actual content that differ only in the trailing newline match.</summary>
    [Test]
    public async Task OptionalTrailingNewline_DifferOnlyInTrailingNewline_ReturnsMatched(CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync(actualContent: "hello", expectedContent: "hello\n", cancellationToken).ConfigureAwait(false);
        var options = SnapshotOptions.Default with { TrailingNewline = SnapshotTrailingNewline.Optional };

        var result = await SnapshotEvaluator.EvaluateAsync("hello", paths, options,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>PreserveBom: an actual that starts with U+FEFF is accepted as a baseline whose file starts with the
    /// UTF-8 byte-order mark, and the re-run reads that mark back as U+FEFF, so it matches.</summary>
    [Test]
    public async Task PreserveBom_BomActualAcceptedThenRerun_Matches(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var paths = new SnapshotPaths(Path.Combine(dir, "bom.expected.txt"), Path.Combine(dir, "bom.actual.txt"));
        var options = SnapshotOptions.Default with { BomHandling = SnapshotBomHandling.PreserveBom };

        var accepted = await SnapshotEvaluator.EvaluateAsync("\uFEFFhello\n", paths, options,
            acceptModeOverride: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(accepted.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        var bytes = await File.ReadAllBytesAsync(paths.ExpectedFilePath, cancellationToken).ConfigureAwait(false);
        await Assert.That(bytes.AsSpan(0, 3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF })).IsTrue();

        var rerun = await SnapshotEvaluator.EvaluateAsync("\uFEFFhello\n", paths, options,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(rerun.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>PreserveBom: a golden file with a UTF-8 byte-order mark does not match an actual without one.</summary>
    [Test]
    public async Task PreserveBom_BomGoldenVsBomlessActual_Mismatches(CancellationToken cancellationToken)
    {
        var paths = await CreateEncodedScenarioAsync(new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), "hello\n", cancellationToken).ConfigureAwait(false);
        var options = SnapshotOptions.Default with { BomHandling = SnapshotBomHandling.PreserveBom };

        var result = await SnapshotEvaluator.EvaluateAsync("hello\n", paths, options,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
    }

    /// <summary>StripBom: the same golden file with a byte-order mark matches an actual without one.</summary>
    [Test]
    public async Task StripBom_BomGoldenVsBomlessActual_Matches(CancellationToken cancellationToken)
    {
        var paths = await CreateEncodedScenarioAsync(new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), "hello\n", cancellationToken).ConfigureAwait(false);

        var result = await SnapshotEvaluator.EvaluateAsync("hello\n", paths, SnapshotOptions.Default,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>A golden file without a byte-order mark is read as UTF-8, also under PreserveBom.</summary>
    [Test]
    public async Task PreserveBom_GoldenWithoutBom_ReadsAsUtf8(CancellationToken cancellationToken)
    {
        var paths = await CreateEncodedScenarioAsync(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), "héllo\n", cancellationToken).ConfigureAwait(false);
        var options = SnapshotOptions.Default with { BomHandling = SnapshotBomHandling.PreserveBom };

        var result = await SnapshotEvaluator.EvaluateAsync("héllo\n", paths, options,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>An empty golden file, or one shorter than the byte-order mark it starts like, is read as UTF-8 (an
    /// incomplete sequence decodes as U+FFFD); a file that is only a mark reads as empty under StripBom and as a lone
    /// U+FEFF under PreserveBom. <c>FF FE 00 00</c> is the UTF-32 little-endian mark, not UTF-16 followed by U+0000.</summary>
    [Test]
    [Arguments("", "", "")]
    [Arguments("FF", "\uFFFD", "\uFFFD")]
    [Arguments("EFBB", "\uFFFD", "\uFFFD")]
    [Arguments("EFBBBF", "", "\uFEFF")]
    [Arguments("FFFE", "", "\uFEFF")]
    [Arguments("FEFF", "", "\uFEFF")]
    [Arguments("FFFE0000", "", "\uFEFF")]
    [Arguments("0000FEFF", "", "\uFEFF")]
    public async Task ShortOrMarkOnlyGolden_IsReadWithoutError(string hex, string stripped, string preserved, CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var paths = new SnapshotPaths(Path.Combine(dir, "short.expected.txt"), Path.Combine(dir, "short.actual.txt"));
        await File.WriteAllBytesAsync(paths.ExpectedFilePath, Convert.FromHexString(hex), cancellationToken).ConfigureAwait(false);
        var preserve = SnapshotOptions.Default with { BomHandling = SnapshotBomHandling.PreserveBom };

        var strippedResult = await SnapshotEvaluator.EvaluateAsync(stripped, paths, SnapshotOptions.Default,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        var preservedResult = await SnapshotEvaluator.EvaluateAsync(preserved, paths, preserve,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(strippedResult.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        await Assert.That(preservedResult.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>A golden file in UTF-16 or UTF-32 (either byte order) with its byte-order mark is decoded with that
    /// encoding: the mark is consumed under StripBom, and counts as a leading U+FEFF under PreserveBom.</summary>
    [Test]
    [Arguments("Utf16LittleEndian", 0)]
    [Arguments("Utf16BigEndian", 1)]
    [Arguments("Utf32LittleEndian", 2)]
    [Arguments("Utf32BigEndian", 3)]
    public async Task GoldenWithEncodingMark_IsDecodedWithThatEncoding(string encodingName, int encodingIndex, CancellationToken cancellationToken)
    {
        Encoding[] encodings =
        [
            new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
            new UTF32Encoding(bigEndian: false, byteOrderMark: true),
            new UTF32Encoding(bigEndian: true, byteOrderMark: true),
        ];
        var paths = await CreateEncodedScenarioAsync(encodings[encodingIndex], "héllo\n", cancellationToken).ConfigureAwait(false);
        var preserve = SnapshotOptions.Default with { BomHandling = SnapshotBomHandling.PreserveBom };

        var stripped = await SnapshotEvaluator.EvaluateAsync("héllo\n", paths, SnapshotOptions.Default,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        var preserved = await SnapshotEvaluator.EvaluateAsync("\uFEFFhéllo\n", paths, preserve,
            acceptModeOverride: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Assert.That(stripped.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched).Because(encodingName);
        await Assert.That(preserved.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched).Because(encodingName);
    }

    private static async Task<SnapshotPaths> CreateEncodedScenarioAsync(Encoding encoding, string content, CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var paths = new SnapshotPaths(Path.Combine(dir, "enc.expected.txt"), Path.Combine(dir, "enc.actual.txt"));
        byte[] preamble = encoding.GetPreamble();
        byte[] body = encoding.GetBytes(content);
        await File.WriteAllBytesAsync(paths.ExpectedFilePath, [.. preamble, .. body], cancellationToken).ConfigureAwait(false);
        return paths;
    }

    private static async Task<(SnapshotPaths Paths, string Directory)> CreateScenarioAsync(
        string actualContent,
        string expectedContent,
        CancellationToken cancellationToken)
    {
        _ = actualContent;
        var dir = CreateTempDirectory();
        var expectedPath = Path.Combine(dir, "case.expected.txt");
        var actualPath = Path.Combine(dir, "case.actual.txt");
        await File.WriteAllTextAsync(expectedPath, expectedContent, cancellationToken).ConfigureAwait(false);
        return (new SnapshotPaths(expectedPath, actualPath), dir);
    }

    private static readonly ConcurrentBag<string> TempDirectories = [];

    /// <summary>Removes the temp directories the tests of this class created, once all of them have run.</summary>
    [After(Class)]
    public static void DeleteTempDirectories(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var directory in TempDirectories)
            Directory.Delete(directory, recursive: true);
    }

    /// <summary>Compares two texts that differ and gets the failure message.</summary>
    /// <param name="expected">The expected text.</param>
    /// <param name="actual">The actual text.</param>
    /// <param name="cancellationToken">The test's token.</param>
    /// <returns>The message.</returns>
    private static async Task<string> DescribeMismatchAsync(string expected, string actual, CancellationToken cancellationToken)
    {
        var (paths, _) = await CreateScenarioAsync(actual, expected, cancellationToken).ConfigureAwait(false);
        var result = await SnapshotEvaluator.EvaluateAsync(actual, paths, SnapshotOptions.Default, acceptModeOverride: false, cancellationToken).ConfigureAwait(false);
        return result.Describe();
    }

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "snapshot-evaluator-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        TempDirectories.Add(dir);
        return dir;
    }
}
