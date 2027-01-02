using System;
using System.Threading.Tasks;
using SnapshotAssertions;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: Parallelization(Mode = ParallelMode.All)]

namespace Smoke.Consumer;

/// <summary>Uses the packed SnapshotAssertions in xUnit.net, as a test project of a consumer does.</summary>
public sealed class SmokeTests
{
    /// <summary>The build copied the snapshot of this test, without a line for it in the project file.</summary>
    [Fact]
    public async Task TextOfTheTest() => await Assert.That("Order 7, nl").MatchesSnapshot();

    /// <summary>A difference is a failure of xUnit.net.</summary>
    [Fact]
    public async Task Difference()
    {
        var failure = await Assert.ThrowsAsync<FailException>(async () => await Assert.That("Order 7, be").MatchesSnapshot("Order"));

        Assert.Contains("\n-Order 7, nl\n+Order 7, be\n", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>The build recorded where the project is, so that the path of a document can start there.</summary>
    [Fact]
    public async Task BlockOfADocument() => await Assert.That("Order 7\nCountry: nl\n").MatchesDocumentBlock("../Shared/Orders.md", "<!-- order -->", "<!-- /order -->");

    /// <summary>A text in the test source, with an ID that differs in every run.</summary>
    [Fact]
    public async Task InlineSnapshot() => await Assert.That($"Order 7, {Guid.NewGuid()}").MatchesInlineSnapshot("Order 7, <guid:0>").WithScrubber(Scrubbers.Guid);
}
