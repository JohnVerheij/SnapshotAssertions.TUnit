using System.Collections.Concurrent;

namespace Smoke.Consumer;

/// <summary>
/// Smoke tests proving that an external consumer can adopt SnapshotAssertions.TUnit purely via
/// the README's recommended GlobalUsings.cs snippet: no extra <c>using SnapshotAssertions.TUnit;</c>
/// directive at the test-file level, no other wiring. The test class lives in
/// <c>Smoke.Consumer</c> deliberately: SnapshotAssertions.TUnit's own test project is in the
/// <c>SnapshotAssertions.TUnit.Tests</c> namespace, which inherits parent-namespace visibility
/// into <c>SnapshotAssertions.TUnit</c>; that inheritance can mask resolution-pathway bugs.
/// By placing this file in a namespace with no parent relationship to SnapshotAssertions.TUnit,
/// this project is the canonical regression coverage for the resolution-pathway bug class.
/// </summary>
[Category("ConsumerSurface")]
[Timeout(15_000)]
internal sealed class ConsumerSurfaceSmokeTests
{
    /// <summary>Pins that the source-generated <c>MatchesSnapshot()</c> entry point resolves
    /// for an external consumer using only the README's GlobalUsings snippet.</summary>
    [Test]
    public async Task EntryPointMatchesSnapshotResolvesAndPasses(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var expected = Path.Combine(dir, "smoke-entry.expected.txt");
        await File.WriteAllTextAsync(expected, "smoke\n", cancellationToken).ConfigureAwait(false);

        await Assert.That("smoke\n").MatchesSnapshot().AtPath(expected);
    }

    /// <summary>Pins that the <c>MatchesSnapshotFile(string)</c> shorthand extension resolves
    /// for an external consumer.</summary>
    [Test]
    public async Task ShorthandMatchesSnapshotFileResolvesAndPasses(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var expected = Path.Combine(dir, "smoke-shorthand.expected.txt");
        await File.WriteAllTextAsync(expected, "shorthand\n", cancellationToken).ConfigureAwait(false);

        await Assert.That("shorthand\n").MatchesSnapshotFile(expected);
    }

    /// <summary>Pins that the <c>MatchesDocumentBlock(path, begin, end)</c> extension resolves for an external consumer
    /// and compares the lines between the markers.</summary>
    [Test]
    public async Task MatchesDocumentBlockResolvesAndPasses(CancellationToken cancellationToken)
    {
        var dir = CreateTempDirectory();
        var document = Path.Combine(dir, "manual.md");
        await File.WriteAllTextAsync(document, "# Manual\r\n<!-- begin -->\r\n| a |\r\n<!-- end -->\r\n", cancellationToken).ConfigureAwait(false);

        await Assert.That("| a |\n").MatchesDocumentBlock(document, "<!-- begin -->", "<!-- end -->");
    }

    /// <summary>Pins that <see cref="SnapshotOptions.Default"/> resolves for an external
    /// consumer, with line endings ignored. Validates that the framework-agnostic core is reachable transitively.</summary>
    [Test]
    public async Task SnapshotOptionsDefaultResolvesForExternalConsumer(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = SnapshotOptions.Default;
        await Assert.That(options.LineEndingMode).IsEqualTo(SnapshotLineEndingMode.NormalizeToLF);
    }

    /// <summary>Pins that the hand-written <c>MatchesInlineSnapshot(expected)</c> entry point resolves for an external
    /// consumer and compares with the literal, line endings ignored.</summary>
    [Test]
    public async Task MatchesInlineSnapshotResolvesAndPasses(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = "inline\r\n";

        await Assert.That(value).MatchesInlineSnapshot("inline\n");
    }

    /// <summary>Pins that <see cref="Scrubbers.NamedNumbers(IEnumerable{string}, string)"/> resolves for an external
    /// consumer and scrubs before an inline comparison.</summary>
    [Test]
    public async Task NamedNumbersScrubberResolvesAndPasses(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = "gc0=3 ws=4096B";

        await Assert.That(value)
            .MatchesInlineSnapshot("gc0=<count> ws=<bytes>B")
            .WithScrubber(Scrubbers.NamedNumbers(["gc0"], "count"))
            .WithScrubber(Scrubbers.NamedNumbers(["ws"], "bytes"));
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

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "smoke-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        TempDirectories.Add(dir);
        return dir;
    }
}
