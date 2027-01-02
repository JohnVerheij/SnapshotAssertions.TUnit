using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions.TUnit;
using TUnit.Core.Enums;

namespace SnapshotAssertions.TUnit.Tests;

/// <summary>
/// Checks the snapshot assertion where no TUnit test is current. <c>TestContext.Current</c> is an <c>AsyncLocal</c> that flows
/// from the test, so the call runs on a thread that does not get the execution context of the test.
/// </summary>
[Category("Smoke")]
[Timeout(15_000)]
internal sealed class SnapshotAssertionImplTests
{
    /// <summary>Without a test, a name and a path there is no file to compare with; the message says what to do.</summary>
    [Test]
    public async Task NoTestContext_NoNameOrPath_ThrowsInvalidOperation(CancellationToken ct)
    {
        var exception = await Assert.That(async () =>
        {
            Task run;
            using (ExecutionContext.SuppressFlow())
            {
                run = Task.Run(static async () => await Assert.That("text").MatchesSnapshot(), ct);
            }

            await run;
        }).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("no test is running here").And.Contains(".WithName(");
    }

    /// <summary>Without a test context the test is not known: the actual file of a failure stays when the content matches
    /// after all, as another test can have written it.</summary>
    [Test]
    public async Task Evaluate_NoTestContext_LeavesTheActualFile(CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("snapshot-no-context-");
        try
        {
            var expected = Path.Combine(directory.FullName, "Shared.expected.txt");
            var actual = Path.Combine(directory.FullName, "Shared.actual.txt");
            await File.WriteAllTextAsync(expected, "same\n", ct);

            await Assert.That(await EvaluateWithoutContextAsync("other\n", expected, ct)).IsFalse();
            await Assert.That(await EvaluateWithoutContextAsync("same\n", expected, ct)).IsTrue();

            await Assert.That(await File.ReadAllTextAsync(actual, ct)).IsEqualTo("other\n");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Compares content with a baseline where no test is current.</summary>
    /// <param name="content">The content.</param>
    /// <param name="expected">The path of the baseline.</param>
    /// <param name="ct">A token to cancel the comparison.</param>
    /// <returns>Whether the content matches.</returns>
    private static async Task<bool> EvaluateWithoutContextAsync(string content, string expected, CancellationToken ct)
    {
        Task<bool> evaluation;
        using (ExecutionContext.SuppressFlow())
        {
            evaluation = Task.Run(async () =>
            {
                var result = await SnapshotAssertionImpl.EvaluateAsync(content, scrubbers: null, new SnapshotOptions(), expected, explicitName: null);
                return TestContext.Current is null && result.IsPassed;
            }, ct);
        }

        return await evaluation;
    }
}
