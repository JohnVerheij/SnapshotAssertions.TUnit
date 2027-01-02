using System;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using NUnit.Framework.Internal;
using SnapshotAssertions.Samples;

[assembly: Parallelizable(ParallelScope.All)]
[assembly: FixtureLifeCycle(LifeCycle.InstancePerTestCase)]

namespace SnapshotAssertions.NUnit.Tests;

/// <summary>Tests <c>MatchesSnapshot(...)</c> in NUnit: the running test gives the file its name, and a difference is a failure
/// of NUnit.</summary>
public sealed class FileTests
{
    /// <summary>A text is compared with the file named after the test.</summary>
    [Test]
    public async Task Text_IsNamedAfterTheTest() => await Assert.That(new Order(7, "nl").ToText()).MatchesSnapshot();

    /// <summary>Every data row has a file of its own.</summary>
    /// <param name="country">The country of the order.</param>
    [TestCase("nl")]
    [TestCase("be")]
    public async Task Row_HasAFileOfItsOwn(string country)
        => await Assert.That(new Order(7, country)).MatchesSnapshot(static order => order.ToText());

    /// <summary>A name or a path picks another file.</summary>
    [Test]
    public async Task NameOrPath_PicksTheFile()
    {
        var order = new Order(8, "nl");

        await Assert.That(order.ToText()).MatchesSnapshot("Order");
        await Assert.That(order).MatchesSnapshot(static order => order.ToText()).AtPath(Path.Combine(AppContext.BaseDirectory, "Snapshots", "Order.expected.txt"));
    }

    /// <summary>A difference is a failure of NUnit, with the difference and the call in its message.</summary>
    [Test]
    public async Task Difference_IsAFailureOfTheFramework()
    {
        var text = new Order(9, "be").ToText();

        // The isolated context keeps the failure out of the result of this test.
        using (new TestExecutionContext.IsolatedContext())
        {
            var failure = await Assert.ThrowsAsync<AssertionException>(async () => await Assert.That(text).MatchesSnapshot("Changed"));

            Assert.That(failure!.Message, Does.Contain("Expected to match the snapshot baseline\nbut the snapshot did not match the baseline.\n"));
            Assert.That(failure.Message, Does.Contain("\n Order 9\n-Country: nl\n+Country: be\n"));
            Assert.That(failure.Message, Does.EndWith("\n\nat Assert.That(text).MatchesSnapshot(\"Changed\")"));
        }
    }

    /// <summary>A text that is null fails, also when the compiler allows it.</summary>
    [Test]
    public async Task Null_Fails()
    {
        string? text = null;

        // The isolated context keeps the failure out of the result of this test.
        using (new TestExecutionContext.IsolatedContext())
        {
            var failure = await Assert.ThrowsAsync<AssertionException>(async () => await Assert.That(text).MatchesSnapshot("Order"));

            Assert.That(failure!.Message, Does.Contain("but it is null"));
        }
    }
}
