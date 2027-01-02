using System;
using System.Threading.Tasks;
using NUnit.Framework;

namespace SnapshotAssertions.NUnit.Tests;

/// <summary>Tests a generic test class, which NUnit runs once for every type argument: each has a file of its own.</summary>
/// <typeparam name="T">The type argument.</typeparam>
[TestFixture(typeof(int))]
[TestFixture(typeof(Uri))]
public sealed class GenericFixtureTests<T>
{
    /// <summary>The type argument of the class is part of the name.</summary>
    [Test]
    public async Task Text_IsNamedAfterTheTypeArgument() => await Assert.That($"{typeof(T)}").MatchesSnapshot();
}
