using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins <see cref="InlineSnapshotEvaluator"/>: the comparison and its failure texts, the argument checks, and accept
/// mode against temporary C# files: which literal it writes where, the calls it tells apart or finds again, and every
/// refusal.
/// </summary>
[Category("Smoke")]
[Timeout(60_000)]
internal sealed class InlineSnapshotEvaluatorTests
{
    private const string Method = "M";

    /// <summary>A write time before any build, as a source file the build compiled has.</summary>
    private static readonly DateTime BeforeTheBuild = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly ConcurrentBag<string> TempDirectories = [];

    /// <summary>Removes the temporary folders of this class's tests.</summary>
    /// <param name="ct">The token.</param>
    [After(Class)]
    public static void DeleteTempDirectories(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var directory in TempDirectories)
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(directory, recursive: true);
        }
    }

    // ----- comparison -----

    /// <summary>An equal value passes; line endings are not compared, and nothing is written.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Compare_EqualValue_Matches(CancellationToken ct)
    {
        var site = Site("/no/such/File.cs", 3, "\"a\\nb\\n\"", "a\nb\n");

        var result = await InlineSnapshotEvaluator.EvaluateAsync("a\r\nb\r\n", site, SnapshotOptions.Default, acceptMode: false, ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        await Assert.That(result.IsPass).IsTrue();
        await Assert.That(result.FilePath).IsEqualTo("/no/such/File.cs");
        await Assert.That(result.LineNumber).IsEqualTo(3);
        await Assert.That(result.Describe()).IsEqualTo("Inline snapshot matched: /no/such/File.cs:3" + Environment.NewLine);
    }

    /// <summary>The empty string is an expected value of its own: it matches the empty string, and fails other content as
    /// a mismatch.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Compare_EmptyExpected_IsAValue(CancellationToken ct)
    {
        var site = Site("/no/such/File.cs", 3, "\"\"", string.Empty);

        var matched = await InlineSnapshotEvaluator.EvaluateAsync(string.Empty, site, SnapshotOptions.Default, acceptMode: false, ct);
        var mismatched = await InlineSnapshotEvaluator.EvaluateAsync("x", site, SnapshotOptions.Default, acceptMode: false, ct);

        await Assert.That(matched.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        await Assert.That(mismatched.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
    }

    /// <summary>A call without an expected value fails with the value on one line and how to write it.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Compare_NoExpectedValue_OneLine(CancellationToken ct)
    {
        var site = Site("/repo/OrderTests.cs", 42, null, null);

        var result = await InlineSnapshotEvaluator.EvaluateAsync("Order(id=42 status=Shipped)", site, SnapshotOptions.Default, acceptMode: false, ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.NoBaseline);
        await Assert.That(result.IsPass).IsFalse();
        await Assert.That(Lf(result.Describe())).IsEqualTo(
            "Inline snapshot has no expected value.\n"
            + "  Call:   /repo/OrderTests.cs:42\n"
            + "  Actual: Order(id=42 status=Shipped)\n"
            + "\n"
            + "To write the actual value into the call, set SNAPSHOT_ACCEPT=1 (in a non-CI shell) and run the test again.\n");
    }

    /// <summary>The empty string without an expected value is named, not left blank.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Compare_NoExpectedValue_EmptyString(CancellationToken ct)
    {
        var result = await InlineSnapshotEvaluator.EvaluateAsync(string.Empty, Site("/f.cs", 1, null, null), SnapshotOptions.Default, acceptMode: false, ct);

        await Assert.That(result.Describe()).Contains("  Actual: (the empty string)");
    }

    /// <summary>A multi-line value without an expected value is listed indented, cut after twenty lines, and its volatile
    /// values are pointed out.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Compare_NoExpectedValue_ManyLines(CancellationToken ct)
    {
        var value = "id=11111111-2222-3333-4444-555555555555\n" + string.Concat(Enumerable.Range(1, 24).Select(i => $"line {i}\n"));

        var result = await InlineSnapshotEvaluator.EvaluateAsync(value, Site("/f.cs", 1, null, null), SnapshotOptions.Default, acceptMode: false, ct);

        var text = Lf(result.Describe());
        await Assert.That(text).Contains("  Actual (25 lines):\n    id=11111111-2222-3333-4444-555555555555\n    line 1\n");
        await Assert.That(text).Contains("    line 19\n    ... (5 more lines)\n");
        await Assert.That(text).DoesNotContain("line 20");
        await Assert.That(text).Contains("Consider .WithScrubber(Scrubbers.Guid)");
    }

    /// <summary>One line with a final line break is listed as one line.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Compare_NoExpectedValue_OneLineWithLineBreak(CancellationToken ct)
    {
        var result = await InlineSnapshotEvaluator.EvaluateAsync("a\r\n", Site("/f.cs", 1, null, null), SnapshotOptions.Default, acceptMode: false, ct);

        await Assert.That(Lf(result.Describe())).Contains("  Actual (1 line):\n    a\n");
    }

    /// <summary>A different value fails with a diff of the inline snapshot's lines against the actual value's, the
    /// scrubber suggestions, and how to rewrite it.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Compare_Mismatch_Diff(CancellationToken ct)
    {
        var site = Site("/repo/TimelineTests.cs", 73, "\"\"\"...\"\"\"", "+0ms evict.0\n+50ms evict.1\n");

        var result = await InlineSnapshotEvaluator.EvaluateAsync("+0ms evict.0\n+60ms evict.1\n", site, SnapshotOptions.Default, acceptMode: false, ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
        await Assert.That(Lf(result.Describe())).IsEqualTo(
            "Inline snapshot did not match.\n"
            + "  Call: /repo/TimelineTests.cs:73\n"
            + "  Diff: '-' lines are the inline snapshot's, '+' lines the actual value's\n"
            + "\n"
            + " +0ms evict.0\n"
            + "-+50ms evict.1\n"
            + "++60ms evict.1\n"
            + " \n"
            + "\n"
            + "Suggestion: 2 differences match a known volatile pattern.\n"
            + "  - 2 matches for elapsed-ms value. Consider .WithScrubber(Scrubbers.ElapsedMs)\n"
            + "\n"
            + "To rewrite the inline snapshot with the actual value, set SNAPSHOT_ACCEPT=1 (in a non-CI shell) and run the test again.\n");
    }

    /// <summary>A mismatch in the final line break alone, under the Forbidden policy, names the policy.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Compare_Mismatch_ForbiddenTrailingNewline(CancellationToken ct)
    {
        var options = SnapshotOptions.Default with { TrailingNewline = SnapshotTrailingNewline.Forbidden };

        var result = await InlineSnapshotEvaluator.EvaluateAsync("a\n", Site("/f.cs", 1, "\"a\"", "a"), options, acceptMode: false, ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
        await Assert.That(result.Describe()).Contains("Forbidden");
    }

    /// <summary>A diff without a final line break gets one, and an empty diff shows no diff section.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Describe_MismatchDiffShapes(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var site = Site("/f.cs", 1, "\"a\"", "a");

        var open = Lf(InlineSnapshotResult.Mismatched(site, "-a\n+b").Describe());
        var empty = Lf(InlineSnapshotResult.Mismatched(site, string.Empty).Describe());

        await Assert.That(open).Contains("\n-a\n+b\n\nTo rewrite");
        await Assert.That(empty).IsEqualTo(
            "Inline snapshot did not match.\n  Call: /f.cs:1\n  Diff: '-' lines are the inline snapshot's, '+' lines the actual value's\n\n"
            + "To rewrite the inline snapshot with the actual value, set SNAPSHOT_ACCEPT=1 (in a non-CI shell) and run the test again.\n");
    }

    /// <summary>A path with a line break is shown escaped.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Describe_EscapesThePath(CancellationToken ct)
    {
        var result = await InlineSnapshotEvaluator.EvaluateAsync("a", Site("/a\nb.cs", 2, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: false, ct);

        await Assert.That(result.Describe()).Contains("/a\\nb.cs:2");
    }

    /// <summary>The description can be written to a writer; a null writer is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task WriteDescription_NullWriter_Throws(CancellationToken ct)
    {
        var result = await InlineSnapshotEvaluator.EvaluateAsync("a", Site("/f.cs", 1, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: false, ct);

        await Assert.That(() => result.WriteDescription(null!)).Throws<ArgumentNullException>();
    }

    // ----- arguments -----

    /// <summary>Options that compare line endings are refused; normalizing to CRLF is allowed.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Options_Ordinal_Refused_CrlfAllowed(CancellationToken ct)
    {
        var site = Site("/f.cs", 1, "\"a\"", "a\nb");
        var ordinal = SnapshotOptions.Default with { LineEndingMode = SnapshotLineEndingMode.Ordinal };
        var crlf = SnapshotOptions.Default with { LineEndingMode = SnapshotLineEndingMode.NormalizeToCRLF };

        var exception = await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("a", site, ordinal, acceptMode: false, ct)).Throws<ArgumentException>();
        var result = await InlineSnapshotEvaluator.EvaluateAsync("a\r\nb", site, crlf, acceptMode: false, ct);

        await Assert.That(exception!.Message).Contains("cannot compare line endings");
        await Assert.That(exception.ParamName).IsEqualTo("options");
        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>A null argument, a site without a method name or file path, and a line below 1 are refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Arguments_Invalid_Throw(CancellationToken ct)
    {
        var site = Site("/f.cs", 1, null, null);
        var options = SnapshotOptions.Default;

        await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync(null!, site, options, ct)).Throws<ArgumentNullException>();
        await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("a", null!, options, ct)).Throws<ArgumentNullException>();
        await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("a", site, null!, ct)).Throws<ArgumentNullException>();
        await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("a", site with { MethodName = " " }, options, ct)).Throws<ArgumentException>();
        await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("a", site with { FilePath = "" }, options, ct)).Throws<ArgumentException>();
        await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("a", site with { LineNumber = 0 }, options, ct)).Throws<ArgumentOutOfRangeException>();
    }

    /// <summary>A canceled token cancels before anything is compared.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Canceled_Throws(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("a", Site("/f.cs", 1, null, null), SnapshotOptions.Default, canceled.Token))
            .Throws<OperationCanceledException>();
    }

    /// <summary>Without accept mode from the environment a missing value fails; this test does not depend on the
    /// environment, as the compared value matches.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task EnvironmentForm_MatchingValue_Matches(CancellationToken ct)
    {
        var result = await InlineSnapshotEvaluator.EvaluateAsync("a", Site("/f.cs", 1, "\"a\"", "a"), SnapshotOptions.Default, ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    // ----- accept mode: what is written where -----

    /// <summary>An empty call gets a regular literal for a one-line value.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_EmptyCall_OneLine(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct);

        var result = await AcceptAsync("Order(id=42)", path, 5, null, ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(result.Describe()).IsEqualTo($"Inline snapshot accepted (SNAPSHOT_ACCEPT=1): {path}:5" + Environment.NewLine);
        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(x).M(\"Order(id=42)\");"));
    }

    /// <summary>A multi-line value becomes a raw literal indented one step past the call's line, with an empty last line
    /// for the final line break.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_EmptyCall_MultiLine(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct);

        await AcceptAsync("a\nb\n", path, 5, null, ct);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(x).M(\"\"\"\n            a\n            b\n\n            \"\"\");"));
    }

    /// <summary>A literal, <see langword="null"/> and a named argument are replaced in place.</summary>
    /// <param name="call">The call before.</param>
    /// <param name="expression">Its expected expression.</param>
    /// <param name="after">The call after.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("Assert.That(x).M(\"old\");", "\"old\"", "Assert.That(x).M(\"new\");")]
    [Arguments("Assert.That(x).M(null);", "null", "Assert.That(x).M(\"new\");")]
    [Arguments("Assert.That(x).M(expected: @\"old\");", "@\"old\"", "Assert.That(x).M(expected: \"new\");")]
    [Arguments("Assert.That(x).M( /* c */ \"old\" );", "\"old\"", "Assert.That(x).M( /* c */ \"new\" );")]
    public async Task Accept_ReplacesTheArgument(string call, string expression, string after, CancellationToken ct)
    {
        var path = await SourceAsync(Method_(call), ct);

        await AcceptAsync("new", path, 5, expression, ct);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_(after));
    }

    /// <summary>A multi-line raw literal on the next lines is replaced, keeping the indentation of its closing
    /// delimiter.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_ExistingRawLiteral_KeepsItsIndentation(CancellationToken ct)
    {
        const string before = "Assert.That(x)\n            .M(\n                  \"\"\"\n                  old\n                  \"\"\");";
        var path = await SourceAsync(Method_(before), ct);

        await AcceptAsync("new\nlines", path, 6, "\"\"\"\n                  old\n                  \"\"\"", ct);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_(
            "Assert.That(x)\n            .M(\n                  \"\"\"\n                  new\n                  lines\n                  \"\"\");"));
    }

    /// <summary>In a CRLF file the literal's line breaks are CRLF, so the file stays all CRLF; a byte order mark stays.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_CrlfFileWithBom_StaysCrlfWithBom(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();").Replace("\n", "\r\n", StringComparison.Ordinal), ct, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        await AcceptAsync("a\nb", path, 5, null, ct);

        var bytes = await File.ReadAllBytesAsync(path, ct);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        await Assert.That(bytes.Take(3)).IsEquivalentTo(new byte[] { 0xEF, 0xBB, 0xBF });
        await Assert.That(text.Replace("\r\n", string.Empty, StringComparison.Ordinal)).DoesNotContain("\n");
        await Assert.That(text).Contains(".M(\"\"\"\r\n            a\r\n            b\r\n            \"\"\");\r\n");
    }

    /// <summary>A UTF-16 file keeps its encoding.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_Utf16File_KeepsItsEncoding(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct, Encoding.Unicode);

        await AcceptAsync("é", path, 5, null, ct);

        var bytes = await File.ReadAllBytesAsync(path, ct);
        await Assert.That(bytes.Take(2)).IsEquivalentTo(new byte[] { 0xFF, 0xFE });
        await Assert.That(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2)).IsEqualTo(Method_("Assert.That(x).M(\"é\");"));
    }

    /// <summary>A tab-indented call gets content indented with one more tab.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_TabIndentedFile_IndentsWithATab(CancellationToken ct)
    {
        var path = await SourceAsync("class C\n{\n\tvoid T()\n\t{\n\t\tAssert.That(x).M();\n\t}\n}\n", ct);

        await AcceptAsync("a\nb", path, 5, null, ct);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("\t\tAssert.That(x).M(\"\"\"\n\t\t\ta\n\t\t\tb\n\t\t\t\"\"\");");
    }

    /// <summary>Two calls on one line with different literals are told apart by the expected expression.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_TwoCallsOnOneLine_DifferentLiterals(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\"); Assert.That(y).M(\"b\");"), ct);

        await AcceptAsync("c", path, 5, "\"b\"", ct);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(x).M(\"a\"); Assert.That(y).M(\"c\");"));
    }

    /// <summary>A call that already holds the value (another process wrote it) passes without a write.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_AlreadyUpToDate_NoWrite(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"new\");"), ct);
        var written = File.GetLastWriteTimeUtc(path);

        var result = await AcceptAsync("new", path, 5, "\"old\"", ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(File.GetLastWriteTimeUtc(path)).IsEqualTo(written);
    }

    /// <summary>A second call below a rewritten multi-line literal is found on its moved line.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_TwoRewritesInOneFile_FollowsTheShift(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();\n        Assert.That(y).M();"), ct);

        await AcceptAsync("a\nb\nc", path, 5, null, ct, member: null);
        await AcceptAsync("d", path, 6, null, ct, member: null);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_(
            "Assert.That(x).M(\"\"\"\n            a\n            b\n            c\n            \"\"\");\n        Assert.That(y).M(\"d\");"));
    }

    /// <summary>A call that is not on its recorded line (lines were inserted above it without a rewrite this run knows
    /// of) is refused, not searched for: another call of the member could hold the same text.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_CallNotOnItsLine_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("// one\n        // two\n        Assert.That(x).M(\"old\");"), ct);

        var exception = await Assert.That(async () => await AcceptAsync("new", path, 5, "\"old\"", ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("does not hold it where the build recorded it");
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("Assert.That(x).M(\"old\");");
    }

    /// <summary>A call reached again with the value it was accepted with passes; with another value it is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_SameCallTwice(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"old\");"), ct);

        await AcceptAsync("new", path, 5, "\"old\"", ct);
        var again = await AcceptAsync("new\r\n", path, 5, "\"old\"", ct, options: SnapshotOptions.NormalizedLineEndings);
        var exception = await Assert.That(async () => await AcceptAsync("other", path, 5, "\"old\"", ct)).Throws<InvalidOperationException>();

        await Assert.That(again.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(exception!.Message).Contains("was reached with two different values in this run");
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("M(\"new\")");
    }

    /// <summary>Two evaluations of one call with one value that wait for the file at the same time: the first writes, the
    /// second finds the call reached with that value and passes without a write.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_SameCallWaitingTogether_WritesOnce(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct);
        using var hold = new SemaphoreSlim(0);
        var holder = ExclusiveFileGate.RunAsync(Path.GetFullPath(path), "source-", async () => { await hold.WaitAsync(ct); return 0; }, ct);

        var first = AcceptAsync("v", path, 5, null, ct);
        var second = AcceptAsync("v", path, 5, null, ct);
        hold.Release();
        await holder;
        var results = await Task.WhenAll(first, second);

        await Assert.That(results.All(r => r.Outcome is SnapshotMatchOutcome.Accepted)).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(x).M(\"v\");"));
    }

    /// <summary>Fifty calls in one file accepted at the same time are each rewritten once, at the right place.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_FiftyInParallel(CancellationToken ct)
    {
        var body = string.Join("\n        ", Enumerable.Range(0, 50).Select(_ => "Assert.That(x).M();"));
        var path = await SourceAsync(Method_(body), ct);

        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => AcceptAsync($"v{i}\nline", path, 5 + i, null, ct, member: null)));

        var text = await File.ReadAllTextAsync(path, ct);
        for (var i = 0; i < 50; i++)
            await Assert.That(text).Contains($"            v{i}\n            line\n");
        await Assert.That(text.Split("\"\"\"").Length).IsEqualTo(101);
        var order = Enumerable.Range(0, 50).Select(i => text.IndexOf($" v{i}\n", StringComparison.Ordinal)).ToList();
        await Assert.That(order).IsInOrder();
    }

    /// <summary>A rewrite that moved the lines below it moves them for the next rewrite too, whichever process makes it:
    /// a call two members down gets its value, and the call in between keeps its own.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_RewriteAbove_NextCallStillFound(CancellationToken ct)
    {
        const string text = "class C\n{\n    void T1() => Assert.That(x).M();\n\n    void T2() => Assert.That(y).M();\n\n    void T3() => Assert.That(z).M();\n}\n";
        var path = await SourceAsync(text, ct);

        await AcceptAsync("p\nq", path, 3, null, ct, member: "T1");
        await AcceptAsync("T3-VALUE", Elsewhere(path), 7, null, ct, member: "T3");

        var after = await File.ReadAllTextAsync(path, ct);
        await Assert.That(after).Contains("void T2() => Assert.That(y).M();");
        await Assert.That(after).Contains("void T3() => Assert.That(z).M(\"T3-VALUE\");");
    }

    /// <summary>When another process wrote its value into the first of two calls in a member, a different value for that
    /// call is refused as a third value, and the second call is not touched.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_OtherProcessWroteTheCall_SecondCallUntouched(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();\n        Assert.That(y).M();"), ct);

        await AcceptAsync("a", path, 5, null, ct);
        var exception = await Assert.That(async () => await AcceptAsync("b", Elsewhere(path), 5, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("the call holds \"a\" instead");
        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(x).M(\"a\");\n        Assert.That(y).M();"));
    }

    /// <summary>In accept mode a value that matches the compiled literal counts as the call's value: a second, different
    /// value is refused, in either order.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_MatchedThenDifferent_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\");"), ct);
        var site = Site(path, 5, "\"a\"", "a");

        var matched = await InlineSnapshotEvaluator.EvaluateAsync("a", site, SnapshotOptions.Default, acceptMode: true, ct);
        var exception = await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("b", site, SnapshotOptions.Default, acceptMode: true, ct))
            .Throws<InvalidOperationException>();
        var again = await InlineSnapshotEvaluator.EvaluateAsync("a", site, SnapshotOptions.Default, acceptMode: true, ct);

        await Assert.That(matched.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        await Assert.That(again.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        await Assert.That(exception!.Message).Contains("was reached with two different values in this run");
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("M(\"a\")");
    }

    /// <summary>The other order: a different value is written first, and the compiled value then is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_DifferentThenMatched_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\");"), ct);
        var site = Site(path, 5, "\"a\"", "a");

        await InlineSnapshotEvaluator.EvaluateAsync("b", site, SnapshotOptions.Default, acceptMode: true, ct);
        var exception = await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("a", site, SnapshotOptions.Default, acceptMode: true, ct))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("was reached with two different values in this run");
    }

    /// <summary>In accept mode a matching value is checked against the file: a call that another process gave a different
    /// value is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_MatchedButFileHoldsAnotherValue_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"x\");"), ct);

        var exception = await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("a", Site(path, 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("the call holds \"x\" instead");
    }

    /// <summary>In accept mode a matching value that cannot be checked (a constant, a file that is not C# or not found)
    /// passes as matched.</summary>
    /// <param name="expression">The expected expression.</param>
    /// <param name="path">The recorded path.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("Constant", "/no/such/File.cs")]
    [Arguments("\"a\"", "/no/such/File.txt")]
    [Arguments("\"a\"", "/_/no/such/File.cs")]
    public async Task Accept_MatchedThatCannotBeChecked_Matches(string expression, string path, CancellationToken ct)
    {
        var result = await InlineSnapshotEvaluator.EvaluateAsync("a", Site(path, 5, expression, "a"), SnapshotOptions.Default, acceptMode: true, ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>Calls whose literals differ only in case are different calls.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_LiteralsDifferingInCase_BothWritten(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"ok\"); Assert.That(y).M(\"OK\");"), ct);

        await AcceptAsync("same", path, 5, "\"ok\"", ct);
        await AcceptAsync("same", path, 5, "\"OK\"", ct);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(x).M(\"same\"); Assert.That(y).M(\"same\");"));
    }

    /// <summary>A second call on a line whose first call became a multi-line literal is still found.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_SecondCallAfterAMultiLineRewriteOnItsLine_Found(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\"); Assert.That(y).M(\"b\");"), ct);

        await AcceptAsync("x\ny", path, 5, "\"a\"", ct);
        await AcceptAsync("z", path, 5, "\"b\"", ct);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("\"\"\"); Assert.That(y).M(\"z\");");
    }

    /// <summary>A source file changed after the build, by anything other than accept mode in this run, is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_EditedAfterTheBuild_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);

        var exception = await Assert.That(async () => await AcceptAsync("a", path, 5, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("the source file changed since the build, other than by accept mode in this run");
    }

    /// <summary>A matching value is not checked against a file that cannot be trusted (edited after the build, or no
    /// build time): it passes, and only a write would be refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_MatchedInAnUntrustedFile_Matches(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\");"), ct);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);

        var edited = await InlineSnapshotEvaluator.EvaluateAsync("a", Site(path, 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct);
        var noBuildTime = await InlineSnapshotRewriter.AcceptAsync(Site(Elsewhere(path), 5, "\"a\"", "a"), "a", SnapshotOptions.Default, matched: true, AppContext.BaseDirectory, buildTimeUtc: null, ct);

        await Assert.That(edited.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        await Assert.That(noBuildTime.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>A journal of an earlier build, or one that does not describe the file as it is, is not used.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_JournalOfAnotherRunOrFile_NotUsed(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();\n        Assert.That(y).M();"), ct);
        await AcceptAsync("p\nq", path, 5, null, ct);

        // Lines as the next build sees them: the first call's literal is compiled in, the second call is on line 9.
        File.SetLastWriteTimeUtc(path, BeforeTheBuild);
        var site = Site(path, 9, null, null) with { FilePath = Elsewhere(path) };
        var rebuilt = await InlineSnapshotRewriter.AcceptAsync(site, "r", SnapshotOptions.Default, matched: false, AppContext.BaseDirectory, DateTime.UtcNow, ct);

        await Assert.That(rebuilt.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("Assert.That(y).M(\"r\");");
    }

    /// <summary>Without a build time accept mode cannot tell whether the file changed, and refuses.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_UnknownBuildTime_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct);

        var exception = await Assert.That(async () => await InlineSnapshotRewriter.AcceptAsync(Site(path, 5, null, null), "a", SnapshotOptions.Default, matched: false, AppContext.BaseDirectory, buildTimeUtc: null, ct))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("cannot tell when the tests were built");
    }

    /// <summary>The build time is the entry assembly's write time, else a native executable's; the dotnet host or no
    /// executable gives none.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task FindBuildTime_AssemblyThenExecutable(CancellationToken ct)
    {
        var path = await SourceAsync("x", ct);
        var folder = Path.GetDirectoryName(path)!;
        var assembly = Path.Combine(folder, "App.dll");
        await File.WriteAllTextAsync(assembly, "x", ct);
        var stamp = new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(assembly, stamp);
        File.SetLastWriteTimeUtc(path, stamp.AddDays(1));

        await Assert.That(InlineSnapshotRewriter.FindBuildTime("App", folder, null)).IsEqualTo(stamp);
        await Assert.That(InlineSnapshotRewriter.FindBuildTime("Other", folder, path)).IsEqualTo(stamp.AddDays(1));
        await Assert.That(InlineSnapshotRewriter.FindBuildTime("Other", folder, Path.Combine(folder, "dotnet.exe"))).IsNull();
        await Assert.That(InlineSnapshotRewriter.FindBuildTime("Other", folder, Path.Combine(folder, "missing"))).IsNull();
        await Assert.That(InlineSnapshotRewriter.FindBuildTime("Other", folder, null)).IsNull();
        await Assert.That(InlineSnapshotRewriter.BuildTimeUtc).IsNotNull();
    }

    /// <summary>A journal file round-trips; a missing, foreign or damaged one reads as none.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Journal_ReadAndWrite(CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(await SourceAsync("x", ct))!;
        var path = Path.Combine(folder, "a.journal");
        var journal = new InlineRewriteJournal(new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc), "ABC");
        journal.Shifts.Add((5, 3));
        journal.Shifts.Add((9, -2));
        await journal.WriteAsync(path, ct);

        var read = await InlineRewriteJournal.ReadAsync(path, ct);
        await Assert.That(read!.StartedUtc).IsEqualTo(journal.StartedUtc);
        await Assert.That(read.TextHash).IsEqualTo("ABC");
        await Assert.That(read.Shifts).IsEquivalentTo([(5, 3), (9, -2)]);

        await Assert.That(await InlineRewriteJournal.ReadAsync(Path.Combine(folder, "missing.journal"), ct)).IsNull();
        foreach (var damaged in new[]
        {
            "other\nstarted 1\nhash A\n",
            "SnapshotAssertions inline rewrite journal 1\nstarted x\nhash A\n",
            "SnapshotAssertions inline rewrite journal 1\nbegun 1\nhash A\n",
            "SnapshotAssertions inline rewrite journal 1\nstarted 1\nhash \n",
            "SnapshotAssertions inline rewrite journal 1\nstarted 1\n",
            "SnapshotAssertions inline rewrite journal 1\nstarted 1\nhash A\n5\n",
            "SnapshotAssertions inline rewrite journal 1\nstarted 1\nhash A\nx 1\n",
            "SnapshotAssertions inline rewrite journal 1\nstarted 1\nhash A\n5 y\n",
        })
        {
            await File.WriteAllTextAsync(path, damaged, ct);
            await Assert.That(await InlineRewriteJournal.ReadAsync(path, ct)).IsNull().Because(damaged);
        }
    }

    // ----- accept mode: refusals -----

    /// <summary>An expression that is not a literal is refused before the file is read.</summary>
    /// <param name="expression">The expected expression.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("ExpectedText")]
    [Arguments("$\"a{b}\"")]
    [Arguments("\"a\" + \"b\"")]
    public async Task Accept_NotALiteral_Refused(string expression, CancellationToken ct)
    {
        var exception = await Assert.That(async () => await AcceptAsync("a", "/no/such/File.cs", 5, expression, ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("its expected value is " + expression + ", not a string literal");
    }

    /// <summary>A file that is not C#, and a source file that is not found, are refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_NotCSharpOrMissing_Refused(CancellationToken ct)
    {
        var notCSharp = await Assert.That(async () => await AcceptAsync("a", "/no/such/File.txt", 5, null, ct)).Throws<InvalidOperationException>();
        var missing = await Assert.That(async () => await AcceptAsync("a", "/_/no/such/File.cs", 5, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(notCSharp!.Message).Contains("rewrites C# source files only");
        await Assert.That(missing!.Message).Contains("cannot find the source file '/_/no/such/File.cs' of the inline snapshot at line 5");
    }

    /// <summary>A source file the scanner cannot read is refused with the line of the problem.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_UnreadableSource_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();\n        var s = \"open;"), ct);

        var exception = await Assert.That(async () => await AcceptAsync("a", path, 5, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("cannot read the C# source of").And.Contains("at line 6");
    }

    /// <summary>A source file that is not valid UTF-8 is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_InvalidText_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct);
        await File.WriteAllBytesAsync(path, [.. Encoding.UTF8.GetBytes(Method_("Assert.That(x).M();")), 0xFF], ct);
        File.SetLastWriteTimeUtc(path, BeforeTheBuild);

        var exception = await Assert.That(async () => await AcceptAsync("a", path, 5, null, ct)).Throws<InvalidDataException>();

        await Assert.That(exception!.Message).Contains("accept mode cannot rewrite its inline snapshot");
    }

    /// <summary>Two calls on one line with the same expected value are refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_SameValueTwiceOnALine_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\"); Assert.That(y).M(\"a\");"), ct);

        var exception = await Assert.That(async () => await AcceptAsync("b", path, 5, "\"a\"", ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("2 calls on that line hold the same expected value. Put each call on its own line.");
    }

    /// <summary>A file edited since the build, where the member search does not find the call, is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_FileChanged_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("// one\n        Assert.That(x).M(\"old\");"), ct);

        var exception = await Assert.That(async () => await AcceptAsync("new", path, 5, "\"old\"", ct, member: "Other")).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("cannot find the call to M at").And.Contains("whose expected value is \"old\": the source file does not hold it where the build recorded it");
    }

    /// <summary>An expected expression shown in a refusal is cut to its first line and sixty characters.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_FileChanged_LongExpressionIsCut(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("// one"), ct);
        var multiLine = "\"\"\"\n            a\n            \"\"\"";
        var long_ = "\"" + new string('x', 70) + "\"";

        var first = await Assert.That(async () => await AcceptAsync("new", path, 5, multiLine, ct)).Throws<InvalidOperationException>();
        var second = await Assert.That(async () => await AcceptAsync("new", path, 5, long_, ct)).Throws<InvalidOperationException>();
        var third = await Assert.That(async () => await AcceptAsync("new", path, 5, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(first!.Message).Contains("whose expected value is \"\"\" ...:");
        await Assert.That(second!.Message).Contains("whose expected value is \"" + new string('x', 59) + "...:");
        await Assert.That(third!.Message).Contains("whose expected value is (none):");
    }

    /// <summary>A call that holds <see langword="null"/> where the build recorded a literal is not the call: the file
    /// changed.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_NullWhereALiteralWasRecorded_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(null);"), ct);

        var exception = await Assert.That(async () => await AcceptAsync("new", path, 5, "\"old\"", ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("does not hold it where the build recorded it");
    }

    /// <summary>A call on a last line without a line break gets line feeds in a multi-line literal.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_LastLineWithoutLineBreak_UsesLineFeeds(CancellationToken ct)
    {
        var path = await SourceAsync("Assert.That(x).M();", ct);

        await AcceptAsync("a\nb", path, 1, null, ct, member: null);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("Assert.That(x).M(\"\"\"\n    a\n    b\n    \"\"\");");
    }

    /// <summary>A call that holds a third value (another process wrote a different one) is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_ThirdValue_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"other\");"), ct);

        var exception = await Assert.That(async () => await AcceptAsync("new", path, 5, "\"old\"", ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("the call holds \"other\" instead, written by another test process")
            .And.Contains("per target framework or per [Arguments] row cannot be one inline snapshot");
    }

    /// <summary>A symbolic link is refused, as replacing it would turn it into a file. Skipped where the process may not
    /// create one.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_SymbolicLink_Refused(CancellationToken ct)
    {
        var target = await SourceAsync(Method_("Assert.That(x).M();"), ct);
        var link = Path.Combine(Path.GetDirectoryName(target)!, "Link.cs");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Skip.Test("This process may not create a symbolic link: " + failure.Message);
        }

        var exception = await Assert.That(async () => await AcceptAsync("a", link, 5, null, ct)).Throws<IOException>();
        var matched = await InlineSnapshotEvaluator.EvaluateAsync("a", Site(link, 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct);

        await Assert.That(exception!.Message).Contains("is a symbolic link");
        await Assert.That(matched.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>A read-only source file is refused after the retries, and stays as it was. Windows only, where a read-only
    /// file blocks the replacing move.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_ReadOnlyFile_Throws(CancellationToken ct)
    {
        Skip.Unless(OperatingSystem.IsWindows(), "A read-only file blocks a replace-move on Windows only.");
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct);
        File.SetAttributes(path, FileAttributes.ReadOnly);

        await Assert.That(async () => await AcceptAsync("a", path, 5, null, ct)).Throws<UnauthorizedAccessException>();

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(x).M();"));
    }

    // ----- helpers -----

    /// <summary>Wraps statements in a method <c>T</c> of a class, the first statement on line 5.</summary>
    /// <param name="statements">The statements, separated by a line feed and eight spaces.</param>
    /// <returns>The source.</returns>
    private static string Method_(string statements)
        => "class C\n{\n    void T()\n    {\n        " + statements + "\n    }\n}\n";

    /// <summary>Writes a source file in a new temporary folder.</summary>
    /// <param name="text">The source.</param>
    /// <param name="ct">The test's token.</param>
    /// <param name="encoding">The encoding, UTF-8 without a byte order mark by default.</param>
    /// <returns>The file's full path.</returns>
    private static async Task<string> SourceAsync(string text, CancellationToken ct, Encoding? encoding = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "inline-evaluator-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        TempDirectories.Add(directory);
        var path = Path.Combine(directory, "CallTests.cs");
        await File.WriteAllTextAsync(path, text, encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
        File.SetLastWriteTimeUtc(path, BeforeTheBuild);
        return path;
    }

    /// <summary>Runs accept mode for a call of <c>M</c>.</summary>
    /// <param name="actual">The value.</param>
    /// <param name="path">The source file.</param>
    /// <param name="line">The call's line.</param>
    /// <param name="expression">The expected expression, or <see langword="null"/> for none.</param>
    /// <param name="ct">The test's token.</param>
    /// <param name="member">The calling member.</param>
    /// <param name="options">The options; the defaults when <see langword="null"/>.</param>
    /// <returns>The result.</returns>
    private static Task<InlineSnapshotResult> AcceptAsync(
        string actual, string path, int line, string? expression, CancellationToken ct, string? member = "T", SnapshotOptions? options = null)
    {
        var site = Site(path, line, expression, expected: null) with { MemberName = member };
        return InlineSnapshotEvaluator.EvaluateAsync(actual, site, options ?? SnapshotOptions.Default, acceptMode: true, ct);
    }

    /// <summary>Returns another spelling of a source file's path, as a second test process would record a call: a
    /// different key for this process's per-call memory, the same file and lock.</summary>
    /// <param name="path">The path.</param>
    /// <returns>The path with a <c>.</c> folder.</returns>
    private static string Elsewhere(string path) => Path.Combine(Path.GetDirectoryName(path)!, ".", Path.GetFileName(path));

    /// <summary>Creates a site for a call of <c>M</c>.</summary>
    /// <param name="path">The source file.</param>
    /// <param name="line">The call's line.</param>
    /// <param name="expression">The expected expression.</param>
    /// <param name="expected">The expected value.</param>
    /// <returns>The site.</returns>
    private static InlineSnapshotSite Site(string path, int line, string? expression, string? expected)
        => new() { MethodName = Method, FilePath = path, LineNumber = line, MemberName = "T", Expected = expected, ExpectedExpression = expression };

    /// <summary>Returns a text with line feeds only.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text.</returns>
    private static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
}
