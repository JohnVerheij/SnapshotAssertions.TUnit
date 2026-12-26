using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins <see cref="DocumentBlockEvaluator"/>: how a document's block is found and compared, what accept mode writes
/// (and what it keeps byte for byte), what a document without a block gives, and the argument checks. Each test uses a
/// fresh temporary directory.
/// </summary>
[Timeout(60_000)]
internal sealed class DocumentBlockEvaluatorTests
{
    private const string Begin = "<!-- begin generated -->";
    private const string End = "<!-- end generated -->";
    private const string DocumentName = "document.md";

    private static readonly ConcurrentBag<string> TempDirectories = [];

    /// <summary>The block between the markers is the actual block: matched, and the document is not touched.</summary>
    [Test]
    public async Task Matching_LfDocument_ReturnsMatched(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"# Title\n{Begin}\na\nb\n{End}\ntail\n", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\nb\n", path, Begin, End, false, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
        await Assert.That(result.IsPass).IsTrue();
        await Assert.That(result.DocumentPath).IsEqualTo(path);
    }

    /// <summary>The document's line breaks are not compared: a CRLF document matches an LF block, and a CRLF block an LF
    /// document.</summary>
    [Test]
    public async Task Matching_LineBreaksDiffer_ReturnsMatched(CancellationToken cancellationToken)
    {
        var crlf = await CreateDocumentAsync($"{Begin}\r\na\r\nb\r\n{End}\r\n", cancellationToken);
        var lf = await CreateDocumentAsync($"{Begin}\na\nb\n{End}\n", cancellationToken);

        var crlfDocument = await DocumentBlockEvaluator.EvaluateAsync("a\nb\n", crlf, Begin, End, false, cancellationToken);
        var crlfBlock = await DocumentBlockEvaluator.EvaluateAsync("a\r\nb\r\n", lf, Begin, End, false, cancellationToken);

        await Assert.That(crlfDocument.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
        await Assert.That(crlfBlock.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
    }

    /// <summary>The last line break of the actual block is optional.</summary>
    [Test]
    public async Task Matching_ActualWithoutFinalLineBreak_ReturnsMatched(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\na\nb\n{End}\n", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\nb", path, Begin, End, false, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
    }

    /// <summary>The empty string is a block of no lines; a line break alone is one empty line.</summary>
    [Test]
    public async Task Matching_EmptyBlocks_ReturnMatched(CancellationToken cancellationToken)
    {
        var none = await CreateDocumentAsync($"{Begin}\n{End}\n", cancellationToken);
        var oneEmpty = await CreateDocumentAsync($"{Begin}\n\n{End}\n", cancellationToken);

        var noLines = await DocumentBlockEvaluator.EvaluateAsync("", none, Begin, End, false, cancellationToken);
        var emptyLine = await DocumentBlockEvaluator.EvaluateAsync("\n", oneEmpty, Begin, End, false, cancellationToken);

        await Assert.That(noLines.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
        await Assert.That(emptyLine.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
    }

    /// <summary>Leading and trailing empty lines of a block count, as in Markdown, where they separate the block from
    /// the comment lines around it.</summary>
    [Test]
    public async Task Matching_EmptyLinesAroundBlock_AreCompared(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\n\n| a |\n\n{End}\n", cancellationToken);

        var matched = await DocumentBlockEvaluator.EvaluateAsync("\n| a |\n\n", path, Begin, End, false, cancellationToken);
        var withoutTrailing = await DocumentBlockEvaluator.EvaluateAsync("\n| a |\n", path, Begin, End, false, cancellationToken);

        await Assert.That(matched.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
        await Assert.That(withoutTrailing.Outcome).IsEqualTo(DocumentBlockOutcome.Mismatched);
    }

    /// <summary>A carriage return that no line feed follows belongs to the line, in the document and in the block.</summary>
    [Test]
    public async Task Matching_LoneCarriageReturn_IsPartOfTheLine(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\na\rb\n{End}\n", cancellationToken);

        var matched = await DocumentBlockEvaluator.EvaluateAsync("a\rb\n", path, Begin, End, false, cancellationToken);
        var split = await DocumentBlockEvaluator.EvaluateAsync("a\nb\n", path, Begin, End, false, cancellationToken);

        await Assert.That(matched.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
        await Assert.That(split.Outcome).IsEqualTo(DocumentBlockOutcome.Mismatched);
    }

    /// <summary>A marker is a whole line: a line with more text, or with white space around the marker, is not one. The
    /// end marker is the first one after the begin marker; an end marker line before it does not count.</summary>
    [Test]
    public async Task Markers_AreWholeLines_EndIsFirstAfterBegin(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{End}\n {Begin}\n{Begin}\na\n{End}\nb\n{End}\n", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\n", path, Begin, End, false, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
    }

    /// <summary>Without an accept-mode override the evaluator consults the environment; the test session clears the
    /// accept variables, so a mismatch stays a mismatch.</summary>
    [Test]
    public async Task NoAcceptOverride_ConsultsEnvironment(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\nold\n{End}\n", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("new\n", path, Begin, End, cancellationToken: cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.Mismatched);
    }

    /// <summary>A mismatch leaves the document and its folder as they are, and names the line of the first
    /// difference.</summary>
    [Test]
    public async Task Mismatch_LeavesDocument_NamesFirstDifference(CancellationToken cancellationToken)
    {
        var content = $"# Title\n{Begin}\na\nb\nc\n{End}\n";
        var path = await CreateDocumentAsync(content, cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\nx\nc\n", path, Begin, End, false, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.Mismatched);
        await Assert.That(result.IsPass).IsFalse();
        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo(content);
        await Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!).Length).IsEqualTo(1);
        await Assert.That(Lf(result.Describe())).IsEqualTo(
            "Document block did not match.\n"
            + $"  Document: {path}:4 (the first difference)\n"
            + "  Diff:     '-' lines are the document's, '+' lines the actual block's\n"
            + "\n"
            + " a\n"
            + "-b\n"
            + "+x\n"
            + " c\n"
            + "\n"
            + "To write the actual block into the document, set SNAPSHOT_ACCEPT=1 (in a non-CI shell) and run the test again.\n");
    }

    /// <summary>Matching lines that are left out of the diff have the line numbers of the document.</summary>
    [Test]
    public async Task Mismatch_LongBlock_NumbersTheLinesOfTheDocument(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"# Title\n{Begin}\na\nb\nc\nd\ne\nf\n{End}\n", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\nb\nc\nd\ne\nx\n", path, Begin, End, false, cancellationToken);

        await Assert.That(Lf(result.Describe()))
            .Contains($"{path}:8 (the first difference)")
            .And.Contains("\n... (lines 3-4 match)\n c\n d\n e\n-f\n+x\n");
    }

    /// <summary>The line numbers after an added or a removed line are still those of the document.</summary>
    /// <param name="actual">The actual block.</param>
    /// <param name="diff">The diff.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments("new\na\nb\nc\nd\ne\n", "+new\n a\n b\n c\n... (lines 6-7 match)\n")]
    [Arguments("b\nc\nd\ne\n", "-a\n b\n c\n d\n e\n")]
    public async Task Mismatch_AddedOrRemovedLine_NumbersTheLinesOfTheDocument(string actual, string diff, CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"# Title\n{Begin}\na\nb\nc\nd\ne\n{End}\n", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync(actual, path, Begin, End, false, cancellationToken);

        await Assert.That(Lf(result.Describe()))
            .Contains($"{path}:3 (the first difference)")
            .And.Contains($"\n\n{diff}\n");
    }

    /// <summary>An actual block that extends the document's block differs at the end marker's line, where its next line
    /// would go; a shorter one at its own end.</summary>
    [Test]
    public async Task Mismatch_DifferentLength_NamesLineAfterSharedPart(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\na\n{End}\n", cancellationToken);

        var longer = await DocumentBlockEvaluator.EvaluateAsync("a\nb\n", path, Begin, End, false, cancellationToken);
        var shorter = await DocumentBlockEvaluator.EvaluateAsync("", path, Begin, End, false, cancellationToken);

        await Assert.That(longer.Describe()).Contains($"{path}:3 (the first difference)");
        await Assert.That(Lf(longer.Describe())).Contains(" a\n+b\n");
        await Assert.That(shorter.Describe()).Contains($"{path}:2 (the first difference)");
        await Assert.That(Lf(shorter.Describe())).Contains("\n-a\n");
    }

    /// <summary>A block of no lines and a block of one empty line differ, though their lines join to the same text: the
    /// diff shows the empty line as added or removed.</summary>
    [Test]
    public async Task Mismatch_NoLinesVersusOneEmptyLine_ShowsTheEmptyLine(CancellationToken cancellationToken)
    {
        var none = await CreateDocumentAsync($"{Begin}\n{End}\n", cancellationToken);
        var oneEmpty = await CreateDocumentAsync($"{Begin}\n\n{End}\n", cancellationToken);

        var added = await DocumentBlockEvaluator.EvaluateAsync("\n", none, Begin, End, false, cancellationToken);
        var removed = await DocumentBlockEvaluator.EvaluateAsync("", oneEmpty, Begin, End, false, cancellationToken);

        await Assert.That(added.Outcome).IsEqualTo(DocumentBlockOutcome.Mismatched);
        await Assert.That(Lf(added.Describe())).Contains("'+' lines the actual block's\n\n+\n\nTo write");
        await Assert.That(removed.Outcome).IsEqualTo(DocumentBlockOutcome.Mismatched);
        await Assert.That(Lf(removed.Describe())).Contains("'+' lines the actual block's\n\n-\n\nTo write");
    }

    /// <summary>Accept mode writes the block between the markers and keeps every other byte; no temporary file is left.</summary>
    [Test]
    public async Task Accept_WritesBlock_KeepsTheRest(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"# Title\n\n{Begin}\nold 1\nold 2\n{End}\n\ntail", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("new 1\nnew 2\nnew 3\n", path, Begin, End, true, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.Accepted);
        await Assert.That(result.IsPass).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken))
            .IsEqualTo($"# Title\n\n{Begin}\nnew 1\nnew 2\nnew 3\n{End}\n\ntail");
        await Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!).Length).IsEqualTo(1);
        await Assert.That(result.Describe()).IsEqualTo($"Document block accepted (SNAPSHOT_ACCEPT=1): {path}{Environment.NewLine}");
    }

    /// <summary>The written lines get the begin marker line's line break, in a document that mixes them; the lines
    /// outside the block keep theirs.</summary>
    [Test]
    public async Task Accept_MixedLineBreaks_UsesTheBeginLinesBreak(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"head\n{Begin}\r\nold\n{End}\nx\r\n", cancellationToken);

        await DocumentBlockEvaluator.EvaluateAsync("a\nb\n", path, Begin, End, true, cancellationToken);

        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo($"head\n{Begin}\r\na\r\nb\r\n{End}\nx\r\n");
    }

