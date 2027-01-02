using System.Threading;
using CoreAssertions;
using TUnit.Assertions.Exceptions;

namespace SnapshotAssertions.Tests;

/// <summary>A test framework for the tests of the assertions on <c>Assert.That(value)</c> of CoreAssertions: it throws on a
/// failure.</summary>
/// <param name="test">The test that runs, or <see langword="null"/> for none.</param>
/// <param name="cancellationToken">The token that ends it.</param>
internal sealed class FakeFramework(RunningTest? test = null, CancellationToken cancellationToken = default) : ITestFramework
{
    /// <inheritdoc/>
    public RunningTest? CurrentTest => test;

    /// <inheritdoc/>
    public CancellationToken CancellationToken => cancellationToken;

    /// <summary>Starts an assertion, as the <c>Assert.That</c> of a framework package does.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="value">The value.</param>
    /// <returns>The subject.</returns>
    public Subject<T> That<T>(T? value) => Subject.Create(value, this, "value");

    /// <inheritdoc/>
    public void Fail(string message) => throw new AssertionException(message);
}
