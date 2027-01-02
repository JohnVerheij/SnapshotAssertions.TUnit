using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SnapshotAssertions.Samples;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace SnapshotAssertions.MSTest.Tests;

/// <summary>Tests <c>MatchesSnapshot(...)</c> in MSTest: the running test gives the file its name, and a difference is a failure
/// of MSTest.</summary>
[TestClass]
public sealed class FileTests
{
    /// <summary>A text is compared with the file named after the test.</summary>
    [TestMethod]
    public async Task Text_IsNamedAfterTheTest() => await Assert.That(new Order(7, "nl").ToText()).MatchesSnapshot();

    /// <summary>Every data row has a file of its own.</summary>
    /// <param name="country">The country of the order.</param>
    [TestMethod]
    [DataRow("nl")]
    [DataRow("be")]
    public async Task Row_HasAFileOfItsOwn(string country)
        => await Assert.That(new Order(7, country)).MatchesSnapshot(static order => order.ToText());

    /// <summary>A name or a path picks another file.</summary>
    [TestMethod]
    public async Task NameOrPath_PicksTheFile()
    {
        var order = new Order(8, "nl");

        await Assert.That(order.ToText()).MatchesSnapshot("Order");
        await Assert.That(order).MatchesSnapshot(static order => order.ToText()).AtPath(Path.Combine(AppContext.BaseDirectory, "Snapshots", "Order.expected.txt"));
    }

    /// <summary>A difference is a failure of MSTest, with the difference and the call in its message.</summary>
    [TestMethod]
    public async Task Difference_IsAFailureOfTheFramework()
    {
        var text = new Order(9, "be").ToText();

        var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(async () => await Assert.That(text).MatchesSnapshot("Changed"));

        Assert.Contains("Expected to match the snapshot baseline\nbut the snapshot did not match the baseline.\n", failure.Message, StringComparison.Ordinal);
        Assert.Contains("\n Order 9\n-Country: nl\n+Country: be\n", failure.Message, StringComparison.Ordinal);
        Assert.EndsWith("\n\nat Assert.That(text).MatchesSnapshot(\"Changed\")", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A text that is null fails, also when the compiler allows it.</summary>
    [TestMethod]
    public async Task Null_Fails()
    {
        string? text = null;

        var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(async () => await Assert.That(text).MatchesSnapshot("Order"));

        Assert.Contains("but it is null", failure.Message, StringComparison.Ordinal);
    }
}
