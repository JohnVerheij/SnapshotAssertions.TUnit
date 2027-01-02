using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions.Tests;

/// <summary>Checks <c>MatchesInlineSnapshot(...)</c> and <c>MatchesDocumentBlock(...)</c> on <c>Assert.That(value)</c> of
/// CoreAssertions. What they compare and write is checked with their evaluators.</summary>
[Timeout(15_000)]
internal sealed class InlineSnapshotCheckTests
{
    private const string Begin = "<!-- begin -->";
    private const string End = "<!-- end -->";

    /// <summary>The compiler fills in the call, which accept mode needs to find the literal.</summary>
    [Test]
    public async Task MatchesInlineSnapshot_KnowsItsCall(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var site = new FakeFramework().That("a").MatchesInlineSnapshot("a").Site;

        await Assert.That(site.MethodName).IsEqualTo("MatchesInlineSnapshot");
        await Assert.That(Path.GetFileName(site.FilePath)).IsEqualTo("InlineSnapshotCheckTests.cs");
        await Assert.That(site.LineNumber).IsEqualTo(22);
        await Assert.That(site.MemberName).IsEqualTo(nameof(MatchesInlineSnapshot_KnowsItsCall));
        await Assert.That(site.Expected).IsEqualTo("a");
        await Assert.That(site.ExpectedExpression).IsEqualTo("\"a\"");
    }

    /// <summary>The same text passes, whatever the line endings, with the scrubbers and options that are given.</summary>
    [Test]
    public async Task MatchesInlineSnapshot_Match_ReturnsTheValue(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var framework = new FakeFramework();
        const string Text = "ID 3f2504e0-4f89-41d3-9a0c-0305e82c3301\r\n";

        await Assert.That(await framework.That("a\r\nb").MatchesInlineSnapshot("a\nb")).IsEqualTo("a\r\nb");
        await framework.That(Text).MatchesInlineSnapshot("id <guid:0>\n")
            .WithScrubber(Scrubbers.Guid)
            .WithScrubber(Scrubbers.Default)
            .WithOptions(SnapshotOptions.Default with { Normalizer = static text => text.ToUpperInvariant() });
    }

    /// <summary>The whole message of a difference, and that of a call without a text and of a value that is
    /// <see langword="null"/>.</summary>
    [Test]
    public async Task MatchesInlineSnapshot_Failure_MessageIsPinned(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var framework = new FakeFramework();
        string? nothing = null;

        var mismatch = await SnapshotCheckTests.FailureOfAsync(async () => await framework.That("a").MatchesInlineSnapshot("b").WithScrubber(Scrubbers.Default));
        var missing = await SnapshotCheckTests.FailureOfAsync(async () => await framework.That("a").MatchesInlineSnapshot());
        var none = await SnapshotCheckTests.FailureOfAsync(async () => await framework.That(nothing).MatchesInlineSnapshot("b"));

        await Assert.That(mismatch).StartsWith("Expected to match the inline snapshot\nbut the inline snapshot did not match.\n  Call: ");
        await Assert.That(mismatch).Contains("\n-b\n+a\n");
        await Assert.That(mismatch).EndsWith("\n\nat Assert.That(value).MatchesInlineSnapshot(...).WithScrubber(...)");
        await Assert.That(missing).Contains("\nbut the inline snapshot has no expected value.\n");
        await Assert.That(none).IsEqualTo("Expected to match the inline snapshot\nbut it is null\n\nat Assert.That(value).MatchesInlineSnapshot(...)");
    }

    /// <summary>An inline snapshot cannot compare line endings.</summary>
    [Test]
    public async Task MatchesInlineSnapshot_OrdinalLineEndings_Throws(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var assertion = new FakeFramework().That("a").MatchesInlineSnapshot("a");

        var exception = await Assert.That(() => assertion.WithOptions(new SnapshotOptions { LineEndingMode = SnapshotLineEndingMode.Ordinal }))
            .Throws<ArgumentException>();

        await Assert.That(exception!.Message).Contains("An inline snapshot cannot compare line endings");
        await Assert.That(exception.ParamName).IsEqualTo("options");
    }

    /// <summary>The block between the markers is what is compared.</summary>
    [Test]
    public async Task MatchesDocumentBlock_ComparesTheBlock(CancellationToken cancellationToken)
    {
        var folder = Directory.CreateTempSubdirectory("document-block-check-").FullName;
        try
        {
            var path = Path.Combine(folder, "manual.md");
            await File.WriteAllTextAsync(path, $"{Begin}\n| a |\n{End}\n", cancellationToken);
            var framework = new FakeFramework();
            string? nothing = null;

            await Assert.That(await framework.That("| a |\n").MatchesDocumentBlock(path, Begin, End)).IsEqualTo("| a |\n");
            var mismatch = await SnapshotCheckTests.FailureOfAsync(async () => await framework.That("| b |\n").MatchesDocumentBlock(path, Begin, End));
            var none = await SnapshotCheckTests.FailureOfAsync(async () => await framework.That(nothing).MatchesDocumentBlock(path, Begin, End));

            await Assert.That(mismatch).StartsWith("Expected to match the block between the document's markers\nbut the document block did not match.\n  Document: ");
            await Assert.That(mismatch).EndsWith($"\n\nat Assert.That(value).MatchesDocumentBlock(\"{path}\", ...)");
            await Assert.That(none).Contains("\nbut it is null\n");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>What no document can match is reported at the call.</summary>
    [Test]
    [Arguments(" ", "b", "e", "documentPath")]
    [Arguments("d", "", "e", "beginMarker")]
    [Arguments("d", "b", "", "endMarker")]
    [Arguments("d", "b\n", "e", "beginMarker")]
    [Arguments("d", "b", "e\r", "endMarker")]
    [Arguments("d", "b", "b", "endMarker")]
    public async Task MatchesDocumentBlock_InvalidArgument_Throws(string path, string begin, string end, string parameter, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var subject = new FakeFramework().That("a");

        var exception = await Assert.That(() => subject.MatchesDocumentBlock(path, begin, end)).Throws<ArgumentException>();

        await Assert.That(exception!.ParamName).IsEqualTo(parameter);
    }
}
