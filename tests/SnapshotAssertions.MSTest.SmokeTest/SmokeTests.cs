using System;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SnapshotAssertions;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Smoke.Consumer;

/// <summary>Uses the packed SnapshotAssertions in MSTest, as a test project of a consumer does.</summary>
[TestClass]
public sealed class SmokeTests
{
    /// <summary>The build copied the snapshot of this test, without a line for it in the project file.</summary>
    [TestMethod]
    public async Task TextOfTheTest() => await Assert.That("Order 7, nl").MatchesSnapshot();

    /// <summary>A difference is a failure of MSTest.</summary>
    [TestMethod]
    public async Task Difference()
    {
        var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(async () => await Assert.That("Order 7, be").MatchesSnapshot("Order"));

        Assert.Contains("\n-Order 7, nl\n+Order 7, be\n", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>The build recorded where the project is, so that the path of a document can start there.</summary>
    [TestMethod]
    public async Task BlockOfADocument() => await Assert.That("Order 7\nCountry: nl\n").MatchesDocumentBlock("../Shared/Orders.md", "<!-- order -->", "<!-- /order -->");

    /// <summary>A text in the test source, with an ID that differs in every run.</summary>
    [TestMethod]
    public async Task InlineSnapshot() => await Assert.That($"Order 7, {Guid.NewGuid()}").MatchesInlineSnapshot("Order 7, <guid:0>").WithScrubber(Scrubbers.Guid);
}
