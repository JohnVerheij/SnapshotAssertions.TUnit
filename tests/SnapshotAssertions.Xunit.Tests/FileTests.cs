using System;
using System.IO;
using System.Threading.Tasks;
using SnapshotAssertions.Samples;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: Parallelization(Mode = ParallelMode.All)]

namespace SnapshotAssertions.Xunit.Tests;

/// <summary>Tests <c>MatchesSnapshot(...)</c> in xUnit.net: the running test gives the file its name, and a difference is a failure
/// of xUnit.net.</summary>
public sealed class FileTests
{
    /// <summary>A text is compared with the file named after the test.</summary>
    [Fact]
    public async Task Text_IsNamedAfterTheTest() => await Assert.That(new Order(7, "nl").ToText()).MatchesSnapshot();

    /// <summary>A name or a path picks another file.</summary>
    [Fact]
    public async Task NameOrPath_PicksTheFile()
    {
        var order = new Order(8, "nl");

        await Assert.That(order.ToText()).MatchesSnapshot("Order");
        await Assert.That(order).MatchesSnapshot(static order => order.ToText()).AtPath(Path.Combine(AppContext.BaseDirectory, "Snapshots", "Order.expected.txt"));
    }

    /// <summary>A difference is a failure of xUnit.net, with the difference and the call in its message.</summary>
    [Fact]
    public async Task Difference_IsAFailureOfTheFramework()
    {
        var text = new Order(9, "be").ToText();

        var failure = await Assert.ThrowsAsync<FailException>(async () => await Assert.That(text).MatchesSnapshot("Changed"));

        Assert.Contains("Expected to match the snapshot baseline\nbut the snapshot did not match the baseline.\n", failure.Message, StringComparison.Ordinal);
        Assert.Contains("\n Order 9\n-Country: nl\n+Country: be\n", failure.Message, StringComparison.Ordinal);
        Assert.EndsWith("\n\nat Assert.That(text).MatchesSnapshot(\"Changed\")", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A text that is null fails, also when the compiler allows it.</summary>
    [Fact]
    public async Task Null_Fails()
    {
        string? text = null;

        var failure = await Assert.ThrowsAsync<FailException>(async () => await Assert.That(text).MatchesSnapshot("Order"));

        Assert.Contains("but it is null", failure.Message, StringComparison.Ordinal);
    }
}
