using System.Threading.Tasks;
using SnapshotAssertions.Samples;
using Xunit;

namespace SnapshotAssertions.Xunit.Tests;

/// <summary>Tests the snapshots that are not files of their own in xUnit.net: one in the test source, and one in a document of the
/// repository, whose path starts at the directory that the build recorded.</summary>
public sealed class SourceTests
{
    /// <summary>A text is compared with the literal in the call.</summary>
    [Fact]
    public async Task Text_MatchesTheLiteral()
        => await Assert.That(new Order(7, "nl").ToText()).MatchesInlineSnapshot(
            """
            Order 7
            Country: nl

            """);

    /// <summary>A text is compared with the lines between two markers of a document.</summary>
    [Fact]
    public async Task Text_MatchesTheBlockOfTheDocument()
        => await Assert.That(new Order(7, "nl").ToText()).MatchesDocumentBlock("../Shared/Orders.md", "<!-- order -->", "<!-- /order -->");
}
