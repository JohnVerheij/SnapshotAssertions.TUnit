using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins that accept mode does not overwrite a file that is saved while it writes, from the call to the file: a document
/// with a block, and a source file with an inline snapshot. An editor stands in as a writer that has the file open without
/// sharing deletion, which on Windows keeps the replacing move from succeeding. It keeps the file open until accept mode has
/// given up: a file closed right after the save could be replaced in the instant between accept mode's check and its move,
/// which accept mode does not see. Elsewhere an open file can be replaced, so nothing makes accept mode wait for the save:
/// <see cref="AtomicFileTests"/> has the check there.
/// </summary>
[Timeout(30_000)]
internal sealed class SaveDuringAcceptTests
{
    /// <summary>A document that is saved while its block is accepted keeps the saved text, and the accept is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task DocumentBlock_SavedMeanwhile_Refused(CancellationToken ct)
    {
        const string Begin = "<!-- begin -->";
        const string End = "<!-- end -->";

        await AssertSaveKeptAsync(
            "README.md",
            $"{Begin}\nold\n{End}\n",
            path => DocumentBlockEvaluator.EvaluateAsync("new\n", path, Begin, End, acceptMode: true, ct),
            ct);
    }

    /// <summary>A source file that is saved while its inline snapshot is accepted keeps the saved text, and the accept is
    /// refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task InlineSnapshot_SavedMeanwhile_Refused(CancellationToken ct)
    {
        const string Source = "class C\n{\n    void T()\n    {\n        Assert.That(x).M();\n    }\n}\n";

        await AssertSaveKeptAsync(
            "Tests.cs",
            Source,
            path =>
            {
                CompiledSourceChecksums.Register(path, CompiledSourceChecksums.Of(Encoding.UTF8.GetBytes(Source)));
                var site = new InlineSnapshotSite { MethodName = "M", FilePath = path, LineNumber = 5, MemberName = "T" };
                return InlineSnapshotEvaluator.EvaluateAsync("new", site, SnapshotOptions.Default, acceptMode: true, ct);
            },
            ct);
    }

    /// <summary>Accepts into a file that an editor has open, saves it once accept mode has read it (its temporary file is
    /// there), and checks that the accept is refused and the save kept.</summary>
    /// <param name="name">The file's name.</param>
    /// <param name="text">The text accept mode reads.</param>
    /// <param name="accept">Accepts a value into the file.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>A task that completes when the checks are done.</returns>
    private static async Task AssertSaveKeptAsync(string name, string text, Func<string, Task> accept, CancellationToken ct)
    {
        Skip.Unless(OperatingSystem.IsWindows(), "An open file keeps a move from replacing it on Windows only.");
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "save-during-accept-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var path = Path.Combine(folder, name);
            await File.WriteAllTextAsync(path, text, ct);

            await using (var editor = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                var save = Task.Factory.StartNew(() => SaveOnceRead(editor, folder, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var exception = await Assert.That(async () => await accept(path)).Throws<IOException>();
                await Assert.That(exception!.Message).Contains("changed while accept mode was writing it");
                await save;
            }

            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("saved by an editor");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Waits for accept mode's temporary file, then saves the open file and leaves it open. On a thread of its own,
    /// so that a busy thread pool does not delay the save past accept mode's attempts.</summary>
    /// <param name="editor">The open file.</param>
    /// <param name="folder">Its folder.</param>
    /// <param name="ct">The test's token.</param>
    private static void SaveOnceRead(FileStream editor, string folder, CancellationToken ct)
    {
        while (!Directory.EnumerateFiles(folder, "*.tmp").Any())
        {
            if (ct.WaitHandle.WaitOne(1))
                return;
        }

        editor.SetLength(0);
        editor.Write("saved by an editor"u8);
        editor.Flush();
    }
}
