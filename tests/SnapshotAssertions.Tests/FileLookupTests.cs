using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins how a file is found that another evaluation replaces at that moment: on Windows it can be missing for an instant, and
/// is looked for again. The tests with a file start the evaluation while the file is missing and write it right after that. A
/// machine can be too busy to write it within the wait, so they try that a few times: one that finds the file proves the
/// second look, as an evaluation without one never does.
/// </summary>
[Timeout(30_000)]
internal sealed class FileLookupTests
{
    /// <summary>How often a test starts an evaluation without its file.</summary>
    private const int Attempts = 10;

    /// <summary>A file that is there at the first look, or at a later one, is found, and not looked for after that.</summary>
    /// <param name="missing">How many looks do not find it.</param>
    /// <param name="throws">Whether a look that does not find it throws.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(0, false)]
    [Arguments(1, false)]
    [Arguments(2, false)]
    [Arguments(2, true)]
    public async Task Find_ThereAfterSomeLooks_Found(int missing, bool throws, CancellationToken ct)
    {
        var looks = 0;

        var found = await FileLookup.FindAsync(
            () =>
            {
                looks++;
                if (looks <= missing && throws)
                    throw looks is 1 ? new FileNotFoundException("no file") : new DirectoryNotFoundException("no folder");
                return Task.FromResult(looks > missing ? "text" : null);
            },
            looks: 3,
            ct);

        await Assert.That(found).IsEqualTo("text");
        await Assert.That(looks).IsEqualTo(missing + 1);
    }

    /// <summary>A file that stays missing is looked for as often as asked.</summary>
    /// <param name="looks">How often to look.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(1)]
    [Arguments(3)]
    public async Task Find_StaysMissing_Null(int looks, CancellationToken ct)
    {
        var count = 0;

        var found = await FileLookup.FindAsync<string>(
            () =>
            {
                count++;
                throw new FileNotFoundException("no file");
            },
            looks,
            ct);

        await Assert.That(found).IsNull();
        await Assert.That(count).IsEqualTo(looks);
    }

    /// <summary>Only Windows leaves a gap, so only there a file is looked for more than once.</summary>
    [Test]
    public async Task Looks_MoreThanOneOnWindowsOnly(CancellationToken cancellationToken)
        => await Assert.That(FileLookup.Looks).IsEqualTo(OperatingSystem.IsWindows() ? 5 : 1);

    /// <summary>Another failure is not a missing file.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Find_OtherFailure_Thrown(CancellationToken ct)
    {
        var failure = new IOException("in use");

        var exception = await Assert.That(async () => await FileLookup.FindAsync<string>(() => throw failure, looks: 3, ct)).Throws<IOException>();

        await Assert.That(exception).IsSameReferenceAs(failure);
    }

    /// <summary>A canceled search ends in its wait.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Find_Canceled_Throws(CancellationToken ct)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var looks = 0;

        await Assert.That(async () => await FileLookup.FindAsync(
                async () =>
                {
                    looks++;
                    await source.CancelAsync();
                    return (string?)null;
                },
                looks: 3,
                source.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(looks).IsEqualTo(1);
    }

    /// <summary>A baseline that is missing for an instant is compared, not reported as missing.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Baseline_MissingForAnInstant_Compared(CancellationToken ct)
        => await AssertFoundAsync(
            "gap.expected.txt",
            "text\n",
            async path => (await SnapshotEvaluator.EvaluateAsync("text\n", new SnapshotPaths(path, path + ".actual"), SnapshotOptions.Default, acceptModeOverride: false, ct)).Outcome is SnapshotMatchOutcome.Matched,
            ct);

    /// <summary>A document that is missing for an instant is compared, not reported as missing.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Document_MissingForAnInstant_Compared(CancellationToken ct)
        => await AssertFoundAsync(
            "README.md",
            "<!-- begin -->\ntext\n<!-- end -->\n",
            async path => (await DocumentBlockEvaluator.EvaluateAsync("text\n", path, "<!-- begin -->", "<!-- end -->", acceptMode: false, ct)).Outcome is DocumentBlockOutcome.Matched,
            ct);

    /// <summary>A source file that is missing for an instant gets the accepted value of its inline snapshot.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task SourceFile_MissingForAnInstant_Rewritten(CancellationToken ct)
    {
        const string Source = "class C\n{\n    void T()\n    {\n        Assert.That(x).M();\n    }\n}\n";

        await AssertFoundAsync(
            "Tests.cs",
            Source,
            async path =>
            {
                CompiledSourceChecksums.Register(path, CompiledSourceChecksums.Of(Encoding.UTF8.GetBytes(Source)));
                var site = new InlineSnapshotSite { MethodName = "M", FilePath = path, LineNumber = 5, MemberName = "T" };
                try
                {
                    return (await InlineSnapshotEvaluator.EvaluateAsync("new", site, SnapshotOptions.Default, acceptMode: true, ct)).Outcome is SnapshotMatchOutcome.Accepted;
                }
                catch (InvalidOperationException exception) when (exception.Message.Contains("cannot find the source file", StringComparison.Ordinal))
                {
                    return false;
                }
            },
            ct);
    }

    /// <summary>A file that was read and is missing for an instant when it is to be replaced is replaced, not refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task ReadFile_MissingForAnInstant_Replaced(CancellationToken ct)
        => await AssertFoundAsync(
            "README.md",
            "old",
            async path =>
            {
                try
                {
                    await AtomicFile.WriteAsync(path, "new"u8.ToArray(), "old"u8.ToArray(), ct);
                    return true;
                }
                catch (IOException exception) when (exception.Message.Contains("changed while accept mode was writing it", StringComparison.Ordinal))
                {
                    return false;
                }
            },
            ct);

    /// <summary>Starts an evaluation without its file, writes the file, and checks that the evaluation finds it.</summary>
    /// <param name="name">The file's name.</param>
    /// <param name="text">The file's text.</param>
    /// <param name="find">Evaluates the file with the given path, up to the first wait before it returns; whether it found the
    /// file.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>A task that completes when the check is done.</returns>
    private static async Task AssertFoundAsync(string name, string text, Func<string, Task<bool>> find, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Only Windows leaves a file missing for an instant while it is replaced.");
            return;
        }

        var root = Directory.CreateTempSubdirectory("file-lookup-").FullName;
        try
        {
            var found = false;
            for (var attempt = 0; attempt < Attempts && !found; attempt++)
            {
                var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, attempt.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName, name);
                var evaluation = find(path);
                await File.WriteAllTextAsync(path, text, ct);
                found = await evaluation;
            }

            await Assert.That(found).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
