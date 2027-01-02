using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace SnapshotAssertions.NUnit.Tests;

/// <summary>Tests a snapshot in a test that NUnit runs again after a failure.</summary>
public sealed class RetryTests
{
    /// <summary>The number of runs of the test.</summary>
    private static int _runs;

    /// <summary>The first run fails and writes the actual text. The second passes and deletes that file, as no failing test needs it
    /// anymore.</summary>
    [Test]
    [Retry(2)]
    public async Task RetryThatPasses_DeletesTheActualFile()
    {
        var actual = Path.Combine(AppContext.BaseDirectory, "Snapshots", "RetryTests.RetryThatPasses_DeletesTheActualFile.actual.txt");
        var isFirst = Interlocked.Increment(ref _runs) is 1;
        Assert.That(File.Exists(actual), Is.EqualTo(!isFirst));

        await Assert.That(isFirst ? "a text of the first run" : "a text").MatchesSnapshot();

        Assert.That(File.Exists(actual), Is.False);
    }
}
