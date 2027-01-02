using System;
using System.Threading.Tasks;
using SnapshotAssertions.Samples;
using Xunit;

namespace SnapshotAssertions.Xunit.Aot.Tests;

/// <summary>Tests data rows in the version of xUnit.net for Native AOT, which does not give their arguments: a row needs a
/// name.</summary>
public static class RowTests
{
    /// <summary>A name with the argument tells the rows apart.</summary>
    /// <param name="country">The country of the order.</param>
    [Theory]
    [InlineData("nl")]
    [InlineData("be")]
    public static async Task Row_WithAName(string country)
        => await Assert.That(new Order(7, country)).MatchesSnapshot(static order => order.ToText()).WithName("Row_" + country);

    /// <summary>Without a name there is no file, and the message says what to do.</summary>
    /// <param name="country">The country of the order.</param>
    [Theory]
    [InlineData("nl")]
    [InlineData("be")]
    public static async Task Row_WithoutAName_Throws(string country)
    {
        var misuse = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Assert.That(country).MatchesSnapshot());

        Assert.Contains("RowTests.Row_WithoutAName_Throws. Pass a name for each row with .WithName(", misuse.Message, StringComparison.Ordinal);
    }
}
