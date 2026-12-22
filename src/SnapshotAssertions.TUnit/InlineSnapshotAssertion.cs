using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SnapshotAssertions;
using TUnit.Assertions.Core;

namespace SnapshotAssertions.TUnit;

/// <summary>
/// Asserts that a string matches the expected text of an inline snapshot, a string literal in the test source; in accept
/// mode a missing or different value is written into that literal. Created by <c>MatchesInlineSnapshot(...)</c>; the
/// comparison and the rewrite are <see cref="InlineSnapshotEvaluator"/>'s.
/// </summary>
/// <remarks>
/// A misuse or a file problem is not reported as a failed assertion: it propagates as its own exception when the
/// assertion is awaited. That is an <see cref="InvalidOperationException"/> when accept mode cannot rewrite the call or
/// a scrubber returns <see langword="null"/>, an <see cref="System.IO.InvalidDataException"/> when the source file is not
/// valid text in its encoding, and an <see cref="System.IO.IOException"/> or <see cref="UnauthorizedAccessException"/>
/// when the source file cannot be read or written, another process holds its lock file for the whole wait (about 30
/// seconds), the lock folder fails its checks, or the file changed while accept mode was writing it. The evaluation observes the running test's cancellation token, and is
/// canceled with an <see cref="OperationCanceledException"/>.
/// </remarks>
public sealed class InlineSnapshotAssertion : Assertion<string>
{
    /// <summary>The refusal of options that compare line endings.</summary>
    private const string OrdinalRefusal = "An inline snapshot cannot compare line endings (LineEndingMode = Ordinal): its literal has the line endings of the source file as checked out. Leave LineEndingMode at NormalizeToLF, or use MatchesSnapshot() for output whose line endings are the contract.";

    private readonly InlineSnapshotSite _site;
    private SnapshotOptions _options = SnapshotOptions.Default;
    private List<SnapshotScrubber>? _scrubbers;

    /// <summary>Initializes the assertion.</summary>
    /// <param name="context">The assertion context of the string source.</param>
    /// <param name="site">The call.</param>
    internal InlineSnapshotAssertion(AssertionContext<string> context, InlineSnapshotSite site)
        : base(context)
        => _site = site;

    /// <summary>The call, as the compiler recorded it; for tests.</summary>
    internal InlineSnapshotSite Site => _site;

    /// <summary>Overrides the comparison options. An inline snapshot cannot compare line endings: its literal has the
    /// line endings of the source file as checked out, so <see cref="SnapshotLineEndingMode.Ordinal"/> is refused.</summary>
    /// <param name="options">The options.</param>
    /// <returns>This assertion, to chain on.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> sets <c>LineEndingMode = Ordinal</c>.</exception>
    public InlineSnapshotAssertion WithOptions(SnapshotOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.LineEndingMode is SnapshotLineEndingMode.Ordinal)
            throw new ArgumentException(OrdinalRefusal, nameof(options));
        _options = options;
        Context.ExpressionBuilder.Append(".WithOptions(...)");
        return this;
    }

    /// <summary>Adds a scrubber, applied to the actual value before the comparison, so the literal holds the scrubbed
    /// text. Several calls compose left to right with one shared <see cref="SnapshotScrubberState"/>.</summary>
    /// <param name="scrubber">The scrubber.</param>
    /// <returns>This assertion, to chain on.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scrubber"/> is <see langword="null"/>.</exception>
    public InlineSnapshotAssertion WithScrubber(SnapshotScrubber scrubber)
    {
        ArgumentNullException.ThrowIfNull(scrubber);
        _scrubbers ??= [];
        _scrubbers.Add(scrubber);
        Context.ExpressionBuilder.Append(".WithScrubber(...)");
        return this;
    }

    /// <inheritdoc />
    protected override async Task<AssertionResult> CheckAsync(EvaluationMetadata<string> metadata)
    {
        if (metadata.Exception is not null)
            return AssertionResult.Failed($"threw {metadata.Exception.GetType().Name}", metadata.Exception);

        var content = metadata.Value;
        if (content is null)
            return AssertionResult.Failed("actual content was null");

        var scrubbed = SnapshotAssertionImpl.ApplyScrubbers(content, _scrubbers);
        var result = await InlineSnapshotEvaluator.EvaluateAsync(scrubbed, _site, _options, SnapshotAssertionImpl.TestCancellationToken()).ConfigureAwait(false);
        return result.IsPass ? AssertionResult.Passed : AssertionResult.Failed(result.Describe());
    }

    /// <inheritdoc />
    protected override string GetExpectation() => "to match the inline snapshot";
}
