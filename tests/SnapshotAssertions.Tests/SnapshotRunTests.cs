using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core.Enums;

namespace SnapshotAssertions.Tests;

/// <summary>Checks the comparison of a snapshot once its files are known (<see cref="SnapshotRun"/>).</summary>
[Timeout(15_000)]
internal sealed class SnapshotRunTests
{
    /// <summary>
    /// The failure message is the core description followed by exactly one <c>Project baseline:</c> line.
    /// </summary>
    [Test]
    public async Task FindFailure_Mismatch_WithProjectBaseline_AppendsOneLineAfterCoreMessage(CancellationToken ct)
    {
        var (root, paths) = await CreateMismatchAsync(ct);
        try
        {
            var core = await SnapshotRun.FindFailureAsync(
                "actual\n", null, SnapshotOptions.Default, new ResolvedSnapshot(paths), testId: null, ct);
            var projectPath = Path.Combine(root, "proj", "Snapshots", "x.expected.txt");

            var failure = await SnapshotRun.FindFailureAsync(
                "actual\n", null, SnapshotOptions.Default, new ResolvedSnapshot(paths, projectPath), testId: null, ct);

            await Assert.That(core).DoesNotContain("Project baseline:");
            await Assert.That(failure).IsEqualTo(core + "Project baseline: " + projectPath + Environment.NewLine);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A passing evaluation produces no failure, whatever the project baseline.</summary>
    [Test]
    public async Task FindFailure_Match_WithProjectBaseline_Passes(CancellationToken ct)
    {
        var (root, paths) = await CreateMismatchAsync(ct);
        try
        {
            var failure = await SnapshotRun.FindFailureAsync(
                "expected\n", null, SnapshotOptions.Default, new ResolvedSnapshot(paths, "ignored"), testId: null, ct);

            await Assert.That(failure).IsNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A snapshot that passed in accept mode is written to the output copy, whether that is missing (with its
    /// folder), old or already the same, and the actual file of an earlier failing run is deleted.</summary>
    [Test]
    [Arguments(null)]
    [Arguments("old\n")]
    [Arguments("expected\n")]
    public async Task FindFailure_Passed_UpdatesOutputCopy(string? before, CancellationToken ct)
    {
        var (root, paths) = await CreateMismatchAsync(ct);
        try
        {
            var copy = SnapshotFileResolver.ResolveByName(Path.Combine(root, "out", "Snapshots"), "x");
            if (before is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(copy.ExpectedFilePath)!);
                await File.WriteAllTextAsync(copy.ExpectedFilePath, before, ct);
                await File.WriteAllTextAsync(copy.ActualFilePath, "expected\n", ct);
            }

            var failure = await SnapshotRun.FindFailureAsync(
                "expected\r\n", null, SnapshotOptions.Default, new ResolvedSnapshot(paths, OutputCopy: copy), testId: null, ct);

            await Assert.That(failure).IsNull();
            await Assert.That(await File.ReadAllTextAsync(copy.ExpectedFilePath, ct)).IsEqualTo("expected\n");
            await Assert.That(File.Exists(copy.ActualFilePath)).IsFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A snapshot that failed leaves the output copy as it is.</summary>
    [Test]
    public async Task FindFailure_Failed_LeavesOutputCopy(CancellationToken ct)
    {
        var (root, paths) = await CreateMismatchAsync(ct);
        try
        {
            var copy = SnapshotFileResolver.ResolveByName(Path.Combine(root, "out"), "x");

            var failure = await SnapshotRun.FindFailureAsync(
                "actual\n", null, SnapshotOptions.Default, new ResolvedSnapshot(paths, OutputCopy: copy), testId: null, ct);

            await Assert.That(failure).IsNotNull();
            await Assert.That(File.Exists(copy.ExpectedFilePath)).IsFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The baseline itself is accepted, so an output copy that cannot be written does not fail the test.</summary>
    [Test]
    public async Task FindFailure_OutputFolderCannotBeMade_Passes(CancellationToken ct)
    {
        var (root, paths) = await CreateMismatchAsync(ct);
        try
        {
            var notAFolder = Path.Combine(root, "out");
            await File.WriteAllTextAsync(notAFolder, "a file", ct);

            var failure = await SnapshotRun.FindFailureAsync(
                "expected\n", null, SnapshotOptions.Default,
                new ResolvedSnapshot(paths, OutputCopy: SnapshotFileResolver.ResolveByName(notAFolder, "x")), testId: null, ct);

            await Assert.That(failure).IsNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Windows does not let anyone replace a read-only file: the test passes, the copy stays as it is, and no temporary
    /// file is left, also when the baseline is read-only too.</summary>
    [Test]
    [RunOn(OS.Windows)]
    public async Task FindFailure_ReadOnlyOutputCopy_PassesAndLeavesIt(CancellationToken ct)
    {
        var (root, paths) = await CreateMismatchAsync(ct);
        var copy = SnapshotFileResolver.ResolveByName(root, "copy");
        await File.WriteAllTextAsync(copy.ExpectedFilePath, "old\n", ct);
        File.SetAttributes(copy.ExpectedFilePath, FileAttributes.ReadOnly);
        File.SetAttributes(paths.ExpectedFilePath, FileAttributes.ReadOnly);
        try
        {
            var failure = await SnapshotRun.FindFailureAsync(
                "expected\n", null, SnapshotOptions.Default, new ResolvedSnapshot(paths, OutputCopy: copy), testId: null, ct);

            await Assert.That(failure).IsNull();
            await Assert.That(await File.ReadAllTextAsync(copy.ExpectedFilePath, ct)).IsEqualTo("old\n");
            await Assert.That(Directory.GetFiles(root)).Count().IsEqualTo(2);
        }
        finally
        {
            File.SetAttributes(copy.ExpectedFilePath, FileAttributes.Normal);
            File.SetAttributes(paths.ExpectedFilePath, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<(string Root, SnapshotPaths Paths)> CreateMismatchAsync(CancellationToken ct)
    {
        var root = CreateTempDirectory();
        var expected = Path.Combine(root, "x.expected.txt");
        await File.WriteAllTextAsync(expected, "expected\n", ct);
        return (root, SnapshotFileResolver.ResolveByFile(expected));
    }

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "snapshot-impl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
