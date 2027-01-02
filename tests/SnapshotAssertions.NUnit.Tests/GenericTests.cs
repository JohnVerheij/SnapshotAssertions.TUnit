using System;
using System.Threading.Tasks;
using NUnit.Framework;

namespace SnapshotAssertions.NUnit.Tests;

/// <summary>Tests the names of generic tests in NUnit, which the other frameworks of CoreAssertions do not have.</summary>
public sealed class GenericTests
{
    /// <summary>Rows that differ only in the type argument have files of their own.</summary>
    /// <typeparam name="T">The type that the row gives.</typeparam>
    /// <param name="format">The format.</param>
    [TestCase("json", TypeArgs = [typeof(int)])]
    [TestCase("json", TypeArgs = [typeof(Uri)])]
    public async Task Row_IsNamedAfterItsTypeArgumentToo<T>(string format) => await Assert.That($"{typeof(T)} as {format}").MatchesSnapshot();

    /// <summary>A row that shows the type argument has the name that it has in every framework: the hash of its value.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="value">The value.</param>
    [TestCase("nl")]
    [TestCase(7)]
    public async Task Row_IsNamedAfterItsValue<T>(T value) => await Assert.That($"{typeof(T)} {value}").MatchesSnapshot();
}
