using System.Threading.Tasks;
using SnapshotAssertions.Samples;
using Xunit;

namespace SnapshotAssertions.Xunit.Tests;

/// <summary>Tests data rows in xUnit.net. The version for Native AOT does not give their arguments, so it has tests of its
/// own.</summary>
public sealed class RowTests
{
    /// <summary>Every data row has a file of its own.</summary>
    /// <param name="country">The country of the order.</param>
    [Theory]
    [InlineData("nl")]
    [InlineData("be")]
    public async Task Row_HasAFileOfItsOwn(string country)
        => await Assert.That(new Order(7, country)).MatchesSnapshot(static order => order.ToText());
}
