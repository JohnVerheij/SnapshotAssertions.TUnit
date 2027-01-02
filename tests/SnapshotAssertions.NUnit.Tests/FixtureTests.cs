using System.Threading.Tasks;
using NUnit.Framework;
using SnapshotAssertions.Samples;

namespace SnapshotAssertions.NUnit.Tests;

/// <summary>Tests a test class that NUnit runs once for every country: each has a file of its own.</summary>
/// <param name="country">The country of the order.</param>
[TestFixture("nl")]
[TestFixture("be")]
public sealed class FixtureTests(string country)
{
    /// <summary>The arguments of the class are part of the name.</summary>
    [Test]
    public async Task Text_IsNamedAfterTheClassToo() => await Assert.That(new Order(7, country).ToText()).MatchesSnapshot();
}
