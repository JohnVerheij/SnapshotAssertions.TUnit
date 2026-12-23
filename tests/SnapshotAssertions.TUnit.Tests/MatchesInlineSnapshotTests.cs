using System;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;
using TUnit.Assertions.Exceptions;

namespace SnapshotAssertions.TUnit.Tests;

/// <summary>
/// Pins <c>MatchesInlineSnapshot</c> where it does not depend on accept mode: values that match the literal in this file
/// (so accept mode, when a developer runs with it, finds nothing to write), the chain, and the argument checks. The
/// tests that fail an inline snapshot or accept one point the call at a temporary file; they are in
/// <see cref="InlineAcceptEndToEndTests"/>.
/// </summary>
[Category("Smoke")]
[Timeout(10_000)]
internal sealed class MatchesInlineSnapshotTests
{
    /// <summary>Each literal form matches its value; line endings are not compared.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task LiteralForms_Match(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var one = "Order(id=42)";
        var quoted = "a \"b\" \\c";
        var lines = "a\r\nb\r\n";

        await Assert.That(one).MatchesInlineSnapshot("Order(id=42)");
        await Assert.That(one).MatchesInlineSnapshot(expected: @"Order(id=42)");
        await Assert.That(quoted).MatchesInlineSnapshot("""a "b" \c""");
        await Assert.That(lines).MatchesInlineSnapshot("""
            a
            b

            """);
    }

    /// <summary>A scrubber runs on the value before the comparison, and options replace the defaults.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Chain_ScrubberAndOptions(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var value = "id=11111111-2222-3333-4444-555555555555 gc0=3\n";

        await Assert.That(value)
            .MatchesInlineSnapshot("id=<guid:0> gc0=<count>")
            .WithScrubber(Scrubbers.Guid)
            .WithScrubber(Scrubbers.NamedNumbers(["gc0"], "count"))
            .WithOptions(SnapshotOptions.NormalizedLineEndings);
    }

    /// <summary>Options that compare line endings are refused at the call.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task WithOptions_Ordinal_Throws(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ordinal = SnapshotOptions.Default with { LineEndingMode = SnapshotLineEndingMode.Ordinal };

        var exception = await Assert.That(async () => await Assert.That("a").MatchesInlineSnapshot("a").WithOptions(ordinal)).Throws<ArgumentException>();

        await Assert.That(exception!.Message).Contains("cannot compare line endings");
        await Assert.That(exception.ParamName).IsEqualTo("options");
    }

    /// <summary>A null source, options or scrubber is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task NullArguments_Throw(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        await Assert.That(() => global::TUnit.Assertions.Extensions.MatchesInlineSnapshotExtensions.MatchesInlineSnapshot(null!)).Throws<ArgumentNullException>();
        await Assert.That(async () => await Assert.That("a").MatchesInlineSnapshot("a").WithOptions(null!)).Throws<ArgumentNullException>();
        await Assert.That(async () => await Assert.That("a").MatchesInlineSnapshot("a").WithScrubber(null!)).Throws<ArgumentNullException>();
    }

    /// <summary>A null value fails without looking at the source file.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task NullValue_Fails(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? value = null;

        var exception = await Assert.That(async () => await Assert.That(value!).MatchesInlineSnapshot("a"))
            .Throws<AssertionException>();

        await Assert.That(exception!.Message).Contains("actual content was null").And.Contains(".MatchesInlineSnapshot(...)");
    }

    /// <summary>A source that throws fails with the exception's type, without looking at the source file.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task ThrowingSource_Fails(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Func<Task<string?>> source = () => Task.FromException<string?>(new InvalidOperationException("no value"));

        var exception = await Assert.That(async () => await Assert.That(source).MatchesInlineSnapshot("a"))
            .Throws<AssertionException>();

        await Assert.That(exception!.Message).Contains("threw InvalidOperationException");
    }

    /// <summary>A scrubber that returns <see langword="null"/> is a misuse, not a failed comparison.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task NullScrubberResult_Throws(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        await Assert.That(async () => await Assert.That("a").MatchesInlineSnapshot("a").WithScrubber(new NullScrubber()))
            .Throws<InvalidOperationException>();
    }

    /// <summary>
    /// What the compiler records for a real call, in a chain over several lines and with a comment before the argument,
    /// is what the locator finds in this file: the method name's line, and the argument's text without the comment.
    /// </summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompilerRecordedSite_IsFoundByTheLocator(CancellationToken ct)
    {
        var value = "x";
        InlineSnapshotAssertion? assertion = null;
        await Keep(Assert.That(value)
            .MatchesInlineSnapshot(/* the value */ "x")
            .WithOptions(SnapshotOptions.Default));
        var site = assertion!.Site;

        var text = await System.IO.File.ReadAllTextAsync(SourcePathResolver.Resolve(site.FilePath, AppContext.BaseDirectory)!, ct);
        if (!CSharpSourceScanner.TryScan(text, out var tokens, out _))
            throw new InvalidOperationException("This test file cannot be scanned.");
        var calls = InlineSnapshotLocator.FindCalls(text, tokens, site.MethodName, 0, tokens.Count - 1).FindAll(call => call.Line == site.LineNumber);

        await Assert.That(site.MemberName).IsEqualTo(nameof(CompilerRecordedSite_IsFoundByTheLocator));
        await Assert.That(site.ExpectedExpression).IsEqualTo("\"x\"");
        await Assert.That(calls).Count().IsEqualTo(1);
        await Assert.That(InlineSnapshotLocator.ArgumentText(text, calls[0])).IsEqualTo(site.ExpectedExpression);

        InlineSnapshotAssertion Keep(InlineSnapshotAssertion kept) => assertion = kept;
    }

    /// <summary>A scrubber that returns <see langword="null"/>.</summary>
    private sealed class NullScrubber : SnapshotScrubber
    {
        /// <inheritdoc />
        public override string Apply(string input, SnapshotScrubberState state) => null!;
    }
}
