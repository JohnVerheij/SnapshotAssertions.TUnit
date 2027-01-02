using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAssertions;

namespace SnapshotAssertions;

/// <summary>
/// The assertion that a text is that of an inline snapshot, a string literal in the test source. Created by
/// <c>MatchesInlineSnapshot(...)</c> on <c>Assert.That(value)</c>. In accept mode it writes a missing or different text into that
/// literal.
/// </summary>
/// <remarks>
/// A misuse or a file problem is not a failed assertion. It comes as its own exception when the assertion is awaited: an
/// <see cref="InvalidOperationException"/> when accept mode cannot rewrite the call or a scrubber returns
/// <see langword="null"/>, an <see cref="System.IO.InvalidDataException"/> when the source file is not valid text in its
/// encoding, and an <see cref="System.IO.IOException"/> or <see cref="UnauthorizedAccessException"/> when the source file cannot
/// be read or written, another process keeps it locked for about 30 seconds, the lock folder fails its checks, or the file
/// changed while accept mode was writing it.
/// </remarks>
public sealed class InlineSnapshotCheck : Assertion<string>
{
    /// <summary>The comparison options.</summary>
    private SnapshotOptions _options = SnapshotOptions.Default;

    /// <summary>The scrubbers in the order they were added, or <see langword="null"/> for none.</summary>
    private List<SnapshotScrubber>? _scrubbers;

    /// <summary>Initializes a new instance of the <see cref="InlineSnapshotCheck"/> class.</summary>
    /// <param name="subject">The subject.</param>
    /// <param name="site">The call.</param>
    internal InlineSnapshotCheck(Subject<string> subject, InlineSnapshotSite site)
        : base(subject, ".MatchesInlineSnapshot(...)")
        => Site = site;

    /// <inheritdoc/>
    protected override string Expectation => "to match the inline snapshot";

    /// <summary>Gets the call, as the compiler recorded it; for tests.</summary>
    internal InlineSnapshotSite Site { get; }

    /// <inheritdoc/>
    public override InlineSnapshotCheck Because(string reason)
    {
        SetReason(reason);
        return this;
    }

    /// <summary>Sets the comparison options. An inline snapshot cannot compare line endings: its literal has those of the source
    /// file as checked out, so <see cref="SnapshotLineEndingMode.Ordinal"/> is refused.</summary>
    /// <param name="options">The options.</param>
    /// <returns>This assertion.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> sets <c>LineEndingMode = Ordinal</c>.</exception>
    public InlineSnapshotCheck WithOptions(SnapshotOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.LineEndingMode is SnapshotLineEndingMode.Ordinal)
            throw new ArgumentException(InlineSnapshotEvaluator.OrdinalRefusal, nameof(options));
        _options = options;
        AddCall(".WithOptions(...)");
        return this;
    }

    /// <summary>Adds a scrubber. It runs before the comparison, so the literal holds the scrubbed text. Several scrubbers run in
    /// the order they were added, each on the text of the one before it. They share one <see cref="SnapshotScrubberState"/>, so
    /// a value that comes back keeps its number.</summary>
    /// <param name="scrubber">The scrubber.</param>
    /// <returns>This assertion.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scrubber"/> is <see langword="null"/>.</exception>
    public InlineSnapshotCheck WithScrubber(SnapshotScrubber scrubber)
    {
        ArgumentNullException.ThrowIfNull(scrubber);
        (_scrubbers ??= []).Add(scrubber);
        AddCall(".WithScrubber(...)");
        return this;
    }

    /// <inheritdoc/>
    protected override async ValueTask<AssertionResult> CheckAsync(string value, CancellationToken cancellationToken)
    {
        var scrubbed = SnapshotRun.ApplyScrubbers(value, _scrubbers);
        var result = await InlineSnapshotEvaluator.EvaluateAsync(scrubbed, Site, _options, cancellationToken).ConfigureAwait(false);
        return result.IsPass ? AssertionResult.Passed : AssertionResult.Failed(MessageText.AfterBut(result.Describe()));
    }
}
