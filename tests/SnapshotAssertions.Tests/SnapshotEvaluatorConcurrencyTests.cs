using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Several evaluations of one snapshot at the same time, the way they meet in practice: the test processes of two
/// target frameworks accepting the same project baseline in one <c>dotnet test</c> run, and tests that share a default
/// name (two generic instantiations of one class, or equal class names in two namespaces) running in parallel. On
/// Windows a replace-move or delete of a file that another evaluation is reading or replacing fails transiently, and
/// the evaluator must ride that out instead of failing the test.
/// </summary>
[Category("Smoke")]
[Timeout(60_000)]
internal sealed class SnapshotEvaluatorConcurrencyTests
{
    private const int Writers = 4;
    private const int Rounds = 50;

    /// <summary>How long a holder keeps a file open: short against the retry window of about one to two seconds, so a
    /// loaded runner that delays the release still leaves attempts to spare.</summary>
    private const int HoldMilliseconds = 50;

    /// <summary>Concurrent accepts of the same content into one baseline all complete, and the baseline holds the content.</summary>
    [Test]
    public async Task ConcurrentAccept_SameBaseline_AllComplete(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = CreateTempDirectory();
        try
        {
            var paths = SnapshotFileResolver.ResolveByName(directory, "accepted");

            await RunConcurrentlyAsync(
                () => SnapshotEvaluator.EvaluateAsync("content\n", paths, SnapshotOptions.Default, acceptModeOverride: true, cancellationToken: cancellationToken),
                rounds: Rounds,
                cancellationToken);

            await Assert.That(await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken)).IsEqualTo("content\n");
            await Assert.That(Directory.GetFiles(directory)).HasSingleItem();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Concurrent mismatches against one baseline all report the mismatch while rewriting the same actual file.</summary>
    [Test]
    public async Task ConcurrentMismatch_SameActualFile_AllReportTheMismatch(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = CreateTempDirectory();
        try
        {
            var paths = SnapshotFileResolver.ResolveByName(directory, "mismatched");
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "other\n", cancellationToken);

            await RunConcurrentlyAsync(
                async () =>
                {
                    var result = await SnapshotEvaluator.EvaluateAsync("content\n", paths, SnapshotOptions.Default, acceptModeOverride: false, cancellationToken: cancellationToken);
                    await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
                },
                rounds: Rounds,
                cancellationToken);

            await Assert.That(await File.ReadAllTextAsync(paths.ActualFilePath, cancellationToken)).IsEqualTo("content\n");
            await Assert.That(Directory.GetFiles(directory).Length).IsEqualTo(2);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Evaluations of one name of which some match and others do not (tests that share a default name): the matching
    /// ones delete the actual file while the others replace it, and each still reports its own result. Fewer rounds on
    /// Windows, where each meeting costs a retry.</summary>
    [Test]
    public async Task ConcurrentMatchAndMismatch_OneName_EachReportsItsResult(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = CreateTempDirectory();
        try
        {
            var paths = SnapshotFileResolver.ResolveByName(directory, "shared");
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "content\n", cancellationToken);
            var turn = 0;

            await RunConcurrentlyAsync(
                async () =>
                {
                    var matches = int.IsEvenInteger(Interlocked.Increment(ref turn));
                    var result = await SnapshotEvaluator.EvaluateAsync(matches ? "content\n" : "other\n", paths, SnapshotOptions.Default, acceptModeOverride: false, cancellationToken: cancellationToken);
                    await Assert.That(result.Outcome).IsEqualTo(matches ? SnapshotMatchOutcome.Matched : SnapshotMatchOutcome.Mismatched);
                },
                rounds: OperatingSystem.IsWindows() ? Rounds : 20 * Rounds,
                cancellationToken);

            await Assert.That(await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken)).IsEqualTo("content\n");
            await Assert.That(Directory.GetFiles(directory, "*.tmp")).IsEmpty();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Evaluations that accept other content each time while others compare with the same baseline: none fails. On
    /// Windows a baseline that was just replaced can be in use for an instant, and the ones that compare read it again.</summary>
    [Test]
    public async Task ConcurrentAcceptAndCompare_ChangingBaseline_NoneFails(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = CreateTempDirectory();
        try
        {
            var paths = SnapshotFileResolver.ResolveByName(directory, "changing");
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "content 0\n", cancellationToken);
            var turn = 0;

            await RunConcurrentlyAsync(
                async () =>
                {
                    var current = Interlocked.Increment(ref turn);
                    var accepts = int.IsEvenInteger(current);
                    var result = await SnapshotEvaluator.EvaluateAsync(accepts ? $"content {current}\n" : "other\n", paths, SnapshotOptions.Default, acceptModeOverride: accepts, cancellationToken: cancellationToken);
                    await Assert.That(result.Outcome).IsEqualTo(accepts ? SnapshotMatchOutcome.Accepted : SnapshotMatchOutcome.Mismatched);
                },
                rounds: Rounds,
                cancellationToken);

            await Assert.That(await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken)).StartsWith("content ", StringComparison.Ordinal);
            await Assert.That(Directory.GetFiles(directory, "*.tmp")).IsEmpty();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Matching evaluations that delete a stale actual file at the same time all report the match.</summary>
    [Test]
    public async Task ConcurrentMatch_StaleActualFile_AllReportTheMatch(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = CreateTempDirectory();
        try
        {
            var paths = SnapshotFileResolver.ResolveByName(directory, "matched");
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "content\n", cancellationToken);

            for (var round = 0; round < Rounds; round++)
            {
                await File.WriteAllTextAsync(paths.ActualFilePath, "stale\n", cancellationToken);
                await RunConcurrentlyAsync(
                    async () =>
                    {
                        var result = await SnapshotEvaluator.EvaluateAsync("content\n", paths, SnapshotOptions.Default, acceptModeOverride: false, cancellationToken: cancellationToken);
                        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
                    },
                    rounds: 1,
                    cancellationToken);
                await Assert.That(File.Exists(paths.ActualFilePath)).IsFalse();
            }

            await Assert.That(File.Exists(paths.ExpectedFilePath)).IsTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>A baseline that is read-only fails the accept with the path in the message after a short bounded wait, not after a long one. Windows
    /// only: elsewhere a read-only file can be replaced by a move, so there is nothing to refuse.</summary>
    [Test]
    public async Task Accept_ReadOnlyBaseline_FailsPromptlyNamingThePath(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Skip.Unless(OperatingSystem.IsWindows(), "A read-only baseline blocks a replace-move on Windows only.");
        var directory = CreateTempDirectory();
        var paths = SnapshotFileResolver.ResolveByName(directory, "readonly");
        try
        {
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "old\n", cancellationToken);
            File.SetAttributes(paths.ExpectedFilePath, FileAttributes.ReadOnly);
            var clock = System.Diagnostics.Stopwatch.StartNew();

            var exception = await Assert.That(async () => await SnapshotEvaluator.EvaluateAsync("new\n", paths, SnapshotOptions.Default, acceptModeOverride: true, cancellationToken: cancellationToken))
                .Throws<UnauthorizedAccessException>();

            await Assert.That(exception!.Message).Contains(paths.ExpectedFilePath);
            await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(10));
            await Assert.That(await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken)).IsEqualTo("old\n");
            await Assert.That(Directory.GetFiles(directory).Length).IsEqualTo(1);
        }
        finally
        {
            if (File.Exists(paths.ExpectedFilePath))
                File.SetAttributes(paths.ExpectedFilePath, FileAttributes.Normal);
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// A replace-move that is blocked for a moment (another evaluation holds the baseline open without allowing a
    /// delete) waits and succeeds once the holder lets go. On Windows the first attempts fail; elsewhere nothing blocks
    /// and the accept just succeeds.
    /// </summary>
    [Test]
    public async Task Accept_BaselineHeldOpenBriefly_SucceedsWhenReleased(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = CreateTempDirectory();
        FileStream? holder = null;
        Task<SnapshotResult>? evaluation = null;
        try
        {
            var paths = SnapshotFileResolver.ResolveByName(directory, "held");
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "old\n", cancellationToken);

            holder = new FileStream(paths.ExpectedFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            evaluation = SnapshotEvaluator.EvaluateAsync("new\n", paths, SnapshotOptions.Default, acceptModeOverride: true, cancellationToken: cancellationToken);
            await Task.Delay(HoldMilliseconds, cancellationToken);
            await holder.DisposeAsync();
            holder = null;

            var result = await evaluation;

            await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
            await Assert.That(await File.ReadAllTextAsync(paths.ExpectedFilePath, cancellationToken)).IsEqualTo("new\n");
        }
        finally
        {
            await ReleaseAsync(holder);
            if (evaluation is not null)
            {
                await Task.WhenAny(evaluation);
                _ = evaluation.Exception;
            }

            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>The same for the read of the baseline, while another program has it open for itself.</summary>
    [Test]
    public async Task Match_BaselineInUseBriefly_SucceedsWhenReleased(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = CreateTempDirectory();
        FileStream? holder = null;
        Task<SnapshotResult>? evaluation = null;
        try
        {
            var paths = SnapshotFileResolver.ResolveByName(directory, "in-use");
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "same\n", cancellationToken);

            holder = new FileStream(paths.ExpectedFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            evaluation = SnapshotEvaluator.EvaluateAsync("same\n", paths, SnapshotOptions.Default, acceptModeOverride: false, cancellationToken: cancellationToken);
            await Task.Delay(HoldMilliseconds, cancellationToken);
            await holder.DisposeAsync();
            holder = null;

            var result = await evaluation;

            await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        }
        finally
        {
            await ReleaseAsync(holder);
            if (evaluation is not null)
            {
                await Task.WhenAny(evaluation);
                _ = evaluation.Exception;
            }

            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>The same for the delete of a stale actual file after a match: it waits for the holder and then succeeds.</summary>
    [Test]
    public async Task Match_StaleActualFileHeldOpenBriefly_SucceedsWhenReleased(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = CreateTempDirectory();
        FileStream? holder = null;
        Task<SnapshotResult>? evaluation = null;
        try
        {
            var paths = SnapshotFileResolver.ResolveByName(directory, "stale");
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "same\n", cancellationToken);
            await File.WriteAllTextAsync(paths.ActualFilePath, "stale\n", cancellationToken);

            holder = new FileStream(paths.ActualFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            evaluation = SnapshotEvaluator.EvaluateAsync("same\n", paths, SnapshotOptions.Default, acceptModeOverride: false, cancellationToken: cancellationToken);
            await Task.Delay(HoldMilliseconds, cancellationToken);
            await holder.DisposeAsync();
            holder = null;

            var result = await evaluation;

            await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
            await Assert.That(File.Exists(paths.ActualFilePath)).IsFalse();
        }
        finally
        {
            await ReleaseAsync(holder);
            if (evaluation is not null)
            {
                await Task.WhenAny(evaluation);
                _ = evaluation.Exception;
            }

            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// A stale actual file that stays open exclusively for the whole evaluation outlasts the attempts: the delete fails
    /// with an <see cref="IOException"/> that names the file, and the next evaluation deletes it. Windows only: elsewhere an
    /// open file can be deleted.
    /// </summary>
    [Test]
    public async Task Match_StaleActualFileHeldOpenExclusively_FailsNamingThePath(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Skip.Unless(OperatingSystem.IsWindows(), "An open file blocks a delete on Windows only.");
        var directory = CreateTempDirectory();
        try
        {
            var paths = SnapshotFileResolver.ResolveByName(directory, "locked");
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "same\n", cancellationToken);
            await File.WriteAllTextAsync(paths.ActualFilePath, "stale\n", cancellationToken);
            var holder = new FileStream(paths.ActualFilePath, FileMode.Open, FileAccess.Read, FileShare.None);
            await using (holder)
            {
                var exception = await Assert.That(async () => await SnapshotEvaluator.EvaluateAsync("same\n", paths, SnapshotOptions.Default, acceptModeOverride: false, cancellationToken: cancellationToken))
                    .Throws<IOException>();

                await Assert.That(exception!.Message).Contains(paths.ActualFilePath);
            }

            _ = await SnapshotEvaluator.EvaluateAsync("same\n", paths, SnapshotOptions.Default, acceptModeOverride: false, cancellationToken: cancellationToken);
            await Assert.That(File.Exists(paths.ActualFilePath)).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>A missing file is not retried: the exception reaches the caller on the first attempt, unchanged.</summary>
    [Test]
    public async Task Retry_FileNotFound_IsNotRetried(CancellationToken cancellationToken)
        => await AssertNotRetriedAsync(new FileNotFoundException("gone"), cancellationToken);

    /// <summary>A missing directory is not retried.</summary>
    [Test]
    public async Task Retry_DirectoryNotFound_IsNotRetried(CancellationToken cancellationToken)
        => await AssertNotRetriedAsync(new DirectoryNotFoundException("gone"), cancellationToken);

    /// <summary>A path that is too long is not retried.</summary>
    [Test]
    public async Task Retry_PathTooLong_IsNotRetried(CancellationToken cancellationToken)
        => await AssertNotRetriedAsync(new PathTooLongException("long"), cancellationToken);

    /// <summary>A missing drive is not retried.</summary>
    [Test]
    public async Task Retry_DriveNotFound_IsNotRetried(CancellationToken cancellationToken)
        => await AssertNotRetriedAsync(new DriveNotFoundException("gone"), cancellationToken);

    /// <summary>A sharing failure that passes after a few attempts is retried until it does.</summary>
    [Test]
    public async Task Retry_IOExceptionThenSuccess_Completes(CancellationToken cancellationToken)
    {
        var attempts = 0;

        await SnapshotEvaluator.RetryTransientAsync(
            () =>
            {
                if (++attempts < 3)
                    throw new IOException("busy");
            },
            "file.txt",
            cancellationToken);

        await Assert.That(attempts).IsEqualTo(3);
    }

    /// <summary>An <see cref="IOException"/> that never passes is retried a bounded number of times and then thrown as an
    /// <see cref="IOException"/> that names the file and keeps the original as its inner exception.</summary>
    [Test]
    public async Task Retry_PersistentIOException_ThrowsNamingThePath(CancellationToken cancellationToken)
    {
        var attempts = 0;
        var original = new IOException("busy");

        var exception = await Assert.That(async () => await SnapshotEvaluator.RetryTransientAsync(
                () =>
                {
                    attempts++;
                    throw original;
                },
                "file.txt",
                cancellationToken))
            .Throws<IOException>();

        await Assert.That(attempts).IsGreaterThan(1);
        await Assert.That(exception!.Message).Contains("file.txt");
        await Assert.That(exception.InnerException).IsSameReferenceAs(original);
    }

    /// <summary>An <see cref="UnauthorizedAccessException"/> that never passes is retried and then thrown as an
    /// <see cref="UnauthorizedAccessException"/> that names the file.</summary>
    [Test]
    public async Task Retry_PersistentUnauthorizedAccess_ThrowsNamingThePath(CancellationToken cancellationToken)
    {
        var attempts = 0;

        var exception = await Assert.That(async () => await SnapshotEvaluator.RetryTransientAsync(
                () =>
                {
                    attempts++;
                    throw new UnauthorizedAccessException("denied");
                },
                "file.txt",
                cancellationToken))
            .Throws<UnauthorizedAccessException>();

        await Assert.That(attempts).IsGreaterThan(1);
        await Assert.That(exception!.Message).Contains("file.txt");
    }

    /// <summary>A path with a line break (valid in a file name on Linux) is named in the exception message with the break
    /// escaped, so the one-sentence message stays on one line.</summary>
    [Test]
    public async Task Retry_PersistentFailure_PathWithLineBreak_IsEscapedInTheMessage(CancellationToken cancellationToken)
    {
        var exception = await Assert.That(async () => await SnapshotEvaluator.RetryTransientAsync(
                () => throw new IOException("busy"),
                "dir/a\r\nb.expected.txt",
                cancellationToken))
            .Throws<IOException>();

        await Assert.That(exception!.Message).Contains("dir/a\\r\\nb.expected.txt");
        await Assert.That(exception.Message).DoesNotContain("dir/a\r\nb");
    }

    private static async Task AssertNotRetriedAsync(IOException failure, CancellationToken cancellationToken)
    {
        var attempts = 0;

        var exception = await Assert.That(async () => await SnapshotEvaluator.RetryTransientAsync(
                () =>
                {
                    attempts++;
                    throw failure;
                },
                "file.txt",
                cancellationToken))
            .Throws<IOException>();

        await Assert.That(exception).IsSameReferenceAs(failure);
        await Assert.That(attempts).IsEqualTo(1);
    }

    /// <summary>A write of a file waits for the change of that file that this process is making, and then completes.</summary>
    /// <param name="change">Which write waits.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments("write")]
    [Arguments("write of a read file")]
    [Arguments("write new")]
    public async Task Change_WaitsForTheOneBefore(string change, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "shared.txt");
            await File.WriteAllTextAsync(path, "old", cancellationToken);
            using var release = new SemaphoreSlim(0);
            var before = AtomicFile.InTurnAsync(Path.Combine(directory, ".", "shared.txt"), release.WaitAsync, cancellationToken);

            var waiting = change switch
            {
                "write" => AtomicFile.WriteAsync(path, "new"u8.ToArray(), cancellationToken),
                "write of a read file" => AtomicFile.WriteAsync(path, "new"u8.ToArray(), "old"u8.ToArray(), cancellationToken),
                _ => AtomicFile.WriteNewAsync(path, "new"u8.ToArray(), cancellationToken),
            };
            await Task.Delay(HoldMilliseconds, cancellationToken);
            var waited = !waiting.IsCompleted;
            var meanwhile = await File.ReadAllTextAsync(path, cancellationToken);
            release.Release();
            await Task.WhenAll(before, waiting);

            await Assert.That(waited).IsTrue();
            await Assert.That(meanwhile).IsEqualTo("old");
            await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>The delete of an old file does not wait while this process changes that file, and leaves it to that change:
    /// what a failing test writes there stays, as its message points to it. The new file has the write time of the old one,
    /// as it can have on a disk that keeps rough times.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task Delete_FileBeingChanged_LeavesItToThatChange(CancellationToken cancellationToken)
    {
        var directory = CreateTempDirectory();
        try
        {
            using var release = new SemaphoreSlim(0);
            var path = Path.Combine(directory, "shared.actual.txt");
            await File.WriteAllTextAsync(path, "old", cancellationToken);
            var before = AtomicFile.InTurnAsync(
                path,
                async token =>
                {
                    await release.WaitAsync(token);
                    var written = File.GetLastWriteTimeUtc(path);
                    await File.WriteAllTextAsync(path, "new", token);
                    File.SetLastWriteTimeUtc(path, written);
                },
                cancellationToken);

            var delete = AtomicFile.DeleteIfExistsAsync(path, cancellationToken);
            var waited = !delete.IsCompleted;
            release.Release();
            await Task.WhenAll(before, delete);

            await Assert.That(waited).IsFalse();
            await Assert.That(File.Exists(path)).IsTrue();
            await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>The delete of an old file that nothing else changes removes it, and the next change of that file runs.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task Delete_FileNotBeingChanged_RemovesIt(CancellationToken cancellationToken)
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "shared.actual.txt");
            await File.WriteAllTextAsync(path, "old", cancellationToken);

            await AtomicFile.DeleteIfExistsAsync(path, cancellationToken);
            var deleted = !File.Exists(path);
            await AtomicFile.WriteNewAsync(path, "new"u8.ToArray(), cancellationToken);

            await Assert.That(deleted).IsTrue();
            await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>A change of another file does not wait, nor does one of a file whose name differs only in case: on Linux
    /// that is another file.</summary>
    /// <param name="other">How the path of the other file ends.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments(".b")]
    [Arguments(".A")]
    public async Task Change_OfAnotherFile_DoesNotWait(string other, CancellationToken cancellationToken)
    {
        using var release = new SemaphoreSlim(0);
        var name = Guid.NewGuid().ToString("N");
        var ran = false;

        var before = AtomicFile.InTurnAsync(name + ".a", release.WaitAsync, cancellationToken);
        var after = AtomicFile.InTurnAsync(name + other, _ => Run(ref ran), cancellationToken);
        var ranMeanwhile = ran;
        release.Release();
        await Task.WhenAll(before, after);

        await Assert.That(ranMeanwhile).IsTrue();
    }

    /// <summary>A change that fails ends its turn, and one that is canceled while it waits does not run.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task Change_FailedOrCanceled_NextOneRuns(CancellationToken cancellationToken)
    {
        var name = Guid.NewGuid().ToString("N");
        using var release = new SemaphoreSlim(0);
        var canceledRan = false;
        var nextRan = false;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var failed = AtomicFile.InTurnAsync(name, async token =>
        {
            await release.WaitAsync(token);
            throw new IOException("refused");
        }, cancellationToken);
        var canceled = AtomicFile.InTurnAsync(name, _ => Run(ref canceledRan), cancel.Token);
        var next = AtomicFile.InTurnAsync(name, _ => Run(ref nextRan), cancellationToken);
        await cancel.CancelAsync();
        await Task.WhenAny(canceled);
        var nextWaited = !nextRan;
        release.Release();
        await next;
        await Task.WhenAny(failed);

        await Assert.That(canceled.IsCanceled).IsTrue();
        await Assert.That(failed.Exception?.InnerException).IsTypeOf<IOException>();
        await Assert.That(nextWaited).IsTrue();
        await Assert.That(canceledRan).IsFalse();
        await Assert.That(nextRan).IsTrue();
    }

    /// <summary>On a file that cannot be written, the changes that waited while three others failed go ahead together, instead
    /// of failing one after the other. A canceled change does not count, nor does a failure before a change asked for its
    /// turn, and the count starts again at a change that is made.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task Change_FileThatCannotBeWritten_WaitingOnesGoTogether(CancellationToken cancellationToken)
    {
        var inUse = new IOException("in use");
        var readOnly = new UnauthorizedAccessException("read-only");

        await Assert.That(await LastOneWaitsAsync([inUse, readOnly, new OperationCanceledException()], expected: true)).IsTrue();
        await Assert.That(await LastOneWaitsAsync([inUse, readOnly, null, inUse], expected: true)).IsTrue();
        await Assert.That(await LastOneWaitsAsync([inUse, readOnly, readOnly], expected: false)).IsFalse();

        var name = Guid.NewGuid().ToString("N");
        for (var number = 0; number < 3; number++)
            await Assert.That(async () => await AtomicFile.InTurnAsync(name, _ => Task.FromException(inUse), cancellationToken)).Throws<IOException>();
        using var release = new SemaphoreSlim(0);
        var ran = false;
        var before = AtomicFile.InTurnAsync(name, release.WaitAsync, cancellationToken);
        var next = AtomicFile.InTurnAsync(name, _ => Run(ref ran), cancellationToken);
        await Assert.That(ran).IsFalse();
        release.Release();
        await Task.WhenAll(before, next);

        // One change failed before. The others wait for the first one, which is made: those that fail (or are made: null), one
        // that holds its turn, and the last.
        async Task<bool> LastOneWaitsAsync(Exception?[] failures, bool expected)
        {
            var shared = Guid.NewGuid().ToString("N");
            using var start = new SemaphoreSlim(0);
            using var started = new SemaphoreSlim(0);
            using var end = new SemaphoreSlim(0);
            await Assert.That(async () => await AtomicFile.InTurnAsync(shared, _ => Task.FromException(inUse), cancellationToken)).Throws<IOException>();
            var first = AtomicFile.InTurnAsync(shared, start.WaitAsync, cancellationToken);
            var failed = Task.WhenAll(failures.Select(failure => AtomicFile.InTurnAsync(
                shared,
                _ => failure is null ? Task.CompletedTask : Task.FromException(failure),
                cancellationToken)).ToArray());
            var holder = AtomicFile.InTurnAsync(shared, async token =>
            {
                started.Release();
                await end.WaitAsync(token);
            }, cancellationToken);
            var last = AtomicFile.InTurnAsync(shared, _ => Task.CompletedTask, cancellationToken);

            start.Release();
            await started.WaitAsync(cancellationToken);
            await Task.WhenAny(last, Task.Delay(expected ? HoldMilliseconds : 30_000, cancellationToken));
            var waited = !last.IsCompleted;
            end.Release();
            await Task.WhenAll(first, holder, last);
            await Task.WhenAny(failed);
            await Assert.That(failed.Exception?.InnerExceptions.Count).IsEqualTo(failures.Count(static failure => failure is IOException or UnauthorizedAccessException));
            return waited;
        }
    }

    /// <summary>Many tests that share a name and run at once all report their result, in accept mode and without it, as each
    /// change of the shared file waits for the one before.</summary>
    /// <param name="accept">Whether the tests accept their value.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManyAtOnce_OneName_EachReportsItsResult(bool accept, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = CreateTempDirectory();
        try
        {
            var paths = SnapshotFileResolver.ResolveByName(directory, "shared");
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "other\n", cancellationToken);

            var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(number => Task.Run(
                () => SnapshotEvaluator.EvaluateAsync($"content {number}\n", paths, SnapshotOptions.Default, acceptModeOverride: accept, cancellationToken: cancellationToken),
                cancellationToken)));

            await Assert.That(results.Select(result => result.Outcome).Distinct()).IsEquivalentTo([accept ? SnapshotMatchOutcome.Accepted : SnapshotMatchOutcome.Mismatched]);
            await Assert.That(await File.ReadAllTextAsync(accept ? paths.ExpectedFilePath : paths.ActualFilePath, cancellationToken)).StartsWith("content ", StringComparison.Ordinal);
            await Assert.That(Directory.GetFiles(directory, "*.tmp")).IsEmpty();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Notes that a change ran.</summary>
    /// <param name="ran">Set to <see langword="true"/>.</param>
    /// <returns>A completed task.</returns>
    private static Task Run(ref bool ran)
    {
        ran = true;
        return Task.CompletedTask;
    }

    /// <summary>Lets go of a holder that is still open, so that the test directory can be deleted.</summary>
    private static async Task ReleaseAsync(FileStream? holder)
    {
        if (holder is not null)
            await holder.DisposeAsync();
    }

    private static async Task RunConcurrentlyAsync(Func<Task> operation, int rounds, CancellationToken cancellationToken)
    {
        var tasks = Enumerable.Range(0, Writers)
            .Select(_ => Task.Run(
                async () =>
                {
                    for (var round = 0; round < rounds; round++)
                        await operation().ConfigureAwait(false);
                },
                cancellationToken))
            .ToArray();
        await Task.WhenAll(tasks);
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "evaluator-concurrency-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
