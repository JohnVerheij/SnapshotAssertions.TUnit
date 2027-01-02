using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SnapshotAssertions.MSTest.Tests;

/// <summary>Tests a snapshot in a test that MSTest runs again after a failure.</summary>
[TestClass]
public sealed class RetryTests
{
    /// <summary>The number of runs of the test.</summary>
    private static int _runs;

    /// <summary>The first run fails and writes the actual text. The second passes and deletes that file, as no failing test needs it
    /// anymore.</summary>
    [TestMethod]
    [Retry(1)]
    public async Task RetryThatPasses_DeletesTheActualFile()
    {
        var actual = Path.Combine(AppContext.BaseDirectory, "Snapshots", "RetryTests.RetryThatPasses_DeletesTheActualFile.actual.txt");
        var isFirst = Interlocked.Increment(ref _runs) is 1;
        Assert.AreEqual(!isFirst, File.Exists(actual));

        await Assert.That(isFirst ? "a text of the first run" : "a text").MatchesSnapshot();

        Assert.IsFalse(File.Exists(actual));
    }
}
