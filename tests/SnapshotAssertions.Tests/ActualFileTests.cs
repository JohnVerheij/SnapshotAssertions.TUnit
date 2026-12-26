using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions.Tests;

/// <summary>
/// When the <c>.actual</c> file of a snapshot goes and when it stays: tests can share it, and the message of a failing one
/// points to it.
/// </summary>
[Timeout(30_000)]
internal sealed class ActualFileTests : IDisposable
{
    private readonly string _directory;

    private readonly SnapshotPaths _paths;

    /// <summary>Creates a folder with a baseline.</summary>
    public ActualFileTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "actual-file-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _paths = SnapshotFileResolver.ResolveByName(_directory, "shared");
        File.WriteAllText(_paths.ExpectedFilePath, "content\n");
    }

    /// <summary>Removes the folder.</summary>
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>A file of an earlier run goes when a test passes, whether that is known or not, and the next one that fails
    /// writes it again.</summary>
    /// <param name="test">The test.</param>
    /// <param name="accept">Whether it accepts its value.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments("one", false)]
    [Arguments("one", true)]
    [Arguments(null, false)]
    [Arguments(null, true)]
    public async Task Pass_FileOfAnEarlierRun_IsDeleted(string? test, bool accept, CancellationToken cancellationToken)
    {
        await WriteOldFileAsync(cancellationToken);

        await PassAsync(test, accept, cancellationToken);
        var deleted = !File.Exists(_paths.ActualFilePath);
        await FailAsync(test, "again\n", cancellationToken);

        await Assert.That(deleted).IsTrue();
        await Assert.That(await ReadActualAsync(cancellationToken)).IsEqualTo("again\n");
    }

    /// <summary>The file of a failing test stays when another one passes after it, also on a disk that keeps another time.
    /// Without a known test, that is every other one.</summary>
    /// <param name="failing">The test that fails.</param>
    /// <param name="passing">The test that passes.</param>
    /// <param name="accept">Whether that one accepts its value.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments("one", "two", false)]
    [Arguments("one", "two", true)]
    [Arguments("one", null, false)]
    [Arguments(null, "two", false)]
    [Arguments(null, null, false)]
    [Arguments(null, null, true)]
    public async Task Pass_FileOfAnotherFailingTest_Stays(string? failing, string? passing, bool accept, CancellationToken cancellationToken)
    {
        await FailAsync(failing, "other\n", cancellationToken);
        File.SetLastWriteTimeUtc(_paths.ActualFilePath, DateTime.UtcNow.AddDays(-1));

        await PassAsync(passing, accept, cancellationToken);

        await Assert.That(File.Exists(_paths.ActualFilePath)).IsTrue();
        await Assert.That(await ReadActualAsync(cancellationToken)).IsEqualTo("other\n");
    }

    /// <summary>A test that failed and then passes, as a retried one, deletes its file.</summary>
    /// <param name="accept">Whether it accepts its value.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Pass_TestThatFailedBefore_DeletesItsFile(bool accept, CancellationToken cancellationToken)
    {
        await FailAsync("one", "first\n", cancellationToken);
        await FailAsync("one", "second\n", cancellationToken);

        await PassAsync("one", accept, cancellationToken);

        await Assert.That(File.Exists(_paths.ActualFilePath)).IsFalse();
    }

    /// <summary>With two tests that failed, the file goes when the last of them passes.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task Pass_TwoTestsFailedBefore_TheLastOneDeletesTheFile(CancellationToken cancellationToken)
    {
        await FailAsync("one", "first\n", cancellationToken);
        await FailAsync("two", "second\n", cancellationToken);

        await PassAsync("two", accept: false, cancellationToken);
        var kept = File.Exists(_paths.ActualFilePath);
        await PassAsync("one", accept: false, cancellationToken);

        await Assert.That(kept).IsTrue();
        await Assert.That(File.Exists(_paths.ActualFilePath)).IsFalse();
    }

    /// <summary>A file that another process (the run of another target framework) wrote since this one started stays, also
    /// when it took the place of one of this process.</summary>
    /// <param name="failedBefore">Whether the test that passes failed before.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Pass_FileOfAnotherProcess_Stays(bool failedBefore, CancellationToken cancellationToken)
    {
        if (failedBefore)
        {
            await FailAsync("one", "ours\n", cancellationToken);
        }

        await File.WriteAllTextAsync(_paths.ActualFilePath, "theirs\n", cancellationToken);
        File.SetLastWriteTimeUtc(_paths.ActualFilePath, DateTime.UtcNow.AddMinutes(1));

        await PassAsync("one", accept: false, cancellationToken);

        await Assert.That(File.Exists(_paths.ActualFilePath)).IsTrue();
        await Assert.That(await ReadActualAsync(cancellationToken)).IsEqualTo("theirs\n");
    }

    /// <summary>A file that another process puts in the place of one of this process right after its write is not taken for
    /// the one of this process: it stays when the test passes.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task Pass_FileReplacedRightAfterTheWrite_Stays(CancellationToken cancellationToken)
    {
        await ActualFile.WriteAsync(
            _paths.ActualFilePath,
            "ours\n"u8.ToArray(),
            "one",
            static (source, target) =>
            {
                AtomicFile.MoveOver(source, target);
                File.WriteAllText(target, "theirs\n");
                File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(1));
            },
            cancellationToken);

        await PassAsync("one", accept: false, cancellationToken);

        await Assert.That(await ReadActualAsync(cancellationToken)).IsEqualTo("theirs\n");
    }

    /// <summary>Each file that this process wrote goes, not only the one it noted last: two writes can end in another order
    /// than they replaced the file.</summary>
    /// <param name="first">Whether the file is that of the first write.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Pass_FileOfEitherWrite_IsDeleted(bool first, CancellationToken cancellationToken)
    {
        await FailAsync("one", "first\n", cancellationToken);
        var writtenFirst = File.GetLastWriteTimeUtc(_paths.ActualFilePath);
        await FailAsync("one", "second\n", cancellationToken);
        if (first)
        {
            File.SetLastWriteTimeUtc(_paths.ActualFilePath, writtenFirst);
        }

        await PassAsync("one", accept: false, cancellationToken);

        await Assert.That(File.Exists(_paths.ActualFilePath)).IsFalse();
    }

    /// <summary>A write that fails leaves no trace: another test that passes deletes the file of an earlier run.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task Pass_WriteOfAnotherTestFailed_OldFileIsDeleted(CancellationToken cancellationToken)
    {
        await WriteOldFileAsync(cancellationToken);
        await Assert.That(() => FailToWriteAsync("one", cancellationToken)).ThrowsExactly<InvalidOperationException>();
        await Assert.That(await ReadActualAsync(cancellationToken)).IsEqualTo("old\n");

        await PassAsync("two", accept: false, cancellationToken);

        await Assert.That(File.Exists(_paths.ActualFilePath)).IsFalse();
    }

    /// <summary>A test whose earlier write worked still needs that file after a later write of it failed.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task Pass_LaterWriteOfAFailingTestFailed_FileStaysUntilThatTestPasses(CancellationToken cancellationToken)
    {
        await FailAsync("one", "first\n", cancellationToken);
        await Assert.That(() => FailToWriteAsync("one", cancellationToken)).ThrowsExactly<InvalidOperationException>();

        await PassAsync("two", accept: false, cancellationToken);
        await Assert.That(await ReadActualAsync(cancellationToken)).IsEqualTo("first\n");

        await PassAsync("one", accept: false, cancellationToken);
        await Assert.That(File.Exists(_paths.ActualFilePath)).IsFalse();
    }

    /// <summary>A test that passes while another one waits to write the file does not wait for it, and leaves the old file
    /// to that write.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task Pass_WhileAnotherTestWrites_LeavesTheFile(CancellationToken cancellationToken)
    {
        await WriteOldFileAsync(cancellationToken);
        using var release = new SemaphoreSlim(0);
        var before = AtomicFile.InTurnAsync(_paths.ActualFilePath, release.WaitAsync, cancellationToken);
        var write = ActualFile.WriteAsync(_paths.ActualFilePath, "other\n"u8.ToArray(), "one", AtomicFile.MoveOver, cancellationToken);

        var delete = ActualFile.DeleteAsync(_paths.ActualFilePath, "two", cancellationToken);
        var waited = !delete.IsCompleted;
        var kept = File.Exists(_paths.ActualFilePath);
        release.Release();
        await Task.WhenAll(before, write, delete);

        await Assert.That(waited).IsFalse();
        await Assert.That(kept).IsTrue();
        await Assert.That(await ReadActualAsync(cancellationToken)).IsEqualTo("other\n");
    }

    /// <summary>Many tests that fail and pass at once on one file: it is there while one of them needs it, and gone after the
    /// last one passed.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task ManyTestsAtOnce_FileIsThereWhileOneNeedsIt(CancellationToken cancellationToken)
    {
        var tasks = new Task<bool>[8];
        for (var i = 0; i < tasks.Length; i++)
        {
            var test = "test " + i;
            tasks[i] = Task.Run(
                async () =>
                {
                    var there = true;
                    for (var round = 0; round < 10; round++)
                    {
                        await FailAsync(test, test + "\n", cancellationToken);
                        there &= await FileLookup.FindAsync(
                            () => Task.FromResult(File.Exists(_paths.ActualFilePath) ? "there" : null), FileLookup.Looks, cancellationToken) is not null;
                        await PassAsync(test, accept: false, cancellationToken);
                    }

                    return there;
                },
                cancellationToken);
        }

        var results = await Task.WhenAll(tasks);

        await Assert.That(results).DoesNotContain(false);
        await Assert.That(File.Exists(_paths.ActualFilePath)).IsFalse();
    }

    private async Task WriteOldFileAsync(CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(_paths.ActualFilePath, "old\n", cancellationToken);
        File.SetLastWriteTimeUtc(_paths.ActualFilePath, DateTime.UtcNow.AddDays(-1));
    }

    private Task FailToWriteAsync(string test, CancellationToken cancellationToken)
        => ActualFile.WriteAsync(
            _paths.ActualFilePath, "not written\n"u8.ToArray(), test, static (_, _) => throw new InvalidOperationException("The move failed."), cancellationToken);

    private Task<string> ReadActualAsync(CancellationToken cancellationToken) => File.ReadAllTextAsync(_paths.ActualFilePath, cancellationToken);

    private async Task FailAsync(string? test, string content, CancellationToken cancellationToken)
    {
        var result = await SnapshotEvaluator.EvaluateAsync(content, _paths, SnapshotOptions.Default, acceptModeOverride: false, test, cancellationToken);
        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
    }

    private async Task PassAsync(string? test, bool accept, CancellationToken cancellationToken)
    {
        var result = await SnapshotEvaluator.EvaluateAsync(accept ? "new\n" : "content\n", _paths, SnapshotOptions.Default, accept, test, cancellationToken);
        await Assert.That(result.Outcome).IsEqualTo(accept ? SnapshotMatchOutcome.Accepted : SnapshotMatchOutcome.Matched);
    }
}
