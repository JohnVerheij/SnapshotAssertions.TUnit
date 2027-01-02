using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.TUnit.Tests;

/// <summary>Checks the default name of a generic test method that takes its type argument from its arguments.</summary>
[Timeout(15_000)]
internal sealed class InferredGenericNameTests
{
    /// <summary>The name is that of the arguments alone, as in MSTest, NUnit and xUnit.net.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    [Test]
    [Arguments("nl")]
    [Arguments(7)]
    public async Task DefaultName_HasTheArguments<T>(T value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var expected = SnapshotFileResolver.ResolveByTest(
            "snapshots", nameof(InferredGenericNameTests), nameof(DefaultName_HasTheArguments), [value]);

        await Assert.That(LifecycleTests.ResolveDefaultName()).IsEqualTo(Path.GetFileName(expected.ExpectedFilePath));
    }
}