    /// <summary>An end marker on the last line, without a line break, stays without one; an empty block removes the
    /// lines between the markers.</summary>
    [Test]
    public async Task Accept_EmptyBlock_EndMarkerLastLine(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\nold\n{End}", cancellationToken);

        await DocumentBlockEvaluator.EvaluateAsync("", path, Begin, End, true, cancellationToken);

        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo($"{Begin}\n{End}");
    }

    /// <summary>A UTF-8 document with a byte order mark keeps it, and the bytes outside the block are those it had.</summary>
    [Test]
    public async Task Accept_Utf8WithByteOrderMark_KeepsIt(CancellationToken cancellationToken)
    {
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var path = await CreateDocumentBytesAsync([.. utf8Bom.GetPreamble(), .. utf8Bom.GetBytes($"é\n{Begin}\nold\n{End}\n")], cancellationToken);

        await DocumentBlockEvaluator.EvaluateAsync("ü\n", path, Begin, End, true, cancellationToken);

        byte[] expected = [.. utf8Bom.GetPreamble(), .. utf8Bom.GetBytes($"é\n{Begin}\nü\n{End}\n")];
        await Assert.That(Convert.ToHexString(await File.ReadAllBytesAsync(path, cancellationToken))).IsEqualTo(Convert.ToHexString(expected));
    }

    /// <summary>A UTF-16 document is compared as text and rewritten in UTF-16 with its byte order mark.</summary>
    [Test]
    public async Task Accept_Utf16_KeepsEncodingAndByteOrderMark(CancellationToken cancellationToken)
    {
        var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        var path = await CreateDocumentBytesAsync([.. utf16.GetPreamble(), .. utf16.GetBytes($"{Begin}\nold\n{End}\n")], cancellationToken);

        var mismatch = await DocumentBlockEvaluator.EvaluateAsync("new\n", path, Begin, End, false, cancellationToken);
        await DocumentBlockEvaluator.EvaluateAsync("new\n", path, Begin, End, true, cancellationToken);

        byte[] expected = [.. utf16.GetPreamble(), .. utf16.GetBytes($"{Begin}\nnew\n{End}\n")];
        await Assert.That(mismatch.Outcome).IsEqualTo(DocumentBlockOutcome.Mismatched);
        await Assert.That(Convert.ToHexString(await File.ReadAllBytesAsync(path, cancellationToken))).IsEqualTo(Convert.ToHexString(expected));
    }

    /// <summary>Accept mode with a block that matches does not write: the document keeps its bytes and its time.</summary>
    [Test]
    public async Task Accept_Matching_DoesNotWrite(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\r\nsame\r\n{End}\r\n", cancellationToken);
        var written = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, written);

        var result = await DocumentBlockEvaluator.EvaluateAsync("same\n", path, Begin, End, true, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
        await Assert.That(File.GetLastWriteTimeUtc(path)).IsEqualTo(written);
        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo($"{Begin}\r\nsame\r\n{End}\r\n");
    }

    /// <summary>Two blocks of one document accepted at the same time are both written: evaluations of a document run one
    /// at a time.</summary>
    [Test]
    public async Task Accept_TwoBlocksInParallel_BothWritten(CancellationToken cancellationToken)
    {
        const string Begin2 = "<!-- begin second -->";
        var path = await CreateDocumentAsync($"{Begin}\nold\n{End}\n{Begin2}\nold\n{End}\n", cancellationToken);

        for (var round = 0; round < 20; round++)
        {
            var text = round.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await Task.WhenAll(
                DocumentBlockEvaluator.EvaluateAsync("first " + text + "\n", path, Begin, End, true, cancellationToken),
                DocumentBlockEvaluator.EvaluateAsync("second " + text + "\n", path, Begin2, End, true, cancellationToken));

            await Assert.That(await File.ReadAllTextAsync(path, cancellationToken))
                .IsEqualTo($"{Begin}\nfirst {text}\n{End}\n{Begin2}\nsecond {text}\n{End}\n");
        }
    }

    /// <summary>While another process holds the document's lock file (here a handle of this process, which the lock file
    /// refuses alike), an accepting evaluation waits, and writes once it is released.</summary>
    [Test]
    public async Task Accept_LockFileHeldBriefly_WaitsThenWrites(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\nold\n{End}\n", cancellationToken);
        var holder = await HoldLockFileAsync(path, cancellationToken);
        Task<DocumentBlockResult> evaluation;
        await using (holder)
        {
            evaluation = DocumentBlockEvaluator.EvaluateAsync("new\n", path, Begin, End, true, cancellationToken);
            // Longer than a second, the budget of the other file operations: the lock waits up to about 30 seconds.
            await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellationToken);

            await Assert.That(evaluation.IsCompleted).IsFalse();
            await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo($"{Begin}\nold\n{End}\n");
        }

