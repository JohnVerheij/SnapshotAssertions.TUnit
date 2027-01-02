using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;
using SnapshotAssertions.TUnit;

namespace SnapshotAssertions.TUnit.Tests;

/// <summary>
/// Checks the default name of a generic test class and a generic test method: every type argument has a snapshot of its own, as
/// what the test snapshots can depend on it.
/// </summary>
/// <typeparam name="T">The type argument of the class.</typeparam>
[GenerateGenericTest(typeof(int))]
[GenerateGenericTest(typeof(string))]
[Timeout(15_000)]
internal sealed class GenericNameTests<T>
{
    /// <summary>The name has a hash of the type argument between the class and the method.</summary>
    [Test]
    public async Task DefaultName_DiffersPerTypeArgument(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var expected = SnapshotFileResolver.ResolveByTest(
            "snapshots", "GenericNameTests`1", [typeof(T)], nameof(DefaultName_DiffersPerTypeArgument), testMethodArguments: null);

        await Assert.That(LifecycleTests.ResolveDefaultName()).IsEqualTo(Path.GetFileName(expected.ExpectedFilePath));
        await Assert.That(LifecycleTests.ResolveDefaultName()).IsNotEqualTo(
            "GenericNameTests`1." + nameof(DefaultName_DiffersPerTypeArgument) + SnapshotFileResolver.ExpectedExtension);
    }

    /// <summary>The name of a test with type arguments of its own ends with a hash of them.</summary>
    /// <typeparam name="TMethod">The type argument of the method.</typeparam>
    [Test]
    [GenerateGenericTest(typeof(long))]
    [GenerateGenericTest(typeof(Uri))]
    public async Task DefaultName_DiffersPerTypeArgumentOfTheMethod<TMethod>(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var expected = SnapshotFileResolver.ResolveByTest(
            "snapshots",
            "GenericNameTests`1",
            [typeof(T)],
            nameof(DefaultName_DiffersPerTypeArgumentOfTheMethod),
            [typeof(TMethod) == typeof(long) ? "<long>" : "<Uri>"]);

        await Assert.That(LifecycleTests.ResolveDefaultName()).IsEqualTo(Path.GetFileName(expected.ExpectedFilePath));
    }

    /// <summary>With arguments too: rows that differ only in the type argument have names of their own.</summary>
    /// <typeparam name="TMethod">The type argument of the method.</typeparam>
    [Test]
    [GenerateGenericTest(typeof(long))]
    [GenerateGenericTest(typeof(Uri))]
    [Arguments("json")]
    public async Task DefaultName_HasTheTypeArgumentThatTheTestGives<TMethod>(string format, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var expected = SnapshotFileResolver.ResolveByTest(
            "snapshots",
            "GenericNameTests`1",
            [typeof(T)],
            nameof(DefaultName_HasTheTypeArgumentThatTheTestGives),
            [typeof(TMethod) == typeof(long) ? "<long>" : "<Uri>", format]);

        await Assert.That(LifecycleTests.ResolveDefaultName()).IsEqualTo(Path.GetFileName(expected.ExpectedFilePath));
    }

    /// <summary>The attribute of the class counts for its generic tests too, also when TUnit chooses the type argument by the
    /// arguments.</summary>
    /// <typeparam name="TMethod">The type argument of the method.</typeparam>
    [Test]
    [Arguments("nl")]
    public async Task DefaultName_HasTheTypeArgument_WithTheAttributeOnTheClass<TMethod>(TMethod country, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var expected = SnapshotFileResolver.ResolveByTest(
            "snapshots",
            "GenericNameTests`1",
            [typeof(T)],
            nameof(DefaultName_HasTheTypeArgument_WithTheAttributeOnTheClass),
            ["<string>", country]);

        await Assert.That(LifecycleTests.ResolveDefaultName()).IsEqualTo(Path.GetFileName(expected.ExpectedFilePath));
    }
}
