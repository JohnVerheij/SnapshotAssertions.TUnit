using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using NUnit.Framework.Internal;
using SnapshotAssertions;

[assembly: Parallelizable(ParallelScope.All)]
[assembly: FixtureLifeCycle(LifeCycle.InstancePerTestCase)]

namespace Smoke.Consumer;

/// <summary>Uses the packed SnapshotAssertions in NUnit, as a test project of a consumer does.</summary>
public sealed class SmokeTests
{
    /// <summary>The number of tests that ran.</summary>
    private static int _finished;

    /// <summary>Gets the number of tests that ran.</summary>
    internal static int Finished => _finished;

    /// <summary>Counts the test.</summary>
    [TearDown]
    public void Count() => Interlocked.Increment(ref _finished);

    /// <summary>The build copied the snapshot of this test, without a line for it in the project file.</summary>
    [Test]
    public async Task TextOfTheTest() => await Assert.That("Order 7, nl").MatchesSnapshot();

    /// <summary>A difference is a failure of NUnit.</summary>
    [Test]
    public async Task Difference()
    {
        // The isolated context keeps the failure out of the result of this test.
        using (new TestExecutionContext.IsolatedContext())
        {
            var failure = await Assert.ThrowsAsync<AssertionException>(async () => await Assert.That("Order 7, be").MatchesSnapshot("Order"));

            Assert.That(failure!.Message, Does.Contain("\n-Order 7, nl\n+Order 7, be\n"));
        }
    }

    /// <summary>The build recorded where the project is, so that the path of a document can start there.</summary>
    [Test]
    public async Task BlockOfADocument() => await Assert.That("Order 7\nCountry: nl\n").MatchesDocumentBlock("../Shared/Orders.md", "<!-- order -->", "<!-- /order -->");

    /// <summary>A text in the test source, with an ID that differs in every run.</summary>
    [Test]
    public async Task InlineSnapshot() => await Assert.That($"Order 7, {System.Guid.NewGuid()}").MatchesInlineSnapshot("Order 7, <guid:0>").WithScrubber(Scrubbers.Guid);
}