        var result = await evaluation;

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo($"{Begin}\nnew\n{End}\n");
        // The lock file stays for the next evaluation: removing it after use would let two processes on a system with
        // advisory locks hold the lock at once.
        await Assert.That(File.Exists(await DocumentBlockEvaluator.LockFilePathAsync(path, cancellationToken))).IsTrue();
    }

    /// <summary>While the lock file stays held, an accepting evaluation keeps waiting (up to about 30 seconds) and stops
    /// when its token is canceled, leaving the document as it was; the next accept then gets the lock. A comparison
    /// outside accept mode takes no lock, so it runs while the lock is held.</summary>
    [Test]
    public async Task Accept_LockFileHeldThroughout_WaitsUntilCanceled(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\nold\n{End}\n", cancellationToken);
        var holder = await HoldLockFileAsync(path, cancellationToken);
        await using (holder)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(TimeSpan.FromMilliseconds(300));

            await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync("new\n", path, Begin, End, true, wait.Token))
                .Throws<OperationCanceledException>();
            var comparison = await DocumentBlockEvaluator.EvaluateAsync("new\n", path, Begin, End, false, cancellationToken);

            await Assert.That(comparison.Outcome).IsEqualTo(DocumentBlockOutcome.Mismatched);
            await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo($"{Begin}\nold\n{End}\n");
        }

        var accepted = await DocumentBlockEvaluator.EvaluateAsync("new\n", path, Begin, End, true, cancellationToken);

        await Assert.That(accepted.Outcome).IsEqualTo(DocumentBlockOutcome.Accepted);
    }

    /// <summary>The lock file is in the process's lock folder, and two spellings of a path that differ only in case share
    /// it.</summary>
    [Test]
    public async Task LockFilePath_SharedAcrossCase(CancellationToken cancellationToken)
    {
        var path = Path.Combine(Path.GetTempPath(), "Docs", "Manual.md");

        var lockPath = await DocumentBlockEvaluator.LockFilePathAsync(path, cancellationToken);

        await Assert.That(lockPath).IsEqualTo(await DocumentBlockEvaluator.LockFilePathAsync(path.ToUpperInvariant(), cancellationToken));
        await Assert.That(Path.GetDirectoryName(lockPath)).IsEqualTo(await ExclusiveFileGate.LockFolderAsync(cancellationToken));
        await Assert.That(Path.GetFileName(lockPath)).Matches("^document-[0-9A-F]{32}\\.lock$");
        await Assert.That(await DocumentBlockEvaluator.LockFilePathAsync(path + "x", cancellationToken)).IsNotEqualTo(lockPath);
    }

    /// <summary>An empty block between the markers, the state a document has once the markers are added: the diff shows
    /// only the actual lines, as added, and names the end marker's line as the first difference.</summary>
    [Test]
    public async Task Mismatch_EmptyBlock_ShowsOnlyTheAddedLines(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"# Title\n{Begin}\n{End}\n", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\nb\n", path, Begin, End, false, cancellationToken);

        await Assert.That(Lf(result.Describe())).IsEqualTo(
            "Document block did not match.\n"
            + $"  Document: {path}:3 (the first difference)\n"
            + "  Diff:     '-' lines are the document's, '+' lines the actual block's\n"
            + "\n"
            + "+a\n"
            + "+b\n"
            + "\n"
            + "To write the actual block into the document, set SNAPSHOT_ACCEPT=1 (in a non-CI shell) and run the test again.\n");
    }

    /// <summary>A line with a carriage return inside it differs from the same text split in two, and the diff shows the
    /// lines as they are, without a hint about line endings (the document's line breaks are not compared).</summary>
    [Test]
    public async Task Mismatch_LoneCarriageReturn_ShowsTheLinesAsTheyAre(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\na\rb\n{End}\n", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\nb\n", path, Begin, End, false, cancellationToken);

        await Assert.That(Lf(result.Describe())).Contains("\n-a\rb\n+a\n+b\n");
        await Assert.That(result.Describe()).DoesNotContain("line endings");
    }

    /// <summary>A line of the actual block that ends with a carriage return is refused: written into the document, the
    /// carriage return would read back as part of the line break, so the block would never match.</summary>
    [Test]
    public async Task BlockLineEndingWithCarriageReturn_Throws(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var exception = await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync("row1\r\nrow2\r", "doc.md", Begin, End, true, cancellationToken))
            .Throws<ArgumentException>();

        await Assert.That(exception!.ParamName).IsEqualTo("actualBlock");
        await Assert.That(exception.Message).StartsWith("Line 2 of the actual block ends with a carriage return");
    }

    /// <summary>A line of the actual block with a lone surrogate (half of a UTF-16 pair; at the end, before another
    /// character, or a low half alone) is refused: no encoding can write it, so the block would read back as another
    /// character. A well-formed pair (an emoji) is accepted and round-trips.</summary>
    [Test]
    [Arguments("a\n\uD800\n", 2)]
    [Arguments("x\uD800y\n", 1)]
    [Arguments("\uDC00\n", 1)]
    public async Task BlockLineWithLoneSurrogate_Throws(string block, int line, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var exception = await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync(block, "doc.md", Begin, End, true, cancellationToken))
            .Throws<ArgumentException>();

        await Assert.That(exception!.ParamName).IsEqualTo("actualBlock");
        await Assert.That(exception.Message).StartsWith($"Line {line} of the actual block holds a lone surrogate");
    }

    /// <summary>A surrogate pair is written and read back as it is.</summary>
    [Test]
    public async Task Accept_SurrogatePair_RoundTrips(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{Begin}\nold\n{End}\n", cancellationToken);

        var accepted = await DocumentBlockEvaluator.EvaluateAsync("smile \U0001F600\n", path, Begin, End, true, cancellationToken);
        var compared = await DocumentBlockEvaluator.EvaluateAsync("smile \U0001F600\n", path, Begin, End, false, cancellationToken);

        await Assert.That(accepted.Outcome).IsEqualTo(DocumentBlockOutcome.Accepted);
        await Assert.That(compared.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
    }

    /// <summary>A document that is itself a symbolic link is compared through the link, but accept mode refuses it
    /// before taking the lock (a rewrite would turn the link into a file): the link, its target and the lock folder stay
    /// as they were. A link whose target is missing is a document that does not exist. Skipped where the process may not
    /// create a symbolic link (Windows without developer mode); the Linux run covers it.</summary>
    [Test]
    public async Task SymbolicLink_ComparedNotWritten(CancellationToken cancellationToken)
    {
        var target = await CreateDocumentAsync($"{Begin}\nold\n{End}\n", cancellationToken);
        var folder = CreateTempDirectory();
        var link = Path.Combine(folder, "link.md");
        var dangling = Path.Combine(folder, "dangling.md");
        try
        {
            File.CreateSymbolicLink(link, target);
            File.CreateSymbolicLink(dangling, Path.Combine(folder, "missing.md"));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Skip.Test("This process may not create a symbolic link: " + failure.Message);
        }

        var compared = await DocumentBlockEvaluator.EvaluateAsync("old\n", link, Begin, End, false, cancellationToken);
        var exception = await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync("new\n", link, Begin, End, true, cancellationToken))
            .Throws<IOException>();
        var missing = await DocumentBlockEvaluator.EvaluateAsync("a\n", dangling, Begin, End, false, cancellationToken);

        await Assert.That(compared.Outcome).IsEqualTo(DocumentBlockOutcome.Matched);
        await Assert.That(exception!.Message).Contains("is a symbolic link");
        await Assert.That(new FileInfo(link).LinkTarget).IsEqualTo(target);
        await Assert.That(await File.ReadAllTextAsync(target, cancellationToken)).IsEqualTo($"{Begin}\nold\n{End}\n");
        await Assert.That(File.Exists(await DocumentBlockEvaluator.LockFilePathAsync(link, cancellationToken))).IsFalse();
        await Assert.That(missing.Outcome).IsEqualTo(DocumentBlockOutcome.BlockNotFound);
        await Assert.That(missing.Describe()).StartsWith("Document block not found: the document does not exist.");
    }

    /// <summary>A document in a folder that does not exist is a document that does not exist.</summary>
    [Test]
    public async Task NotFound_MissingFolder(CancellationToken cancellationToken)
    {
        var path = Path.Combine(CreateTempDirectory(), "absent", DocumentName);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\n", path, Begin, End, false, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.BlockNotFound);
    }

    /// <summary>A lock file the process may not open fails the accept at once with the access error, rather than after
    /// the whole wait for another holder, and the document stays as it was. Skipped as root on Unix, which may open any
    /// file.</summary>
    [Test]
    public async Task Accept_LockFileAccessDenied_FailsAtOnce(CancellationToken cancellationToken)
    {
        Skip.When(!OperatingSystem.IsWindows() && string.Equals(Environment.UserName, "root", StringComparison.Ordinal), "Root may open any file.");
        var path = await CreateDocumentAsync($"{Begin}\nold\n{End}\n", cancellationToken);
        var lockPath = await DocumentBlockEvaluator.LockFilePathAsync(path, cancellationToken);
        using (await HoldLockFileAsync(path, cancellationToken))
        {
            // Create the lock file, then release it.
        }

        DenyAccess(lockPath);
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();

            await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync("new\n", path, Begin, End, true, cancellationToken))
                .Throws<UnauthorizedAccessException>();

            await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
            await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo($"{Begin}\nold\n{End}\n");
        }
        finally
        {
            AllowAccess(lockPath);
        }
    }

    /// <summary>The lock folder in the temporary folder is named after the account, else the <c>USER</c> variable,
    /// else <c>user</c>; the lock files are in the process's lock folder.</summary>
    [Test]
    public async Task LockFolder_NamedAfterTheUser(CancellationToken cancellationToken)
    {
        await Assert.That(ExclusiveFileGate.UserName("alice", "bob")).IsEqualTo("alice");
        await Assert.That(ExclusiveFileGate.UserName("", "bob")).IsEqualTo("bob");
        await Assert.That(ExclusiveFileGate.UserName("", "")).IsEqualTo("user");
        await Assert.That(ExclusiveFileGate.UserName("", null)).IsEqualTo("user");
        await Assert.That(ExclusiveFileGate.UserName()).IsNotEmpty();
        await Assert.That(ExclusiveFileGate.TemporaryLockFolder("temporary", "alice")).IsEqualTo(Path.Combine("temporary", "SnapshotAssertions-alice"));
        await Assert.That(Path.GetDirectoryName(await DocumentBlockEvaluator.LockFilePathAsync(Path.GetFullPath("doc.md"), cancellationToken))).IsEqualTo(await ExclusiveFileGate.LockFolderAsync(cancellationToken));
    }

    /// <summary>On Linux and macOS the lock folders to try are in the user's cache folder: <c>$XDG_CACHE_HOME</c> when it
    /// is an absolute path, then <c>.cache</c> of a home folder that is an absolute path other than the root; on Windows the
    /// local application data folder when it is an absolute path.</summary>
    [Test]
    public async Task LockFolders_InTheUsersCacheFolder(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var home = CreateTempDirectory();
        var cache = Path.Combine(home, "c");

        await Assert.That(string.Join('|', ExclusiveFileGate.LockFolders(windows: false, cache, home, null))).IsEqualTo(Path.Combine(cache, "SnapshotAssertions") + "|" + Path.Combine(home, ".cache", "SnapshotAssertions"));
        await Assert.That(string.Join('|', ExclusiveFileGate.LockFolders(windows: false, "relative", home, null))).IsEqualTo(Path.Combine(home, ".cache", "SnapshotAssertions"));
        await Assert.That(ExclusiveFileGate.LockFolders(windows: false, null, "relative", null)).IsEmpty();
        await Assert.That(ExclusiveFileGate.LockFolders(windows: false, "", "/", null)).IsEmpty();
        await Assert.That(ExclusiveFileGate.LockFolders(windows: false, null, "", null)).IsEmpty();
        await Assert.That(ExclusiveFileGate.LockFolders(windows: false, null, null, null)).IsEmpty();
        await Assert.That(string.Join('|', ExclusiveFileGate.LockFolders(windows: true, cache, home, home))).IsEqualTo(Path.Combine(home, "SnapshotAssertions"));
        await Assert.That(ExclusiveFileGate.LockFolders(windows: true, cache, home, "relative")).IsEmpty();
        await Assert.That(ExclusiveFileGate.LockFolders(windows: true, cache, home, "")).IsEmpty();
        await Assert.That(ExclusiveFileGate.LockFolders(windows: true, cache, home, null)).IsEmpty();
        await Assert.That(ExclusiveFileGate.DefaultTemporaryLockFolder()).IsEqualTo(Path.Combine(Path.GetTempPath(), "SnapshotAssertions-" + ExclusiveFileGate.UserName()));
    }

    /// <summary>The first lock folder that can be created and written is used; one that cannot (a read-only cache folder,
    /// or a folder another user left behind) gives way to the next, and the temporary folder comes last.</summary>
    [Test]
    public async Task LockFolder_FirstWritableCandidate(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tried = new List<string>();
        var temporary = Path.Combine("tmp", "SnapshotAssertions-alice");

        await Assert.That(await ExclusiveFileGate.ResolveLockFolderAsync(["a", "b"], () => temporary, Try)).IsEqualTo("a");
        await Assert.That(await ExclusiveFileGate.ResolveLockFolderAsync(["a", "b"], () => temporary, folder => Fail(folder, "a", new UnauthorizedAccessException("Read-only.")))).IsEqualTo("b");
        await Assert.That(await ExclusiveFileGate.ResolveLockFolderAsync(["a", "b"], () => temporary, static _ => Task.FromException(new IOException("A file.")))).IsEqualTo(temporary);
        await Assert.That(await ExclusiveFileGate.ResolveLockFolderAsync([], () => temporary, Try)).IsEqualTo(temporary);
        await Assert.That(await ExclusiveFileGate.ResolveLockFolderAsync(["a"], static () => throw new InvalidOperationException("Not needed."), static _ => Task.CompletedTask)).IsEqualTo("a");
        await Assert.That(tried).IsEquivalentTo(["a"]);

        Task Try(string folder)
        {
            tried.Add(folder);
            return Task.CompletedTask;
        }

        static Task Fail(string folder, string failing, Exception exception)
            => string.Equals(folder, failing, StringComparison.Ordinal) ? Task.FromException(exception) : Task.CompletedTask;
    }

    /// <summary>A lock folder is created, with the folders on its way that are missing, and with Unix file modes each
    /// for its user only, whatever the umask, and written once to check it, leaving nothing behind.</summary>
    [Test]
    public async Task LockFolder_Ensure_LeavesNothingBehind(CancellationToken cancellationToken)
    {
        var cache = Path.Combine(CreateTempDirectory(), "cache");
        var folder = Path.Combine(cache, "SnapshotAssertions");

        await ExclusiveFileGate.EnsureLockFolderAsync(folder, cancellationToken);

        await Assert.That(Directory.EnumerateFileSystemEntries(folder)).IsEmpty();
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That(File.GetUnixFileMode(cache)).IsEqualTo(PrivateFolder);
            await Assert.That(File.GetUnixFileMode(folder)).IsEqualTo(PrivateFolder);
        }
    }

    /// <summary>A lock folder is created for its user only and written once to check it, leaving nothing behind; in a
    /// read-only cache folder it cannot be, so the next folder is used, and the temporary folder when none is left.</summary>
    [Test]
    public async Task LockFolder_ReadOnlyCacheFolder_UsesTheNextFolder(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Skip.Test("Unix file modes, and a process that they bind.");
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var writable = Path.Combine(CreateTempDirectory(), "SnapshotAssertions");
        var readOnly = CreateTempDirectory();
        File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var temporary = Path.Combine(CreateTempDirectory(), "SnapshotAssertions-alice");

            var used = await ExclusiveFileGate.ResolveLockFolderAsync([Path.Combine(readOnly, "SnapshotAssertions"), writable], () => temporary, folder => ExclusiveFileGate.EnsureLockFolderAsync(folder, cancellationToken));
            var fallback = await ExclusiveFileGate.ResolveLockFolderAsync([Path.Combine(readOnly, "SnapshotAssertions")], () => temporary, folder => ExclusiveFileGate.EnsureLockFolderAsync(folder, cancellationToken));

            await Assert.That(used).IsEqualTo(writable);
            await Assert.That(fallback).IsEqualTo(temporary);
            await Assert.That(File.GetUnixFileMode(writable)).IsEqualTo(PrivateFolder);
            await Assert.That(Directory.EnumerateFileSystemEntries(writable)).IsEmpty();
        }
        finally
        {
            File.SetUnixFileMode(readOnly, PrivateFolder);
        }
    }

    /// <summary>With Unix file modes the lock folder, which holds copies of source files, is private: a new one is
    /// created for its user only, and one that others can read or enter is made so.</summary>
    [Test]
    public async Task LockFolder_IsPrivate(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes (Windows: WindowsLockFolderTests).");
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var created = Path.Combine(CreateTempDirectory(), "locks");
        var shared = CreateTempDirectory();
        File.SetUnixFileMode(shared, OpenFolder);

        await ExclusiveFileGate.EnsureLockFolderAsync(created, cancellationToken);
        await ExclusiveFileGate.EnsureLockFolderAsync(shared, cancellationToken);

        await Assert.That(File.GetUnixFileMode(created)).IsEqualTo(PrivateFolder);
        await Assert.That(File.GetUnixFileMode(shared)).IsEqualTo(PrivateFolder);
    }

    /// <summary>A lock folder that is a link is refused: the copies of source files would go where it points.</summary>
    [Test]
    public async Task LockFolder_LinkRefused(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix symbolic links (Windows: WindowsLockFolderTests).");
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var link = Path.Combine(CreateTempDirectory(), "locks");
        Directory.CreateSymbolicLink(link, CreateTempDirectory());

        var exception = await Assert.That(async () => await ExclusiveFileGate.EnsureLockFolderAsync(link, cancellationToken)).Throws<IOException>();

        await Assert.That(exception!.Message).Contains("is a link");
    }

    /// <summary>A lock folder that others can read and whose mode cannot be changed (the change is refused, or does
    /// nothing, as on a file system without Unix file modes) is refused.</summary>
    [Test]
    public async Task LockFolder_ModeCannotBeChanged_Refused(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes.");
            return;
        }

        var refusing = CreateTempDirectory();
        var ignoring = CreateTempDirectory();
        File.SetUnixFileMode(refusing, OpenFolder);
        File.SetUnixFileMode(ignoring, OpenFolder);
        var user = await ExclusiveFileGate.UserIdAsync(ProcessStatus, cancellationToken);

        var refused = await Assert.That(async () =>
            {
                // The guard again: the platform analyzer does not carry the one above into a lambda.
                if (!OperatingSystem.IsWindows())
                    await ExclusiveFileGate.EnsurePrivateFolderAsync(refusing, static (_, _) => throw new UnauthorizedAccessException("Not allowed."), user, null, cancellationToken);
            }).Throws<IOException>();
        var ignored = await Assert.That(async () =>
            {
                if (!OperatingSystem.IsWindows())
                    await ExclusiveFileGate.EnsurePrivateFolderAsync(ignoring, static (_, _) => { }, user, null, cancellationToken);
            }).Throws<IOException>();

        await Assert.That(refused!.Message).Contains("can be read or entered by other users, and its mode cannot be changed");
        await Assert.That(refused.InnerException).IsTypeOf<UnauthorizedAccessException>();
        await Assert.That(ignored!.Message).Contains("its mode cannot be changed");
        await Assert.That(File.GetUnixFileMode(ignoring)).IsEqualTo(OpenFolder);
    }

    /// <summary>A lock folder of another user is refused before anything is written in it or its mode is changed, also
    /// when this process could write in it (as the root user can in any folder).</summary>
    [Test]
    public async Task LockFolder_OfAnotherUser_RefusedBeforeAnyWrite(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes and owners.");
            return;
        }

        var folder = CreateTempDirectory();
        File.SetUnixFileMode(folder, OpenFolder);
        var other = await ExclusiveFileGate.UserIdAsync(ProcessStatus, cancellationToken) + 1;

        var exception = await Assert.That(async () =>
            {
                // The guard again: the platform analyzer does not carry the one above into a lambda.
                if (!OperatingSystem.IsWindows())
                    await ExclusiveFileGate.EnsurePrivateFolderAsync(folder, File.SetUnixFileMode, other, null, cancellationToken);
            }).Throws<IOException>();

        await Assert.That(exception!.Message).Contains("belongs to another user");
        await Assert.That(File.GetUnixFileMode(folder)).IsEqualTo(OpenFolder);
        await Assert.That(Directory.EnumerateFileSystemEntries(folder)).IsEmpty();
    }

    /// <summary>An access list that allows access refuses the lock folder: on a folder on its path, before any missing
    /// folder is created, and on the lock folder itself; a reader that finds none lets it be used. The reader is a
    /// stand-in here; on macOS the real one runs in <see cref="LockFolder_MacAccessLists"/>.</summary>
    [Test]
    public async Task LockFolder_AccessListThatAllows_Refused(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes.");
            return;
        }

        var holder = CreateTempDirectory();
        var parent = CreateTempDirectory();
        var existing = Path.Combine(parent, "locks");
        Directory.CreateDirectory(existing, PrivateFolder);
        var user = await ExclusiveFileGate.UserIdAsync(ProcessStatus, cancellationToken);

        var beforeCreating = await Assert.That(async () =>
            {
                // The guard again: the platform analyzer does not carry the one above into a lambda.
                if (!OperatingSystem.IsWindows())
                    await ExclusiveFileGate.EnsurePrivateFolderAsync(Path.Combine(holder, "cache", "locks"), File.SetUnixFileMode, user, path => string.Equals(path, holder, StringComparison.Ordinal), cancellationToken);
            }).Throws<IOException>();
        var onItsPath = await Assert.That(async () =>
            {
                if (!OperatingSystem.IsWindows())
                    await ExclusiveFileGate.EnsurePrivateFolderAsync(existing, File.SetUnixFileMode, user, path => string.Equals(path, parent, StringComparison.Ordinal), cancellationToken);
            }).Throws<IOException>();
        var itself = await Assert.That(async () =>
            {
                if (!OperatingSystem.IsWindows())
                    await ExclusiveFileGate.EnsurePrivateFolderAsync(existing, File.SetUnixFileMode, user, path => string.Equals(path, existing, StringComparison.Ordinal), cancellationToken);
            }).Throws<IOException>();
        await ExclusiveFileGate.EnsurePrivateFolderAsync(existing, File.SetUnixFileMode, user, static _ => false, cancellationToken);

        await Assert.That(beforeCreating!.Message).Contains($"is under '{holder}', whose access list allows access (an allow entry)");
        await Assert.That(Directory.Exists(Path.Combine(holder, "cache"))).IsFalse();
        await Assert.That(onItsPath!.Message).Contains($"is under '{parent}', whose access list allows access");
        await Assert.That(itself!.Message).Contains($"The lock folder '{existing}' has an access list that allows access");
    }

    /// <summary>Without a reader (where the mode shows access lists, as on Linux) there is no access-list problem.</summary>
    [Test]
    public async Task LockFolder_AccessListProblem_WithoutAReader(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await Assert.That(ExclusiveFileGate.AccessListProblem("locks", ["locks", "holder"], null)).IsNull();
        await Assert.That(ExclusiveFileGate.AccessListProblem("locks", ["locks", "holder"], static _ => false)).IsNull();
    }

    /// <summary>On macOS the access list of a folder is read: none, or one that only denies, allows nothing; one with an
    /// allow entry refuses a lock folder under it; one that cannot be read throws.</summary>
    [Test]
    public async Task LockFolder_MacAccessLists(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip.Test("Access lists of macOS.");
            return;
        }

        var plain = CreateTempDirectory();
        var denying = CreateTempDirectory();
        var allowing = CreateTempDirectory();
        var closed = CreateTempDirectory();
        var inside = Path.Combine(closed, "inside");
        Directory.CreateDirectory(inside, PrivateFolder);
        try
        {
            await AddAccessEntryAsync(denying, "everyone deny delete", cancellationToken);
            await AddAccessEntryAsync(allowing, "everyone allow list,search", cancellationToken);
            File.SetUnixFileMode(closed, UnixFileMode.None);

            await Assert.That(MacAccessLists.AllowsAccess(plain)).IsFalse();
            await Assert.That(MacAccessLists.AllowsAccess(denying)).IsFalse();
            await Assert.That(MacAccessLists.AllowsAccess(allowing)).IsTrue();
            if (!Environment.IsPrivilegedProcess)
            {
                // The root user reads past a folder's mode, so only another user finds the list unreadable.
                await Assert.That(() =>
                    {
                        if (OperatingSystem.IsMacOS())
                            MacAccessLists.AllowsAccess(inside);
                    }).Throws<IOException>().WithMessageContaining("cannot be read", StringComparison.Ordinal);
            }
            File.SetUnixFileMode(closed, PrivateFolder);
            await ExclusiveFileGate.EnsureLockFolderAsync(Path.Combine(denying, "locks"), cancellationToken);
            var exception = await Assert.That(async () => await ExclusiveFileGate.EnsureLockFolderAsync(Path.Combine(allowing, "locks"), cancellationToken)).Throws<IOException>();

            await Assert.That(exception!.Message).Contains($"is under '{allowing}', whose access list allows access");
        }
        finally
        {
            // A deny-delete entry binds the owner too, so the folders could not be removed after the test.
            File.SetUnixFileMode(closed, PrivateFolder);
            await RemoveAccessListAsync(denying);
            await RemoveAccessListAsync(allowing);
        }
    }

    /// <summary>A lock folder under a folder that others can write in without the sticky bit is refused, also further up
    /// its path, before any missing folder is created, as another user could rename what that folder holds and put a
    /// folder of their own in its place; with the sticky bit, as the temporary folder has, it is used, and so is one under
    /// a link, by the folders the link leads to.</summary>
    [Test]
    public async Task LockFolder_UnderAFolderOthersCanChange_Refused(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes.");
            return;
        }

        const UnixFileMode Shared = PrivateFolder | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        var holder = CreateTempDirectory();
        var existing = Path.Combine(holder, "existing");
        Directory.CreateDirectory(existing, PrivateFolder);
        var link = Path.Combine(CreateTempDirectory(), "link");
        Directory.CreateSymbolicLink(link, CreateTempDirectory());
        File.SetUnixFileMode(holder, Shared);

        var inside = await Assert.That(async () => await ExclusiveFileGate.EnsureLockFolderAsync(Path.Combine(holder, "locks"), cancellationToken)).Throws<IOException>();
        var further = await Assert.That(async () => await ExclusiveFileGate.EnsureLockFolderAsync(Path.Combine(existing, "locks"), cancellationToken)).Throws<IOException>();
        var created = Directory.Exists(Path.Combine(holder, "locks")) || Directory.Exists(Path.Combine(existing, "locks"));
        File.SetUnixFileMode(holder, Shared | UnixFileMode.StickyBit);
        await ExclusiveFileGate.EnsureLockFolderAsync(Path.Combine(holder, "cache", "locks"), cancellationToken);
        await ExclusiveFileGate.EnsureLockFolderAsync(Path.Combine(link, "locks"), cancellationToken);

        await Assert.That(inside!.Message).Contains($"is under '{holder}', where another user could put a folder of their own in its place");
        await Assert.That(further!.Message).Contains($"The lock folder '{Path.Combine(existing, "locks")}' is under '{holder}'");
        await Assert.That(created).IsFalse();
        await Assert.That(File.GetUnixFileMode(Path.Combine(holder, "cache", "locks"))).IsEqualTo(PrivateFolder);
        await Assert.That(Directory.Exists(Path.Combine(link, "locks"))).IsTrue();
    }

    /// <summary>A link on the lock folder's path that leads, with <c>..</c>, from a folder reached through another link
    /// is followed as the system follows it: from the folder the first link leads to, not by the text of the path.</summary>
    [Test]
    public async Task LockFolder_LinkWithParentStep_FollowedAsTheSystemDoes(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix links and file modes.");
            return;
        }

        var root = CreateTempDirectory();
        var user = Path.Combine(root, "real", "home", "u");
        var shared = Path.Combine(root, "real", "shared", "cache");
        // One level at a time, each for its user only whatever the umask, so that only the shared folder is open.
        foreach (var level in new[] { "real", "real/home", "real/home/u", "real/shared", "real/shared/cache", "shared", "shared/cache" })
            Directory.CreateDirectory(Path.Combine(root, level), PrivateFolder);
        File.SetUnixFileMode(shared, PrivateFolder | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
        Directory.CreateSymbolicLink(Path.Combine(root, "home"), Path.Combine("real", "home"));
        Directory.CreateSymbolicLink(Path.Combine(user, ".cache"), Path.Combine("..", "..", "shared", "cache"));

        var exception = await Assert.That(async () => await ExclusiveFileGate.EnsureLockFolderAsync(Path.Combine(root, "home", "u", ".cache", "locks"), cancellationToken)).Throws<IOException>();

        await Assert.That(exception!.Message).Contains($"is under '{shared}'");
    }

    /// <summary>The folders on a path are the root and each folder passed, up to the folder reached; for a link, the link
    /// and the folders on the way it leads, with <c>.</c> and <c>..</c> in its target followed as the system does (<c>..</c>
    /// stays at the root), each once; a path through too many links is refused.</summary>
    [Test]
    public async Task LockFolder_FoldersOnPath(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix links without privileges.");
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var parent = CreateTempDirectory();
        var target = CreateTempDirectory();
        Directory.CreateDirectory(Path.Combine(target, "sub"), PrivateFolder);
        var absolute = Path.Combine(parent, "absolute");
        var relative = Path.Combine(parent, "relative");
        var fromRoot = Path.Combine(parent, "fromRoot");
        var loop = Path.Combine(parent, "loop");
        Directory.CreateSymbolicLink(absolute, target);
        Directory.CreateSymbolicLink(relative, "./" + Path.Combine("..", Path.GetFileName(target), "sub"));
        Directory.CreateSymbolicLink(fromRoot, "/.." + target);
        Directory.CreateSymbolicLink(loop, "loop");

        var plain = ExclusiveFileGate.FoldersOnPath(parent);
        var throughAbsolute = ExclusiveFileGate.FoldersOnPath(absolute);
        var throughRelative = ExclusiveFileGate.FoldersOnPath(relative);
        var throughRoot = ExclusiveFileGate.FoldersOnPath(fromRoot);

        await Assert.That(plain[0]).IsEqualTo("/");
        await Assert.That(plain[^1]).IsEqualTo(parent);
        for (var folder = parent; folder is not null; folder = Path.GetDirectoryName(folder))
            await Assert.That(plain).Contains(folder);
        await Assert.That(throughAbsolute.TakeLast(2)).IsEquivalentTo([absolute, target]);
        await Assert.That(throughRelative.TakeLast(3)).IsEquivalentTo([relative, target, Path.Combine(target, "sub")]);
        await Assert.That(throughRoot[^1]).IsEqualTo(target);
        await Assert.That(throughRelative.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(throughRelative.Count);
        await Assert.That(() =>
            {
                // The guard again: the platform analyzer does not carry the one above into a lambda.
                if (!OperatingSystem.IsWindows())
                    ExclusiveFileGate.FoldersOnPath(loop);
            }).Throws<IOException>().WithMessageContaining("passes through too many links", StringComparison.Ordinal);
    }

    /// <summary>A link is refused as a lock folder, and so is a folder of another user than this process's.</summary>
    /// <param name="isLink">Whether the lock folder is a link.</param>
    /// <param name="owner">The lock folder's owner ID.</param>
    /// <param name="user">The process's user ID.</param>
    /// <param name="expected">A part of the problem, or <see langword="null"/> for none.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments(true, 1000, 1000, "is a link", DisplayName = "ForeignFolder_Link")]
    [Arguments(false, 1000, 1000, null, DisplayName = "ForeignFolder_UsersOwnFolder")]
    [Arguments(false, 0, 0, null, DisplayName = "ForeignFolder_RootUsersOwnFolder")]
    [Arguments(false, 1000, 0, "belongs to another user", DisplayName = "ForeignFolder_RootUserInAnotherUsersFolder")]
    [Arguments(false, 0, 1000, "belongs to another user", DisplayName = "ForeignFolder_UserInTheRootUsersFolder")]
    [Arguments(false, 2000, 1000, "belongs to another user", DisplayName = "ForeignFolder_UserInAnotherUsersFolder")]
    public async Task LockFolder_ForeignFolderProblem(bool isLink, int owner, int user, string? expected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var problem = ExclusiveFileGate.ForeignFolderProblem("locks", new ExclusiveFileGate.FolderStatus(isLink, owner, PrivateFolder), user);

        if (expected is null)
            await Assert.That(problem).IsNull();
        else
            await Assert.That(problem).Contains(expected);
    }

    /// <summary>Each folder on the lock folder's path must belong to the user or the root user, and let only its owner
    /// write in it unless it has the sticky bit; the owner of a folder with the sticky bit can still rename what is in
    /// it. A link on the path must belong to the user or the root user, whatever its mode. Here the folder in the middle
    /// of the path decides.</summary>
    /// <param name="isLink">Whether the folder is a link.</param>
    /// <param name="owner">The folder's owner ID.</param>
    /// <param name="mode">Its mode, as an octal number.</param>
    /// <param name="replaceable">Whether another user could replace the lock folder.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments(false, 1000, "755", false, DisplayName = "Replaceable_UsersOwnFolder")]
    [Arguments(false, 0, "755", false, DisplayName = "Replaceable_RootUsersFolder")]
    [Arguments(false, 0, "1777", false, DisplayName = "Replaceable_StickyTemporaryFolder")]
    [Arguments(false, 1000, "1777", false, DisplayName = "Replaceable_UsersOwnStickyFolder")]
    [Arguments(true, 1000, "777", false, DisplayName = "Replaceable_UsersOwnLink")]
    [Arguments(true, 0, "777", false, DisplayName = "Replaceable_RootUsersLink")]
    [Arguments(false, 2000, "755", true, DisplayName = "Replaceable_AnotherUsersFolder")]
    [Arguments(false, 2000, "1777", true, DisplayName = "Replaceable_AnotherUsersStickyFolder")]
    [Arguments(true, 2000, "777", true, DisplayName = "Replaceable_AnotherUsersLink")]
    [Arguments(false, 1000, "775", true, DisplayName = "Replaceable_GroupCanWrite")]
    [Arguments(false, 1000, "757", true, DisplayName = "Replaceable_OthersCanWrite")]
    [Arguments(false, 0, "777", true, DisplayName = "Replaceable_RootUsersFolderWithoutStickyBit")]
    public async Task LockFolder_ReplaceableProblem(bool isLink, int owner, string mode, bool replaceable, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var safe = new ExclusiveFileGate.FolderStatus(false, 0, (UnixFileMode)Convert.ToInt32("755", 8));
        var status = new ExclusiveFileGate.FolderStatus(isLink, owner, (UnixFileMode)Convert.ToInt32(mode, 8));

        var problem = ExclusiveFileGate.ReplaceableProblem("/h\nx/a/locks", ["/h\nx/a", "/h\nx", "/"], [safe, status, safe], user: 1000);

        if (replaceable)
            await Assert.That(problem).IsEqualTo("The lock folder '/h\\nx/a/locks' is under '/h\\nx', where another user could put a folder of their own in its place. SnapshotAssertions keeps copies of source files in the lock folder, so it uses only one that no other user can reach: point XDG_CACHE_HOME (or, for the temporary folder, TMPDIR) to a folder of your own.");
        else
            await Assert.That(problem).IsNull();
    }

    /// <summary>The statuses are read without following a link at the end of a path: a folder of this process's user,
    /// with the mode .NET reads, a link to it, and the root folder.</summary>
    [Test]
    public async Task LockFolder_ReadStatuses(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes and owners.");
            return;
        }

        var folder = CreateTempDirectory();
        var link = Path.Combine(CreateTempDirectory(), "link");
        Directory.CreateSymbolicLink(link, folder);

        var statuses = await ExclusiveFileGate.ReadStatusesAsync([folder, link, "/"], cancellationToken);
        var user = await ExclusiveFileGate.UserIdAsync(ProcessStatus, cancellationToken);

        await Assert.That(statuses[0]).IsEqualTo(new ExclusiveFileGate.FolderStatus(false, user, File.GetUnixFileMode(folder)));
        await Assert.That(statuses[1].IsLink).IsTrue();
        await Assert.That(statuses[1].OwnerId).IsEqualTo(user);
        await Assert.That(statuses[2].IsLink).IsFalse();
    }

    /// <summary>The process's user ID comes from the Linux status file, else (missing, or unreadable unless for the root
    /// user, then empty) from the owner of a new folder in the temporary folder; each gives the owner of a folder this
    /// process creates.</summary>
    [Test]
    public async Task LockFolder_UserId(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix owners.");
            return;
        }

        var unreadable = Path.Combine(CreateTempDirectory(), "status");
        await File.WriteAllTextAsync(unreadable, "", cancellationToken);
        File.SetUnixFileMode(unreadable, UnixFileMode.None);

        var fromStatus = await ExclusiveFileGate.UserIdAsync(ProcessStatus, cancellationToken);
        var withoutStatus = await ExclusiveFileGate.UserIdAsync(Path.Combine(CreateTempDirectory(), "missing"), cancellationToken);
        var withUnreadableStatus = await ExclusiveFileGate.UserIdAsync(unreadable, cancellationToken);
        var owner = (await ExclusiveFileGate.ReadStatusesAsync([CreateTempDirectory()], cancellationToken))[0].OwnerId;

        await Assert.That(fromStatus).IsEqualTo(owner);
        await Assert.That(withoutStatus).IsEqualTo(owner);
        await Assert.That(withUnreadableStatus).IsEqualTo(owner);
    }

    /// <summary>The effective user ID is the second ID of the <c>Uid:</c> line, as a tar entry records it; none without a
    /// readable line.</summary>
    [Test]
    public async Task LockFolder_EffectiveUserId(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await Assert.That(ExclusiveFileGate.EffectiveUserId(null)).IsNull();
        await Assert.That(ExclusiveFileGate.EffectiveUserId(["Name:\ttest"])).IsNull();
        await Assert.That(ExclusiveFileGate.EffectiveUserId(["Uid:\t1000"])).IsNull();
        await Assert.That(ExclusiveFileGate.EffectiveUserId(["Uid:\ta\tb\tc\td"])).IsNull();
        await Assert.That(ExclusiveFileGate.EffectiveUserId(["Name:\ttest", "Uid:\t1000\t1001\t1000\t1001", "Gid:\t5\t5\t5\t5"])).IsEqualTo(1001);
        await Assert.That(ExclusiveFileGate.EffectiveUserId(["Uid: 0 4294967294 0 0"])).IsEqualTo(-2);
    }

    /// <summary>A document that does not exist: not found, also in accept mode, and nothing is created.</summary>
    [Test]
    public async Task NotFound_MissingDocument(CancellationToken cancellationToken)
    {
        var path = Path.Combine(CreateTempDirectory(), DocumentName);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\n", path, Begin, End, true, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.BlockNotFound);
        await Assert.That(result.IsPass).IsFalse();
        await Assert.That(File.Exists(path)).IsFalse();
        await Assert.That(Lf(result.Describe())).IsEqualTo(
            "Document block not found: the document does not exist.\n"
            + $"  Document:     {path}\n"
            + $"  Begin marker: {Begin}\n"
            + $"  End marker:   {End}\n"
            + "\n"
            + "A block is written only between marker lines the document has: add the begin marker on one line and the\n"
            + "end marker on a line after it, then set SNAPSHOT_ACCEPT=1 (in a non-CI shell) to write the block.\n");
    }

    /// <summary>No line is the begin marker: not found, and accept mode does not write.</summary>
    [Test]
    public async Task NotFound_NoBeginMarker(CancellationToken cancellationToken)
    {
        var content = $"{Begin} \na\n{End}\n";
        var path = await CreateDocumentAsync(content, cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\n", path, Begin, End, true, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.BlockNotFound);
        await Assert.That(result.Describe()).StartsWith("Document block not found: no line of the document is the begin marker.");
        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo(content);
    }

    /// <summary>The begin marker on two lines: not found, naming both lines.</summary>
    [Test]
    public async Task NotFound_BeginMarkerTwice(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"x\n{Begin}\na\n{End}\n{Begin}\nb\n{End}\n{Begin}\n", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\n", path, Begin, End, false, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.BlockNotFound);
        await Assert.That(result.Describe()).StartsWith("Document block not found: the begin marker is on more than one line (lines 2 and 5).");
    }

    /// <summary>No end marker after the begin marker: not found, naming the begin marker's line.</summary>
    [Test]
    public async Task NotFound_NoEndMarkerAfterBegin(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentAsync($"{End}\nx\n{Begin}\na\n", cancellationToken);

        var result = await DocumentBlockEvaluator.EvaluateAsync("a\n", path, Begin, End, true, cancellationToken);

        await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.BlockNotFound);
        await Assert.That(result.Describe()).StartsWith("Document block not found: no line after the begin marker (line 3) is the end marker.");
    }

    /// <summary>A document that is not valid UTF-8 is refused before anything is compared or written.</summary>
    [Test]
    public async Task InvalidUtf8_Throws(CancellationToken cancellationToken)
    {
        var path = await CreateDocumentBytesAsync([.. Encoding.UTF8.GetBytes($"{Begin}\n"), 0xFF, 0x0A, .. Encoding.UTF8.GetBytes($"{End}\n")], cancellationToken);

        var exception = await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync("a\n", path, Begin, End, true, cancellationToken))
            .Throws<InvalidDataException>();

        await Assert.That(exception!.Message).Contains(ExclusiveFileGate.LockKey(path));
        await Assert.That(exception.Message).Contains("not valid utf-8 text");
    }

    /// <summary>A read-only document fails the accept with the path in the message, keeps its content, and no temporary
    /// file is left. Windows only: elsewhere a read-only file can be replaced by a move.</summary>
    [Test]
    public async Task Accept_ReadOnlyDocument_ThrowsAndCleansUp(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Skip.Unless(OperatingSystem.IsWindows(), "A read-only file blocks a replace-move on Windows only.");
        var path = await CreateDocumentAsync($"{Begin}\nold\n{End}\n", cancellationToken);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var exception = await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync("new\n", path, Begin, End, true, cancellationToken))
                .Throws<UnauthorizedAccessException>();

            await Assert.That(exception!.Message).Contains($"Access to the file '{ExclusiveFileGate.LockKey(path)}' failed after repeated attempts");
            await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo($"{Begin}\nold\n{End}\n");
            await Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!).Length).IsEqualTo(1);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    /// <summary>A canceled token stops the evaluation before the document is read.</summary>
    [Test]
    public async Task CanceledToken_Throws(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync("a\n", "doc.md", Begin, End, false, source.Token))
            .Throws<OperationCanceledException>();
    }

    /// <summary>Null arguments are refused, naming the parameter.</summary>
    [Test]
    [Arguments(0, "actualBlock")]
    [Arguments(1, "documentPath")]
    [Arguments(2, "beginMarker")]
    [Arguments(3, "endMarker")]
    public async Task NullArgument_Throws(int nullIndex, string parameterName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string?[] arguments = ["a\n", "doc.md", Begin, End];
        arguments[nullIndex] = null;

        var exception = await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync(arguments[0]!, arguments[1]!, arguments[2]!, arguments[3]!, false, cancellationToken))
            .Throws<ArgumentNullException>();

        await Assert.That(exception!.ParamName).IsEqualTo(parameterName);
    }

    /// <summary>An empty or white-space path, an empty marker, a marker with a line break, and equal markers are refused,
    /// naming the parameter.</summary>
    [Test]
    [Arguments(" ", Begin, End, "documentPath")]
    [Arguments("doc.md", "", End, "beginMarker")]
    [Arguments("doc.md", Begin, "", "endMarker")]
    [Arguments("doc.md", "a\rb", End, "beginMarker")]
    [Arguments("doc.md", Begin, "a\nb", "endMarker")]
    [Arguments("doc.md", Begin, Begin, "endMarker")]
    public async Task InvalidArgument_Throws(string documentPath, string beginMarker, string endMarker, string parameterName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var exception = await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync("a\n", documentPath, beginMarker, endMarker, false, cancellationToken))
            .Throws<ArgumentException>();

        await Assert.That(exception!.ParamName).IsEqualTo(parameterName);
    }

    /// <summary>An actual block with a marker line is refused: written between the markers, it could not be read back.</summary>
    [Test]
    [Arguments(Begin)]
    [Arguments(End)]
    public async Task BlockWithMarkerLine_Throws(string marker, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var exception = await Assert.That(async () => await DocumentBlockEvaluator.EvaluateAsync("a\n" + marker + "\n", "doc.md", Begin, End, true, cancellationToken))
            .Throws<ArgumentException>();

        await Assert.That(exception!.ParamName).IsEqualTo("actualBlock");
        await Assert.That(exception.Message).StartsWith("Line 2 of the actual block is a marker line");
    }

    /// <summary>The description escapes a line break in the path, so the path stays on its line; a matched result
    /// describes itself in one line; a null writer is refused.</summary>
    [Test]
    public async Task Describe_EscapesPath_NullWriterThrows(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var mismatch = DocumentBlockResult.Mismatched("dir\nname.md", 7, "-a" + Environment.NewLine);
        var matched = DocumentBlockResult.Matched("dir\r\nname.md");

        await Assert.That(mismatch.Describe()).Contains("  Document: dir\\nname.md:7 (the first difference)");
        await Assert.That(matched.Describe()).IsEqualTo("Document block matched: dir\\r\\nname.md" + Environment.NewLine);
        await Assert.That(() => matched.WriteDescription(null!)).Throws<ArgumentNullException>();
    }

    /// <summary>Removes the temporary directories, and the lock files that accepting their documents left in the
    /// temporary folder (the evaluator keeps a document's lock file for the next evaluation).</summary>
    [After(Class)]
    public static async Task DeleteTempDirectories(CancellationToken cancellationToken)
    {
        foreach (var directory in TempDirectories)
        {
            var lockPath = await DocumentBlockEvaluator.LockFilePathAsync(Path.Combine(directory, DocumentName), cancellationToken);
            if (File.Exists(lockPath))
                File.Delete(lockPath);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void DenyAccess(string path)
    {
        if (OperatingSystem.IsWindows())
            File.SetAttributes(path, FileAttributes.ReadOnly);
        else
            File.SetUnixFileMode(path, UnixFileMode.UserRead);
    }

    private static void AllowAccess(string path)
    {
        if (OperatingSystem.IsWindows())
            File.SetAttributes(path, FileAttributes.Normal);
        else
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static async Task<FileStream> HoldLockFileAsync(string documentPath, CancellationToken cancellationToken)
    {
        var lockPath = await DocumentBlockEvaluator.LockFilePathAsync(documentPath, cancellationToken);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static async Task<string> CreateDocumentAsync(string content, CancellationToken cancellationToken)
        => await CreateDocumentBytesAsync(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content), cancellationToken);

    private static async Task<string> CreateDocumentBytesAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        var path = Path.Combine(CreateTempDirectory(), DocumentName);
        await File.WriteAllBytesAsync(path, bytes, cancellationToken);
        return path;
    }

    /// <summary>A folder its user may read, write and enter, and no one else.</summary>
    private const UnixFileMode PrivateFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>The file in which Linux shows a process's user IDs.</summary>
    private const string ProcessStatus = "/proc/self/status";

    /// <summary>A folder others may read and enter too.</summary>
    private const UnixFileMode OpenFolder = PrivateFolder | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "document-block-" + Guid.NewGuid().ToString("N"));
        // For its user only, whatever the umask: a lock folder in it is used only when no one else can write in it. On
        // Unix by the path the system resolves (on macOS /var is a link to /private/var), as the lock folder's checks
        // name it.
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, PrivateFolder);
            directory = ExclusiveFileGate.FoldersOnPath(directory)[^1];
        }

        TempDirectories.Add(directory);
        return directory;
    }

    /// <summary>Adds an entry to the access list of a folder on macOS (<c>chmod +a</c>).</summary>
    /// <param name="folder">The folder.</param>
    /// <param name="entry">The entry, such as <c>everyone allow list,search</c>.</param>
    /// <param name="cancellationToken">The test's token.</param>
    /// <returns>A task that completes when the entry is added.</returns>
    private static Task AddAccessEntryAsync(string folder, string entry, CancellationToken cancellationToken)
        => ChmodAsync(["+a", entry, folder], cancellationToken);

    /// <summary>Removes the access list of a folder on macOS (<c>chmod -N</c>).</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>A task that completes when the list is removed.</returns>
    private static Task RemoveAccessListAsync(string folder) => ChmodAsync(["-N", folder], CancellationToken.None);

    /// <summary>Runs <c>/bin/chmod</c> and throws when it fails.</summary>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="cancellationToken">The test's token.</param>
    /// <returns>A task that completes when chmod has exited.</returns>
    private static async Task ChmodAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("/bin/chmod");
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var chmod = Process.Start(start) ?? throw new InvalidOperationException("chmod did not start.");
        await chmod.WaitForExitAsync(cancellationToken);
        if (chmod.ExitCode is not 0)
            throw new InvalidOperationException($"chmod {string.Join(' ', arguments)} failed with exit code {chmod.ExitCode}.");
    }

    private static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
}
