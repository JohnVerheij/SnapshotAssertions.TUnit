using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions.TUnit;
using TUnit.Assertions.Enums;
using TUnit.Core.Enums;

namespace SnapshotAssertions.TUnit.Tests;

/// <summary>Checks the copy of an accepted baseline in the test output directory (<see cref="OutputCopy"/>): it is the project's
/// file, whoever else accepts the same name meanwhile.</summary>
[Category("Adapter")]
[Timeout(30_000)]
internal sealed class OutputCopyTests
{
    /// <summary>The copy has the bytes and the time of the project's file, as a build makes it: with a byte-order mark, in the
    /// encoding of the file, and not newer than the file, so that a build still sees a later change of it.</summary>
    [Test]
    public async Task Update_CopiesBytesAndTime(CancellationToken cancellationToken)
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Baseline, "é\r\n", Encoding.Unicode, cancellationToken);
        var time = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(files.Baseline, time);

        await OutputCopy.UpdateAsync(files.Baseline, files.Copy, cancellationToken);

        await Assert.That(await File.ReadAllBytesAsync(files.Copy.ExpectedFilePath, cancellationToken))
            .IsEquivalentTo(await File.ReadAllBytesAsync(files.Baseline, cancellationToken), CollectionOrdering.Matching);
        await Assert.That(File.GetLastWriteTimeUtc(files.Copy.ExpectedFilePath)).IsEqualTo(time);
    }

    /// <summary>The copy lets in whom the project's file lets in, not more.</summary>
    [Test]
    [RunOn(OS.Linux | OS.MacOS)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Update_KeepsTheModeOfTheBaseline(CancellationToken cancellationToken)
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Baseline, "a\n", cancellationToken);
        File.SetUnixFileMode(files.Baseline, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        await OutputCopy.UpdateAsync(files.Baseline, files.Copy, cancellationToken);

        await Assert.That(File.GetUnixFileMode(files.Copy.ExpectedFilePath)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>The copy of a read-only baseline (some version control systems check files out like that) is writable, as the one
    /// of a build: the next build could not replace a read-only one.</summary>
    [Test]
    public async Task Update_ReadOnlyBaseline_CopyIsWritable(CancellationToken cancellationToken)
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Baseline, "a\n", cancellationToken);
        var baseline = new FileInfo(files.Baseline) { IsReadOnly = true };
        try
        {
            await OutputCopy.UpdateAsync(files.Baseline, files.Copy, cancellationToken);

            await Assert.That(await File.ReadAllTextAsync(files.Copy.ExpectedFilePath, cancellationToken)).IsEqualTo("a\n");
            await Assert.That(new FileInfo(files.Copy.ExpectedFilePath).IsReadOnly).IsFalse();
        }
        finally
        {
            baseline.IsReadOnly = false;
        }
    }

    /// <summary>A copy of an earlier version is not read through the normalizer of this one, which can refuse it: the old text
    /// is no JSON here.</summary>
    [Test]
    public async Task Evaluate_OldCopyThatTheNormalizerRefuses_IsReplaced(CancellationToken cancellationToken)
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Baseline, "{}\n", cancellationToken);
        await File.WriteAllTextAsync(files.Copy.ExpectedFilePath, "no JSON\n", cancellationToken);
        var options = SnapshotOptions.Default with
        {
            Normalizer = static text => text is ['{', ..] ? text : throw new FormatException("no JSON"),
        };

        var result = await SnapshotAssertionImpl.EvaluateAsync(
            "{}\n", null, options, new ResolvedSnapshot(SnapshotFileResolver.ResolveByFile(files.Baseline), OutputCopy: files.Copy), cancellationToken);

        await Assert.That(result.IsPassed).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(files.Copy.ExpectedFilePath, cancellationToken)).IsEqualTo("{}\n");
    }

    /// <summary>Another evaluation accepts a later text, in the project and in the copy, while this one is about to replace the
    /// copy with the earlier one: the later text is what stays.</summary>
    [Test]
    public async Task Update_LaterBaselineWhileCopying_CopiesThatOne(CancellationToken cancellationToken)
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Baseline, "earlier\n", cancellationToken);
        var moves = 0;
        var update = new OutputCopy(files.Baseline, files.Copy, (source, target) =>
        {
            if (moves++ == 0)
            {
                File.WriteAllText(files.Baseline, "later\n");
                File.WriteAllText(target, "later\n");
            }

            File.Move(source, target, overwrite: true);
        });

        await update.UpdateAsync(cancellationToken);

        await Assert.That(await File.ReadAllTextAsync(files.Copy.ExpectedFilePath, cancellationToken)).IsEqualTo("later\n");
        await Assert.That(moves).IsEqualTo(2);
    }

    /// <summary>The same after as many failed attempts as there may be: also the copy of the last attempt is checked.</summary>
    [Test]
    public async Task Update_LaterBaselineAtTheLastAttempt_CopiesThatOne(CancellationToken cancellationToken)
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Baseline, "earlier\n", cancellationToken);
        var moves = 0;
        var update = new OutputCopy(files.Baseline, files.Copy, (source, target) =>
        {
            moves++;
            if (moves < OutputCopy.MaxFailures)
                throw new IOException("in use");
            if (moves == OutputCopy.MaxFailures)
            {
                File.WriteAllText(files.Baseline, "later\n");
                File.WriteAllText(target, "later\n");
            }

            File.Move(source, target, overwrite: true);
        });

        await update.UpdateAsync(cancellationToken);

        await Assert.That(await File.ReadAllTextAsync(files.Copy.ExpectedFilePath, cancellationToken)).IsEqualTo("later\n");
        await Assert.That(moves).IsEqualTo(OutputCopy.MaxFailures + 1);
    }

    /// <summary>Evaluations that accept different texts under one name at the same time leave the copy with the text of the
    /// project, and no temporary files.</summary>
    [Test]
    public async Task Update_ManyAcceptingAtOnce_CopyIsTheBaseline(CancellationToken cancellationToken)
    {
        using var files = new Files();
        var baseline = SnapshotFileResolver.ResolveByFile(files.Baseline);
        for (var round = 0; round < 20; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(
                async () =>
                {
                    await SnapshotEvaluator.EvaluateAsync($"{round} {index}\n", baseline, SnapshotOptions.Default, acceptModeOverride: true, cancellationToken);
                    await OutputCopy.UpdateAsync(files.Baseline, files.Copy, cancellationToken);
                },
                cancellationToken)));

            await Assert.That(await File.ReadAllTextAsync(files.Copy.ExpectedFilePath, cancellationToken))
                .IsEqualTo(await File.ReadAllTextAsync(files.Baseline, cancellationToken));
        }

        await Assert.That(Directory.GetFiles(Path.GetDirectoryName(files.Copy.ExpectedFilePath)!)).HasSingleItem();
    }

    /// <summary>A move that fails at first, as while a virus scanner holds the copy, is tried again.</summary>
    [Test]
    public async Task Update_MoveFailsAtFirst_TriesAgain(CancellationToken cancellationToken)
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Baseline, "a\n", cancellationToken);
        var moves = 0;
        var update = new OutputCopy(files.Baseline, files.Copy, (source, target) =>
        {
            if (moves++ == 0)
                throw new IOException("in use");
            File.Move(source, target, overwrite: true);
        });

        await update.UpdateAsync(cancellationToken);

        await Assert.That(await File.ReadAllTextAsync(files.Copy.ExpectedFilePath, cancellationToken)).IsEqualTo("a\n");
        await Assert.That(Directory.GetFiles(Path.GetDirectoryName(files.Copy.ExpectedFilePath)!)).HasSingleItem();
    }

    /// <summary>The test's own time limit also ends the wait for a copy that stays in use.</summary>
    [Test]
    public async Task Update_CanceledWhileTryingAgain_Throws(CancellationToken cancellationToken)
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Baseline, "a\n", cancellationToken);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var update = new OutputCopy(files.Baseline, files.Copy, (_, _) =>
        {
            source.Cancel();
            throw new IOException("in use");
        });

        await Assert.That(() => update.UpdateAsync(source.Token)).Throws<OperationCanceledException>();
    }

    /// <summary>The option of the build targets decides whether a build copies the baselines; without it none does.</summary>
    [Test]
    public async Task BuildCopiesBaselines_IsTheOptionOfTheTargets(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var before = SnapshotAssertionImpl.BuildCopiesBaselines();
        try
        {
            AppContext.SetSwitch(SnapshotAssertionImpl.CopiesBaselinesKey, true);
            var on = SnapshotAssertionImpl.BuildCopiesBaselines();
            AppContext.SetSwitch(SnapshotAssertionImpl.CopiesBaselinesKey, false);
            var off = SnapshotAssertionImpl.BuildCopiesBaselines();

            await Assert.That(on).IsTrue();
            await Assert.That(off).IsFalse();
        }
        finally
        {
            AppContext.SetSwitch(SnapshotAssertionImpl.CopiesBaselinesKey, before);
        }
    }

    /// <summary>A baseline in a project folder and its copy in an output folder, in a temporary folder of their own.</summary>
    private sealed class Files : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("output-copy-").FullName;

        /// <summary>Creates both folders.</summary>
        internal Files()
        {
            Baseline = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "project")).FullName, "x.expected.txt");
            Copy = SnapshotFileResolver.ResolveByName(Directory.CreateDirectory(Path.Combine(_root, "output")).FullName, "x");
        }

        /// <summary>The baseline in the project.</summary>
        internal string Baseline { get; }

        /// <summary>The files in the output directory.</summary>
        internal SnapshotPaths Copy { get; }

        /// <inheritdoc/>
        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
