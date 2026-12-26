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

    /// <summary>A multi-line value without an expected value is listed indented and cut after twenty lines, without a
    /// scrubber suggestion: nothing differs yet, and a value that looks volatile can be what the test checks.</summary>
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
        await Assert.That(text).DoesNotContain("Suggestion").And.DoesNotContain("Scrubber");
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
            + "\n"
            + "Suggestion: 2 values that differ match a known volatile pattern.\n"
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

    /// <summary>A failure of a run whose source file changed after the build, as accept mode changes it, says to build
    /// first: the run has the expected value of the build.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Compare_SourceChangedAfterTheBuild_SaysToBuild(CancellationToken ct)
    {
        var path = await SourceAsync("class C\n{\n    void T() => M(\"old\");\n}\n", ct);
        var mismatch = Site(path, 3, "\"old\"", "old");
        var missing = Site(path, 3, null, null);
        const string Advice = "The source file changed after the build, as it does when accept mode writes a value into it, so this run compared with the text of the build. Build, and run the test again.\n";

        var before = await InlineSnapshotEvaluator.EvaluateAsync("new", mismatch, SnapshotOptions.Default, acceptMode: false, ct);
        await InlineSnapshotEvaluator.EvaluateAsync("new", mismatch, SnapshotOptions.Default, acceptMode: true, ct);
        var after = await InlineSnapshotEvaluator.EvaluateAsync("new", mismatch, SnapshotOptions.Default, acceptMode: false, ct);
        var withoutValue = await InlineSnapshotEvaluator.EvaluateAsync("new", missing, SnapshotOptions.Default, acceptMode: false, ct);

        await Assert.That(before.Describe()).Contains("To rewrite the inline snapshot").And.DoesNotContain("after the build");
        await Assert.That(after.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
        await Assert.That(Lf(after.Describe())).EndsWith("\n-old\n+new\n\n" + Advice);
        await Assert.That(Lf(withoutValue.Describe())).IsEqualTo("Inline snapshot has no expected value.\n  Call:   " + path + ":3\n  Actual: new\n\n" + Advice);
    }

    /// <summary>The message says nothing about the build when it is not known what the build compiled, or when the file cannot
    /// be read.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task ChangedSinceBuild_NotKnown_IsFalse(CancellationToken ct)
    {
        var path = await SourceAsync("class C;\n", ct);
        var withoutChecksum = path + ".other.cs";
        File.Copy(path, withoutChecksum);
        var otherAlgorithm = path + ".sha1.cs";
        File.Copy(path, otherAlgorithm);
        CompiledSourceChecksums.Register(otherAlgorithm, new RecordedChecksum(RecordedChecksumState.OtherAlgorithm, string.Empty));
        await File.WriteAllTextAsync(path, "class D;\n", ct);

        await Assert.That(await InlineSourceFile.ChangedSinceBuildAsync("/no/such/File.cs", AppContext.BaseDirectory, ct)).IsFalse();
        await Assert.That(await InlineSourceFile.ChangedSinceBuildAsync(withoutChecksum, AppContext.BaseDirectory, ct)).IsFalse();
        await Assert.That(await InlineSourceFile.ChangedSinceBuildAsync(otherAlgorithm, AppContext.BaseDirectory, ct)).IsFalse();
        await Assert.That(await InlineSourceFile.ChangedSinceBuildAsync(path, AppContext.BaseDirectory, ct)).IsTrue();
    }

    /// <summary>Other line endings alone are no change of the source file: a build and a test run can have checkouts with other
    /// Git settings.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("class C;\n// \u00e9\u2028\u0085\n", "class C;\r\n// \u00e9\u2028\u0085\r\n", false)]
    [Arguments("class C;\r\nclass D;\r\n", "class C;\nclass D;\n", false)]
    [Arguments("class C;\n", "class C;\r\n\r\n", true)]
    [Arguments("class C;\r\n", "class D;\n", true)]
    public async Task ChangedSinceBuild_OtherLineEndings(string compiled, string onDisk, bool expected, CancellationToken ct)
    {
        var path = await SourceAsync(compiled, ct);
        await File.WriteAllTextAsync(path, onDisk, ct);

        await Assert.That(await InlineSourceFile.ChangedSinceBuildAsync(path, AppContext.BaseDirectory, ct)).IsEqualTo(expected);
    }

    /// <summary>The same goes for a source file in UTF-16 or UTF-32, where a line ending is two or four times as long.</summary>
    /// <param name="encoding">The encoding, written with its byte order mark.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("utf-16")]
    [Arguments("utf-16BE")]
    [Arguments("utf-32")]
    [Arguments("utf-32BE")]
    public async Task ChangedSinceBuild_OtherLineEndingsInAWideEncoding(string encoding, CancellationToken ct)
    {
        // U+0D0A and U+0A0D hold the bytes of a CR and an LF without being one.
        const string Compiled = "class C;\n// \u0d0a\u0a0d \ud83d\ude00\n";
        var wide = Encoding.GetEncoding(encoding);
        var path = await SourceAsync(Compiled, ct, wide);

        await File.WriteAllTextAsync(path, Compiled.Replace("\n", "\r\n", StringComparison.Ordinal), wide, ct);
        await Assert.That(await InlineSourceFile.ChangedSinceBuildAsync(path, AppContext.BaseDirectory, ct)).IsFalse();

        await File.WriteAllTextAsync(path, Compiled + "\r\n", wide, ct);
        await Assert.That(await InlineSourceFile.ChangedSinceBuildAsync(path, AppContext.BaseDirectory, ct)).IsTrue();
    }

    /// <summary>A file that is too large to be the source is not read to its end, and leaves the message as it is.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task ChangedSinceBuild_LargerThanASourceFile_IsFalse(CancellationToken ct)
    {
        var path = await SourceAsync("class C;\n", ct);
        await using (var file = File.OpenWrite(path))
            file.SetLength(InlineSourceFile.MaxLength);
        await Assert.That(await InlineSourceFile.ChangedSinceBuildAsync(path, AppContext.BaseDirectory, ct)).IsTrue();

        await using (var file = File.OpenWrite(path))
            file.SetLength(InlineSourceFile.MaxLength + 1);
        await Assert.That(await InlineSourceFile.ChangedSinceBuildAsync(path, AppContext.BaseDirectory, ct)).IsFalse();
    }

    /// <summary>A file that another program holds for itself leaves the message as it is.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task ChangedSinceBuild_FileInUse_IsFalse(CancellationToken ct)
    {
        var path = await SourceAsync("class C;\n", ct);
        await File.WriteAllTextAsync(path, "class D;\n", ct);

        await using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.That(await InlineSourceFile.ChangedSinceBuildAsync(path, AppContext.BaseDirectory, ct)).IsFalse();
    }

    /// <summary>A test that is canceled while it reads the file ends as canceled.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task ChangedSinceBuild_Canceled_Throws(CancellationToken ct)
    {
        var path = await SourceAsync("class C;\n", ct);

        await Assert.That(async () => await InlineSourceFile.ChangedSinceBuildAsync(path, AppContext.BaseDirectory, new CancellationToken(canceled: true)))
            .Throws<OperationCanceledException>();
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

    /// <summary>The compiler records the line of a call's opening parenthesis: a call split between its name and the
    /// parenthesis is found on the parenthesis's line, and another call on that line is told apart from it.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_CallSplitBeforeItsParenthesis(CancellationToken ct)
    {
        var split = await SourceAsync(Method_("Assert.That(x).M\n            ();"), ct);
        var two = await SourceAsync(Method_("Assert.That(x).M\n            (); Assert.That(y).M();"), ct);

        var result = await AcceptAsync("v", split, 6, null, ct);
        var exception = await Assert.That(async () => await AcceptAsync("v", two, 6, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(split, ct)).IsEqualTo(Method_("Assert.That(x).M\n            (\"v\");"));
        await Assert.That(exception!.Message).Contains("2 calls on that line hold the same expected value");
    }

    /// <summary>The parenthesis of a call is the first character after its name that is not white space, a line end or
    /// part of a comment; a parenthesis in a comment does not count, and anything else means the name is not called.</summary>
    /// <param name="text">The text after the name.</param>
    /// <param name="expected">The line of the parenthesis, counted from 1, or -1.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("(", 1)]
    [Arguments("  \n  (", 2)]
    [Arguments("\r\n(", 2)]
    [Arguments(" /* ( */\n(", 2)]
    [Arguments(" /* a\nb */ (", 2)]
    [Arguments(" // (\n (", 2)]
    [Arguments("//\n(", 2)]
    [Arguments("\uFEFF\n(", 2)]
    [Arguments("\u001A(", 1)]
    [Arguments(" x(", -1)]
    [Arguments(" /* never closed (", -1)]
    [Arguments(" / (", -1)]
    [Arguments("", -1)]
    public async Task ParenthesisLine_SkipsWhiteSpaceAndComments(string text, int expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Assert.That(InlineSnapshotRewriter.ParenthesisLine(text, 0, 1)).IsEqualTo(expected);
    }

    /// <summary>The lines of a multi-line literal get the line break that ends the call's line when it is a carriage
    /// return and line feed, a line feed or a carriage return; on the last line, or a line that ends with another line
    /// terminator, the file's first such break; a line feed in a file without one.</summary>
    /// <param name="text">The source.</param>
    /// <param name="position">The call's position.</param>
    /// <param name="expected">The line break.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("a\r\nb", 0, "\r\n")]
    [Arguments("a\nb", 0, "\n")]
    [Arguments("a\rb", 0, "\r")]
    [Arguments("x\r\nlast", 3, "\r\n")]
    [Arguments("x\u2028y\r\nz", 0, "\r\n")]
    [Arguments("x\u0085y", 0, "\n")]
    [Arguments("only", 0, "\n")]
    public async Task LineBreakOf_OnlyCarriageReturnOrLineFeed(string text, int position, string expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Assert.That(InlineSnapshotRewriter.LineBreakOf(text, position)).IsEqualTo(expected);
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

    /// <summary>A call that already holds the value (another process of the build wrote it) passes without a write.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_AlreadyUpToDate_NoWrite(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"old\");"), ct);
        await AcceptAsync("new", path, 5, "\"old\"", ct);
        var written = File.GetLastWriteTimeUtc(path);

        var result = await AcceptAsync("new", Elsewhere(path), 5, "\"old\"", ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(File.GetLastWriteTimeUtc(path)).IsEqualTo(written);
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("M(\"new\")");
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

        await Assert.That(exception!.Message).Contains("is in a form accept mode cannot read");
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
        await Assert.That(exception!.Message).Contains("was reached with two different values in this test process");
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("M(\"new\")");
    }

    /// <summary>Under a Forbidden trailing newline, a call reached twice with the same value that ends with a newline is
    /// still one value: the second evaluation passes instead of reporting two values.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_SameCallTwice_ForbiddenTrailingNewline(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"old\");"), ct);
        var options = SnapshotOptions.Default with { TrailingNewline = SnapshotTrailingNewline.Forbidden };

        await AcceptAsync("new\n", path, 5, "\"old\"", ct, options: options);
        var again = await AcceptAsync("new\n", path, 5, "\"old\"", ct, options: options);
        var exception = await Assert.That(async () => await AcceptAsync("new", path, 5, "\"old\"", ct, options: options)).Throws<InvalidOperationException>();

        await Assert.That(again.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(exception!.Message).Contains("was reached with two different values in this test process");
    }

    /// <summary>Two evaluations of one call with one value that wait for the file at the same time: the first writes, the
    /// second finds the call reached with that value and passes without a write.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_SameCallWaitingTogether_WritesOnce(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct);
        using var hold = new SemaphoreSlim(0);
        var holder = ExclusiveFileGate.RunAsync(Path.GetFullPath(path), async _ => { await hold.WaitAsync(ct); return 0; }, ct);

        var first = AcceptAsync("v", path, 5, null, ct);
        var second = AcceptAsync("v", path, 5, null, ct);
        hold.Release();
        await holder;
        var results = await Task.WhenAll(first, second);

        await Assert.That(results.All(r => r.Outcome is SnapshotMatchOutcome.Accepted)).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(x).M(\"v\");"));
    }

    /// <summary>A linked folder that leads elsewhere by the time an evaluation has the lock: the file the lock is for is
    /// rewritten, and the one the link leads to now is left alone.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_LinkRedirectedMeanwhile_WritesTheLockedFile(CancellationToken ct)
    {
        var source = Method_("Assert.That(x).M(\"old\");");
        var locked = await SourceAsync(source, ct);
        var other = await SourceAsync(source, ct);
        var link = Path.GetDirectoryName(locked) + "-link";
        await LockKeyTests.LinkFolderAsync(link, Path.GetDirectoryName(locked)!, ct);
        try
        {
            var path = Path.Combine(link, "CallTests.cs");
            CompiledSourceChecksums.Register(path, CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(path, ct)));
            using var hold = new SemaphoreSlim(0);
            var holder = ExclusiveFileGate.RunAsync(locked, async _ => { await hold.WaitAsync(ct); return 0; }, ct);
            var accept = AcceptAsync("new", path, 5, "\"old\"", ct);

            Directory.Delete(link);
            await LockKeyTests.LinkFolderAsync(link, Path.GetDirectoryName(other)!, ct);
            hold.Release();
            await holder;

            await Assert.That((await accept).Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
            await Assert.That(await File.ReadAllTextAsync(locked, ct)).Contains("M(\"new\")");
            await Assert.That(await File.ReadAllTextAsync(other, ct)).IsEqualTo(source);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    /// <summary>The inline writer takes the lock file of the document-block writer, so a process that holds it to write a
    /// document block into the same file holds back an inline rewrite until it lets go, and neither write is lost.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_WaitsForTheDocumentBlockLock(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"old\");"), ct);
        var lockPath = await DocumentBlockEvaluator.LockFilePathAsync(Path.GetFullPath(path), ct);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        Task<InlineSnapshotResult> accept;
        using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            accept = AcceptAsync("new", path, 5, "\"old\"", ct);
            await Task.Delay(300, ct);

            await Assert.That(accept.IsCompleted).IsFalse();
            await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("M(\"old\")");
        }

        await Assert.That((await accept).Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("M(\"new\")");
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
        await Assert.That(exception!.Message).Contains("was reached with two different values in this test process");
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

        await Assert.That(exception!.Message).Contains("was reached with two different values in this test process");
    }

    /// <summary>In accept mode a matching value is checked against the file: a call that another process of the build gave
    /// a different value is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_MatchedButFileHoldsAnotherValue_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\");"), ct);
        await InlineSnapshotEvaluator.EvaluateAsync("x", Site(path, 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct);

        var exception = await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("a", Site(Elsewhere(path), 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct))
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

    /// <summary>A source file that is not the text the build compiled (edited after the build) is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_EditedAfterTheBuild_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct);
        await File.AppendAllTextAsync(path, "// edited\n", ct);

        var exception = await Assert.That(async () => await AcceptAsync("a", path, 5, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("the source file is not the text this build compiled");
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("Assert.That(x).M();");
    }

    /// <summary>Without a checksum from the build (no PDB records the file) accept mode cannot tell whether the file is
    /// the compiled text, and refuses.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_NoCompiledChecksum_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();"), ct, compiled: false);

        var exception = await Assert.That(async () => await AcceptAsync("a", path, 5, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("the test assembly has no portable PDB, or no PDB in its folder records a checksum for the source file");
    }

    /// <summary>A matching value is not checked where it cannot be: a file that is not the compiled text, one without a
    /// checksum, one that is not valid text, one the scanner cannot read, or two calls on a line with the same text. It
    /// passes; only a write would be refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_MatchedThatCannotBeCheckedInTheFile_Matches(CancellationToken ct)
    {
        var edited = await SourceAsync(Method_("Assert.That(x).M(\"a\");"), ct);
        await File.AppendAllTextAsync(edited, "// edited\n", ct);
        var unknown = await SourceAsync(Method_("Assert.That(x).M(\"a\");"), ct, compiled: false);
        var invalid = await SourceAsync(Method_("Assert.That(x).M(\"a\");"), ct);
        await File.WriteAllBytesAsync(invalid, [.. Encoding.UTF8.GetBytes(Method_("Assert.That(x).M(\"a\");")), 0xFF], ct);
        CompiledSourceChecksums.Register(invalid, CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(invalid, ct)));
        var unreadable = await SourceAsync(Method_("Assert.That(x).M(\"a\");\n#if NEVER\n        var s = \"open;\n#endif"), ct);
        var twice = await SourceAsync(Method_("Assert.That(x).M(\"a\"); Assert.That(y).M(\"a\");"), ct);

        foreach (var path in new[] { edited, unknown, invalid, unreadable, twice })
        {
            var result = await InlineSnapshotEvaluator.EvaluateAsync("a", Site(path, 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct);
            await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched).Because(path);
        }
    }

    /// <summary>Two builds of one file (the target frameworks built before and after an edit): the process whose build
    /// compiled the file as it is rewrites it, and the other, whose lines refer to the older text, refuses rather than
    /// writing into the wrong call.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_TwoBuildsOfOneFile_OlderBuildRefuses(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(a).M();\n        Assert.That(b).M();"), ct);
        var edited = Method_("// inserted\n        Assert.That(a).M();\n        Assert.That(b).M();");
        await File.WriteAllTextAsync(path, edited, ct);
        var newer = Elsewhere(path);
        CompiledSourceChecksums.Register(newer, CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(path, ct)));

        await AcceptAsync("A-VALUE", newer, 6, null, ct);
        var exception = await Assert.That(async () => await AcceptAsync("B-VALUE", path, 6, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("the source file is not the text this build compiled");
        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("// inserted\n        Assert.That(a).M(\"A-VALUE\");\n        Assert.That(b).M();"));
    }

    /// <summary>A limitation, pinned: when the process whose value matches the literal runs first, a second process with a
    /// different value still writes it (a matching value is checked, not recorded). The next run without accept mode
    /// fails for the first one. The other order is refused (<see cref="Accept_MatchedButFileHoldsAnotherValue_Refused"/>).</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_MatchedInOneProcessThenWrittenInAnother_Writes(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\");"), ct);

        var passed = await InlineSnapshotEvaluator.EvaluateAsync("a", Site(path, 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct);
        var written = await InlineSnapshotEvaluator.EvaluateAsync("b", Site(Elsewhere(path), 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct);

        await Assert.That(passed.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        await Assert.That(written.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("M(\"b\")");
    }

    /// <summary>A matching value passes when the copy of the compiled text is damaged (not even valid text): the file
    /// cannot be checked, so it is not.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_MatchedWithADamagedCompiledCopy_Matches(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\");\n        Assert.That(y).M(\"b\");"), ct);
        await AcceptAsync("c", path, 6, "\"b\"", ct);
        await File.WriteAllBytesAsync(await JournalBaseAsync(path, ct), [0xFF, 0xFE, 0xFF], ct);

        var result = await InlineSnapshotEvaluator.EvaluateAsync("a", Site(Elsewhere(path), 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
    }

    /// <summary>Two test methods on one line, each with an empty call: each call is written with its value, the same
    /// value or not, in one process.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_TwoMembersOnOneLine_BothWritten(CancellationToken ct)
    {
        const string text = "class C\n{\n    void A() => Assert.That(x).M(); void B() => Assert.That(y).M();\n    void D() => Assert.That(x).M(); void E() => Assert.That(y).M();\n}\n";
        var path = await SourceAsync(text, ct);

        await AcceptAsync("same", path, 3, null, ct, member: "A");
        await AcceptAsync("same", path, 3, null, ct, member: "B");
        await AcceptAsync("one", path, 4, null, ct, member: "D");
        await AcceptAsync("two", path, 4, null, ct, member: "E");

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("class C\n{\n    void A() => Assert.That(x).M(\"same\"); void B() => Assert.That(y).M(\"same\");\n    void D() => Assert.That(x).M(\"one\"); void E() => Assert.That(y).M(\"two\");\n}\n");
    }

    /// <summary>A call in a property is found even when another class has a method with the property's name.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_PropertyNamedLikeAMethodElsewhere_Found(CancellationToken ct)
    {
        const string text = "class C\n{\n    Task P => Assert.That(x).M();\n}\nclass D\n{\n    void P() { }\n}\n";
        var path = await SourceAsync(text, ct);

        await AcceptAsync("p", path, 3, null, ct, member: "P");

        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("Task P => Assert.That(x).M(\"p\");");
    }

    /// <summary>Two calls in one member on one line with the same expected text get the refusal that they cannot be told
    /// apart, whichever runs first, also when the first has a matching value.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_IdenticalCallsOnALine_SameRefusalInEitherOrder(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\"); Assert.That(y).M(\"a\");"), ct);

        var matched = await InlineSnapshotEvaluator.EvaluateAsync("a", Site(path, 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct);
        var exception = await Assert.That(async () => await InlineSnapshotEvaluator.EvaluateAsync("b", Site(path, 5, "\"a\"", "a"), SnapshotOptions.Default, acceptMode: true, ct))
            .Throws<InvalidOperationException>();

        await Assert.That(matched.Outcome).IsEqualTo(SnapshotMatchOutcome.Matched);
        await Assert.That(exception!.Message).Contains("2 calls on that line hold the same expected value");
    }

    /// <summary>A call in an interpolation hole, which the scanner does not look into, is not left out: the method's name
    /// inside an interpolated string on the recorded line refuses, also in a hole that goes on to that line, and the file
    /// stays as it was.</summary>
    /// <param name="statements">The statements, from line 5.</param>
    /// <param name="line">The recorded line.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("var s = $\"{Check(Assert.That(x).M(\"a\"))}\"; Assert.That(y).M(\"a\");", 5)]
    [Arguments("var s = $\"{Check(\n            Assert.That(x).M(\"a\"))}\"; Assert.That(y).M(\"a\");", 6)]
    [Arguments("var s = $\"{Check(\r\n            Assert.That(x).M(\"a\"))}\"; Assert.That(y).M(\"a\");", 6)]
    [Arguments("var s = $\"{Check(\r            Assert.That(x).M(\"a\"))}\"; Assert.That(y).M(\"a\");", 6)]
    [Arguments("var s = $\"{Check(\u2028            Assert.That(x).M(\"a\"))}\"; Assert.That(y).M(\"a\");", 6)]
    [Arguments("var s = $\"{Check(Assert.That(x).\\u004D(\"a\"))}\"; Assert.That(y).M(\"a\");", 5)]
    [Arguments("var s = $\"{Check(Assert.That(x).M\u200B(\"a\"))}\"; Assert.That(y).M(\"a\");", 5)]
    [Arguments("var s = $\"{Check(Assert.That(x).M\n            (\"a\"))}\"; Assert.That(y).M(\"a\");", 6)]
    [Arguments("var s = $\"{Check(Assert.That(x).M /* ( */\n            (\"a\"))}\"; Assert.That(y).M(\"a\");", 6)]
    [Arguments("var s = $\"{Check(Assert.That(x).M // (\n            (\"a\"))}\"; Assert.That(y).M(\"a\");", 6)]
    public async Task Accept_CallInAnInterpolationHole_Refused(string statements, int line, CancellationToken ct)
    {
        var path = await SourceAsync(Method_(statements), ct);
        var before = await File.ReadAllTextAsync(path, ct);

        var exception = await Assert.That(async () => await AcceptAsync("b", path, line, "\"a\"", ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("an interpolated string on that line holds M, and accept mode does not look into an interpolation hole");
        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(before);
    }

    /// <summary>The method's name in an interpolated string on another line does not stand in the way, also in a string
    /// that goes on to the recorded line: the call on the recorded line is rewritten.</summary>
    /// <param name="statements">The statements, from line 5.</param>
    /// <param name="line">The recorded line.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("var s = $\"{Check(Assert.That(x).M(\"a\"))}\";\n        Assert.That(y).M(\"a\");", 6)]
    [Arguments("var s = $\"\"\"\n        {Check(Assert.That(x).M(\"a\"))}\n        \"\"\"; Assert.That(y).M(\"a\");", 7)]
    public async Task Accept_InterpolationHoleOnAnotherLine_Rewrites(string statements, int line, CancellationToken ct)
    {
        var path = await SourceAsync(Method_(statements), ct);

        var result = await AcceptAsync("b", path, line, "\"a\"", ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("Assert.That(y).M(\"b\");");
    }

    /// <summary>A <c>#line</c> directive with a number or a span renumbers the lines the compiler records, so accept mode
    /// refuses in such a file; <c>#line default</c> and <c>#line hidden</c> renumber nothing.</summary>
    /// <param name="directive">The directive.</param>
    /// <param name="refused">Whether accept mode refuses.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("#line 5", true)]
    [Arguments("  #  line (1, 1) - (1, 30) \"Other.cs\"", true)]
    [Arguments("#line\u00A05", true)]
    [Arguments("#line default", false)]
    [Arguments("#line hidden", false)]
    public async Task Accept_LineDirective(string directive, bool refused, CancellationToken ct)
    {
        var path = await SourceAsync(directive + "\n" + Method_("Assert.That(x).M(\"a\");"), ct);

        if (refused)
        {
            var exception = await Assert.That(async () => await AcceptAsync("b", path, 6, "\"a\"", ct)).Throws<InvalidOperationException>();
            await Assert.That(exception!.Message).Contains("the file has a #line directive that renumbers its lines");
        }
        else
        {
            await Assert.That((await AcceptAsync("b", path, 6, "\"a\"", ct)).Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        }
    }

    /// <summary>A <c>#line</c> line inside a string literal or a comment is not a directive (an inline snapshot of
    /// generated code holds such lines): accept mode rewrites.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_LineDirectiveInALiteralOrComment_Rewrites(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("var g = \"\"\"\n        #line 1 \"x.razor\"\n        \"\"\";\n        /*\n        #line 2\n        */\n        Assert.That(x).M(\"a\");"), ct);

        await Assert.That((await AcceptAsync("b", path, 11, "\"a\"", ct)).Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("Assert.That(x).M(\"b\");");
    }

    /// <summary>A call whose method name the compiler reads as the method's (a Unicode escape, or a format character it
    /// drops), or with a byte order mark or end-of-file character before its parenthesis (white space to the compiler),
    /// is a call like the others: next to a plain call with the same expected value on its line, accept mode
    /// refuses as for two such calls instead of rewriting the plain one.</summary>
    /// <param name="name">The method's name as written.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("\\u004D")]
    [Arguments("M\\u00AD")]
    [Arguments("M\u200B")]
    [Arguments("M \uFEFF")]
    [Arguments("M\u001A")]
    public async Task Accept_EscapedNameNextToAPlainCall_Refused(string name, CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x)." + name + "(\"a\"); Assert.That(y).M(\"a\");"), ct);
        var before = await File.ReadAllTextAsync(path, ct);

        var exception = await Assert.That(async () => await AcceptAsync("b", path, 5, "\"a\"", ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("2 calls on that line hold the same expected value");
        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(before);
    }

    /// <summary>Two identical calls on a line in a property, whose member has no body to tell them apart by, are
    /// refused as calls that cannot be told apart.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_IdenticalCallsOnALineOfAProperty_Refused(CancellationToken ct)
    {
        var path = await SourceAsync("class C\n{\n    object P => (Assert.That(x).M(\"a\"), Assert.That(y).M(\"a\"));\n}\n", ct);

        var exception = await Assert.That(async () => await AcceptAsync("b", path, 3, "\"a\"", ct, member: "P")).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("2 calls on that line hold the same expected value");
    }

    /// <summary>Calls of two methods with the same recorded line and expected text are different calls: each is
    /// rewritten, and neither counts as the other reached with a second value.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_TwoMethodsOnOneLine_KeptApart(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"a\"); Assert.That(y).N(\"a\");"), ct);

        await AcceptAsync("b", path, 5, "\"a\"", ct);
        var other = await InlineSnapshotEvaluator.EvaluateAsync("c", Site(path, 5, "\"a\"", expected: null) with { MethodName = "N" }, SnapshotOptions.Default, acceptMode: true, ct);

        await Assert.That(other.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(x).M(\"b\"); Assert.That(y).N(\"c\");"));
    }

    /// <summary>After a rebuild of the rewritten file, a journal of the earlier build is not used: the next rewrite works
    /// on the lines of the new build.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_AfterARebuild_EarlierJournalNotUsed(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();\n        Assert.That(y).M();"), ct);
        await AcceptAsync("p\nq", path, 5, null, ct);
        var rebuilt = Elsewhere(path);
        CompiledSourceChecksums.Register(rebuilt, CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(path, ct)));

        var result = await AcceptAsync("r", rebuilt, 9, null, ct);

        await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("Assert.That(y).M(\"r\");");
    }

    /// <summary>The checksums of the loaded assemblies include this file, from this test assembly's own PDB, under the path
    /// the compiler recorded (mapped to <c>/_/</c> in a CI build), with the SHA-256 of its bytes on disk.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_ReadTheLoadedAssemblies(CancellationToken ct)
    {
        var thisFile = ThisFile();
        var onDisk = SourcePathResolver.Resolve(thisFile, AppContext.BaseDirectory)!;
        var loaded = CompiledSourceChecksums.LoadedAssemblies(AppDomain.CurrentDomain.GetAssemblies(), AppContext.BaseDirectory);
        var checksums = await CompiledSourceChecksums.LoadAsync(testAssembly: null, loaded);

        await Assert.That(checksums[thisFile]).IsEqualTo(new RecordedChecksum(RecordedChecksumState.Sha256, CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(onDisk, ct))));
        await Assert.That(await CompiledSourceChecksums.FindAsync(thisFile, ct)).IsEqualTo(checksums[thisFile]);
        await Assert.That(await CompiledSourceChecksums.FindAsync("/no/such/File.cs", ct)).IsNull();
        await Assert.That(loaded.Select(file => Path.GetFileName(file.Path))).Contains("SnapshotAssertions.Tests.dll");
    }

    /// <summary>The running test assembly vouches for the files it compiled, alone; it is found by its name in the test
    /// binary's folder, with the module version ID of the loaded assembly, and an assembly loaded from elsewhere has no
    /// file there.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_TestAssemblyVouches(CancellationToken ct)
    {
        var thisFile = ThisFile();
        var onDisk = SourcePathResolver.Resolve(thisFile, AppContext.BaseDirectory)!;
        var testAssembly = typeof(InlineSnapshotEvaluatorTests).Assembly;
        var file = CompiledSourceChecksums.FileOf(testAssembly, AppContext.BaseDirectory);

        var checksums = await CompiledSourceChecksums.LoadAsync(file, []);

        await Assert.That(file).IsEqualTo(new CompiledSourceChecksums.AssemblyFile(Path.Combine(AppContext.BaseDirectory, "SnapshotAssertions.Tests.dll"), testAssembly.ManifestModule.ModuleVersionId));
        await Assert.That(checksums[thisFile]).IsEqualTo(new RecordedChecksum(RecordedChecksumState.Sha256, CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(onDisk, ct))));
        await Assert.That(CompiledSourceChecksums.FileOf(typeof(object).Assembly, AppContext.BaseDirectory)).IsNull();
    }

    /// <summary>An assembly is read with the PDB file next to it that its build wrote, and with the PDB embedded in it;
    /// a copy of the loaded assembly with another module version ID is not the loaded one and records nothing.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_PdbFileOrEmbedded(CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(await SourceAsync("x", ct))!;
        var library = CopyAssembly(typeof(InlineSnapshotEvaluator).Assembly, folder, withPdbFile: true);
        var tests = CopyAssembly(typeof(InlineSnapshotEvaluatorTests).Assembly, folder, withPdbFile: false);

        var fromFile = await CompiledSourceChecksums.LoadAsync(testAssembly: null, [library]);
        var fromEmbedded = await CompiledSourceChecksums.LoadAsync(testAssembly: null, [tests]);
        var otherBuild = await CompiledSourceChecksums.LoadAsync(testAssembly: null, [library with { ModuleVersionId = Guid.NewGuid() }]);

        await Assert.That(fromFile.Keys.Any(path => path.EndsWith("InlineSnapshotEvaluator.cs", StringComparison.Ordinal))).IsTrue();
        await Assert.That(fromEmbedded).ContainsKey(ThisFile());
        await Assert.That(otherBuild).IsEmpty();
    }

    /// <summary>A PDB file next to an assembly that belongs to another build (another PDB ID), or cannot be read, does not
    /// speak for the assembly: the embedded PDB does, and without one nothing does.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_PdbOfAnotherBuild_PassedOver(CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(await SourceAsync("x", ct))!;
        var library = CopyAssembly(typeof(InlineSnapshotEvaluator).Assembly, folder, withPdbFile: false);
        var libraryPdb = Path.ChangeExtension(typeof(InlineSnapshotEvaluator).Assembly.Location, ".pdb");
        var stalePdb = await WithAnotherIdAsync(libraryPdb, ct);
        await File.WriteAllBytesAsync(Path.ChangeExtension(library.Path, ".pdb"), stalePdb, ct);
        var embeddedFolder = Directory.CreateDirectory(Path.Combine(folder, "embedded")).FullName;
        var tests = CopyAssembly(typeof(InlineSnapshotEvaluatorTests).Assembly, embeddedFolder, withPdbFile: false);
        var damagedFolder = Directory.CreateDirectory(Path.Combine(folder, "damaged")).FullName;
        var damaged = CopyAssembly(typeof(InlineSnapshotEvaluatorTests).Assembly, damagedFolder, withPdbFile: false);

        await File.WriteAllBytesAsync(Path.ChangeExtension(tests.Path, ".pdb"), stalePdb, ct);
        await File.WriteAllTextAsync(Path.ChangeExtension(damaged.Path, ".pdb"), "not a portable PDB", ct);

        await Assert.That(await CompiledSourceChecksums.LoadAsync(testAssembly: null, [library])).IsEmpty();
        var stale = await CompiledSourceChecksums.LoadAsync(testAssembly: null, [tests]);
        await Assert.That(stale).ContainsKey(ThisFile());
        await Assert.That(stale.Keys.Any(path => path.EndsWith("InlineSnapshotEvaluator.cs", StringComparison.Ordinal))).IsFalse();
        await Assert.That(await CompiledSourceChecksums.LoadAsync(testAssembly: null, [damaged])).ContainsKey(ThisFile());
    }

    /// <summary>A test assembly without a readable portable PDB vouches for nothing, so another assembly that records the
    /// same file does not stand in for it; without a test assembly the other assemblies are read.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_TestAssemblyWithoutPdb_VouchesForNothing(CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(await SourceAsync("x", ct))!;
        var testAssembly = CopyAssembly(typeof(InlineSnapshotEvaluator).Assembly, folder, withPdbFile: false);
        var neighbor = CopyAssembly(typeof(InlineSnapshotEvaluatorTests).Assembly, folder, withPdbFile: false);

        var vouched = await CompiledSourceChecksums.LoadAsync(testAssembly, [neighbor]);
        var othersOnly = await CompiledSourceChecksums.LoadAsync(testAssembly: null, [testAssembly, neighbor]);

        await Assert.That(vouched).IsEmpty();
        await Assert.That(othersOnly).ContainsKey(ThisFile());
    }

    /// <summary>A file that is not an assembly records nothing, and neither does an assembly without a PDB.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_SkipOtherFiles(CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(await SourceAsync("x", ct))!;
        var broken = Path.Combine(folder, "Broken.dll");
        await File.WriteAllTextAsync(broken, "not an assembly", ct);
        var noPdb = CopyAssembly(typeof(InlineSnapshotEvaluator).Assembly, folder, withPdbFile: false);

        var checksums = await CompiledSourceChecksums.LoadAsync(testAssembly: null, [new CompiledSourceChecksums.AssemblyFile(broken, Guid.Empty), noPdb]);

        await Assert.That(checksums).IsEmpty();
    }

    /// <summary>A PDB is opened only in its assembly's folder: a path outside it (the path its build recorded) and a file
    /// that cannot be opened give none, so that the embedded PDB is read instead; an assembly without a file (generated, or
    /// without a name) has none.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_OnlyTheFolderOfTheAssembly(CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(await SourceAsync("x", ct))!;
        var pdb = Path.Combine(folder, "Own.pdb");
        await File.WriteAllTextAsync(pdb, "pdb", ct);

        using (var opened = CompiledSourceChecksums.OpenInFolder(pdb, folder))
            await Assert.That(opened).IsNotNull();
        using (var outside = CompiledSourceChecksums.OpenInFolder(pdb, Path.GetDirectoryName(folder)))
            await Assert.That(outside).IsNull();
        using (var absent = CompiledSourceChecksums.OpenInFolder(Path.Combine(folder, "Absent.pdb"), folder))
            await Assert.That(absent).IsNull();
        using (var notAFile = CompiledSourceChecksums.OpenInFolder(Directory.CreateDirectory(Path.Combine(folder, "Folder.pdb")).FullName, folder))
            await Assert.That(notAFile).IsNull();
        await Assert.That(CompiledSourceChecksums.FileOf(new StandInAssembly(isDynamic: true, "Generated"), folder)).IsNull();
        await Assert.That(CompiledSourceChecksums.FileOf(new StandInAssembly(isDynamic: false, null), folder)).IsNull();
        await Assert.That(CompiledSourceChecksums.LoadedAssemblies([new StandInAssembly(isDynamic: true, "Generated")], folder)).IsEmpty();
    }

    /// <summary>A test assembly whose file is not in the test binary's folder (a single-file host) vouches for nothing, so
    /// another assembly cannot stand in for it; a process without a test assembly reads the others.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_TestAssemblyWithoutItsFile_VouchesForNothing(CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(await SourceAsync("x", ct))!;
        var neighbor = CopyAssembly(typeof(InlineSnapshotEvaluatorTests).Assembly, folder, withPdbFile: false);

        var withoutFile = await CompiledSourceChecksums.LoadForAsync(new StandInAssembly(isDynamic: false, "SingleFileHost"), folder, [neighbor]);
        var withoutEntry = await CompiledSourceChecksums.LoadForAsync(entry: null, folder, [neighbor]);

        await Assert.That(withoutFile).IsEmpty();
        await Assert.That(withoutEntry).ContainsKey(ThisFile());
    }

    /// <summary>An assembly loaded since that is not from the test binary's folder (here a generated one) changes nothing:
    /// the checksums read before are still those of the build.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_AssemblyFromElsewhere_ChangesNothing(CancellationToken ct)
    {
        var before = await CompiledSourceChecksums.FindAsync(ThisFile(), ct);
        System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new System.Reflection.AssemblyName("Generated-" + Guid.NewGuid().ToString("N")), System.Reflection.Emit.AssemblyBuilderAccess.Run);

        var after = await CompiledSourceChecksums.FindAsync(ThisFile(), ct);
        var again = await CompiledSourceChecksums.FindAsync(ThisFile(), ct);

        await Assert.That(before).IsNotNull();
        await Assert.That(after).IsEqualTo(before);
        await Assert.That(again).IsEqualTo(before);
    }

    /// <summary>The checksums are read again when an assembly was loaded since: those read cover only the assemblies they
    /// were read from.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_ReadAgainForANewAssembly(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var first = new CompiledSourceChecksums.AssemblyFile("a.dll", Guid.NewGuid());
        var second = new CompiledSourceChecksums.AssemblyFile("b.dll", Guid.NewGuid());
        var loaded = new CompiledSourceChecksums.Loaded(new System.Collections.Generic.Dictionary<string, RecordedChecksum>(StringComparer.Ordinal), [first], LoadedCount: 1);

        await Assert.That(loaded.Covers([first])).IsTrue();
        await Assert.That(loaded.Covers([])).IsTrue();
        await Assert.That(loaded.Covers([first, second])).IsFalse();
        await Assert.That(loaded.Covers([first with { ModuleVersionId = Guid.NewGuid() }])).IsFalse();
    }

    /// <summary>Only a SHA-256 checksum counts, and a file that fails to read in any way but a cancellation is skipped.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_AlgorithmAndUnreadableFiles(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sha1 = new Guid("ff1816ec-aa5e-4d10-87f7-6f4963833460");
        var sha256 = new Guid("8829d00f-11b8-4213-878b-770e8597ac16");

        await Assert.That(CompiledSourceChecksums.ChecksumOf(sha256, [0xAB, 0x01])).IsEqualTo(new RecordedChecksum(RecordedChecksumState.Sha256, "AB01"));
        await Assert.That(CompiledSourceChecksums.ChecksumOf(sha1, [0xAB, 0x01]).State).IsEqualTo(RecordedChecksumState.OtherAlgorithm);
        await Assert.That(CompiledSourceChecksums.IsUnreadable(new BadImageFormatException())).IsTrue();
        await Assert.That(CompiledSourceChecksums.IsUnreadable(new OverflowException())).IsTrue();
        await Assert.That(CompiledSourceChecksums.IsUnreadable(new OperationCanceledException())).IsFalse();
    }

    /// <summary>A document two PDBs record with different checksums is conflicting.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CompiledSourceChecksums_DifferentChecksums_Conflict(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var checksums = new System.Collections.Generic.Dictionary<string, RecordedChecksum>(StringComparer.Ordinal);
        var aa = new RecordedChecksum(RecordedChecksumState.Sha256, "AA");

        CompiledSourceChecksums.Add(checksums, "a.cs", aa);
        CompiledSourceChecksums.Add(checksums, "a.cs", aa);
        CompiledSourceChecksums.Add(checksums, "b.cs", new RecordedChecksum(RecordedChecksumState.Sha256, "BB"));
        CompiledSourceChecksums.Add(checksums, "b.cs", new RecordedChecksum(RecordedChecksumState.Sha256, "CC"));

        await Assert.That(checksums["a.cs"]).IsEqualTo(aa);
        await Assert.That(checksums["b.cs"].State).IsEqualTo(RecordedChecksumState.Conflicting);
    }

    /// <summary>A journal file round-trips, its copy of the compiled text is written once, and a missing, foreign or
    /// damaged journal, or one cut short, reads as none.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Journal_ReadAndWrite(CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(await SourceAsync("x", ct))!;
        var path = Path.Combine(folder, "a.journal");
        var journal = new InlineRewriteJournal("BASE", "NOW", isNew: true);
        await journal.WriteBaseAsync(path, [1, 2, 3], ct);
        await journal.WriteBaseAsync(path, [9, 9], ct);
        journal.Checksum = "LATER";
        await journal.WriteAsync(path, ct);

        var read = await InlineRewriteJournal.ReadAsync(path, ct);
        await Assert.That(read!.BaseChecksum).IsEqualTo("BASE");
        await Assert.That(read.Checksum).IsEqualTo("LATER");
        await Assert.That(read.IsNew).IsFalse();
        await Assert.That(await File.ReadAllBytesAsync(InlineRewriteJournal.BasePath(path), ct)).IsEquivalentTo(new byte[] { 1, 2, 3 });

        await Assert.That(await InlineRewriteJournal.ReadAsync(Path.Combine(folder, "missing.journal"), ct)).IsNull();
        const string header = "SnapshotAssertions inline rewrite journal 4\n";
        foreach (var damaged in new[]
        {
            "SnapshotAssertions inline rewrite journal 3\nbase A\nchecksum B\n",
            header + "base A\n",
            header + "origin A\nchecksum B\n",
            header + "base A\nkeep 5\nchecksum B\n",
            header + "base A\nchecksum \n",
            header + "base A\nsum B\n",
        })
        {
            await File.WriteAllTextAsync(path, damaged, ct);
            await Assert.That(await InlineRewriteJournal.ReadAsync(path, ct)).IsNull().Because(damaged);
        }
    }

    /// <summary>Two calls on one line, where one call's new value is the other's compiled text: a second process of the
    /// build finds each call by its place, not by its text, and finds both up to date.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_SecondProcess_ValueThatIsAnotherCallsText_FoundByPlace(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(a).M(\"1\"); Assert.That(b).M(\"2\");"), ct);

        await AcceptAsync("0", path, 5, "\"1\"", ct);
        await AcceptAsync("1", path, 5, "\"2\"", ct);
        var first = await AcceptAsync("0", Elsewhere(path), 5, "\"1\"", ct);
        var second = await AcceptAsync("1", Elsewhere(path), 5, "\"2\"", ct);

        await Assert.That(first.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(second.Outcome).IsEqualTo(SnapshotMatchOutcome.Accepted);
        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(a).M(\"0\"); Assert.That(b).M(\"1\");"));
    }

    /// <summary>A multi-line literal that a rewrite makes one line puts a later call on an earlier call's line: a second
    /// process still writes into the right call.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_SecondProcess_LinesMerged_WritesTheRightCall(CancellationToken ct)
    {
        var raw = "\"\"\"\n            old\n            \"\"\"";
        var path = await SourceAsync(Method_("Assert.That(w).M(); Assert.That(x).M(" + raw + "); Assert.That(v).M();"), ct);

        await AcceptAsync("new", path, 5, raw, ct);
        await AcceptAsync("W-VALUE", Elsewhere(path), 5, null, ct);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Method_("Assert.That(w).M(\"W-VALUE\"); Assert.That(x).M(\"new\"); Assert.That(v).M();"));
    }

    /// <summary>A PDB that records another algorithm, or two PDBs that disagree, give their own refusal.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_UnusableChecksum_NamesTheReason(CancellationToken ct)
    {
        var sha1 = await SourceAsync(Method_("Assert.That(x).M();"), ct, compiled: false);
        CompiledSourceChecksums.Register(sha1, new RecordedChecksum(RecordedChecksumState.OtherAlgorithm, string.Empty));
        var conflicting = await SourceAsync(Method_("Assert.That(x).M();"), ct, compiled: false);
        CompiledSourceChecksums.Register(conflicting, new RecordedChecksum(RecordedChecksumState.Conflicting, string.Empty));

        var other = await Assert.That(async () => await AcceptAsync("a", sha1, 5, null, ct)).Throws<InvalidOperationException>();
        var two = await Assert.That(async () => await AcceptAsync("a", conflicting, 5, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(other!.Message).Contains("with an algorithm other than SHA-256");
        await Assert.That(two!.Message).Contains("two PDBs in the test assembly's folder record different checksums");
    }

    /// <summary>A file that its journal describes but that the scanner cannot read (written by something that also
    /// rewrote the journal) is refused with the scanner's line.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_TrustedFileTheScannerCannotRead_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M();\n        Assert.That(y).M();"), ct);
        await AcceptAsync("a", path, 5, null, ct);
        await File.AppendAllTextAsync(path, "\"open\n", ct);
        var journalPath = (await JournalBaseAsync(path, ct))[..^".base".Length];
        var journal = (await InlineRewriteJournal.ReadAsync(journalPath, ct))!;
        journal.Checksum = CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(path, ct));
        await journal.WriteAsync(journalPath, ct);

        var exception = await Assert.That(async () => await AcceptAsync("b", path, 6, null, ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("cannot read the C# source of").And.Contains("at line 9, a string literal is not closed");
    }

    /// <summary>After a rewrite, a missing or changed copy of the compiled text is not trusted.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_CompiledCopyMissingOrChanged_Refused(CancellationToken ct)
    {
        var missing = await SourceAsync(Method_("Assert.That(x).M();\n        Assert.That(y).M();"), ct);
        var changed = await SourceAsync(Method_("Assert.That(x).M();\n        Assert.That(y).M();"), ct);
        await AcceptAsync("a", missing, 5, null, ct);
        await AcceptAsync("a", changed, 5, null, ct);
        File.Delete(await JournalBaseAsync(missing, ct));
        await File.AppendAllTextAsync(await JournalBaseAsync(changed, ct), "x", ct);

        foreach (var path in new[] { missing, changed })
        {
            var exception = await Assert.That(async () => await AcceptAsync("b", path, 6, null, ct)).Throws<InvalidOperationException>();
            await Assert.That(exception!.Message).Contains("the source file is not the text this build compiled");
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
        CompiledSourceChecksums.Register(path, CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(path, ct)));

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

    /// <summary>A recorded call that the compiled text does not hold on its line (a form accept mode cannot read) is
    /// refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_RecordedCallNotInTheCompiledText_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("// one\n        Assert.That(x).M(\"old\");"), ct);

        var exception = await Assert.That(async () => await AcceptAsync("new", path, 5, "\"old\"", ct, member: "Other")).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("cannot find the call to M at").And.Contains("whose expected value is \"old\": the call is in a form accept mode cannot read");
    }

    /// <summary>An expected expression shown in a refusal is cut to its first line and sixty characters.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_RecordedCallNotFound_LongExpressionIsCut(CancellationToken ct)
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

    /// <summary>A call that holds <see langword="null"/> where the build recorded a literal is not the recorded call: it is
    /// refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_NullWhereTheBuildRecordedALiteral_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(null);"), ct);

        var exception = await Assert.That(async () => await AcceptAsync("new", path, 5, "\"old\"", ct)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("is in a form accept mode cannot read");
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

    /// <summary>A call that holds a third value (another process of the build wrote a different one) is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_ThirdValue_Refused(CancellationToken ct)
    {
        var path = await SourceAsync(Method_("Assert.That(x).M(\"old\");"), ct);
        await AcceptAsync("other", path, 5, "\"old\"", ct);

        var exception = await Assert.That(async () => await AcceptAsync("new", Elsewhere(path), 5, "\"old\"", ct)).Throws<InvalidOperationException>();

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
    /// <param name="compiled">Whether to register the file's checksum, as a build's PDB records it.</param>
    /// <returns>The file's full path.</returns>
    private static async Task<string> SourceAsync(string text, CancellationToken ct, Encoding? encoding = null, bool compiled = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "inline-evaluator-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        TempDirectories.Add(directory);
        var path = Path.Combine(directory, "CallTests.cs");
        await File.WriteAllTextAsync(path, text, encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
        if (compiled)
        {
            // As the build's PDB records it, under both spellings the tests use for the file.
            var checksum = CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(path, ct));
            CompiledSourceChecksums.Register(path, checksum);
            CompiledSourceChecksums.Register(Elsewhere(path), checksum);
        }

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

    /// <summary>Copies a loaded assembly into a folder under its own name, with its PDB file when asked.</summary>
    /// <param name="assembly">The assembly.</param>
    /// <param name="folder">The folder.</param>
    /// <param name="withPdbFile">Whether its PDB file is copied too.</param>
    /// <returns>The copy, with the module version ID of the loaded assembly.</returns>
    private static CompiledSourceChecksums.AssemblyFile CopyAssembly(System.Reflection.Assembly assembly, string folder, bool withPdbFile)
    {
        var copy = Path.Combine(folder, Path.GetFileName(assembly.Location));
        File.Copy(assembly.Location, copy);
        if (withPdbFile)
            File.Copy(Path.ChangeExtension(assembly.Location, ".pdb"), Path.ChangeExtension(copy, ".pdb"));
        return new CompiledSourceChecksums.AssemblyFile(copy, assembly.ManifestModule.ModuleVersionId);
    }

    /// <summary>An assembly that is generated or has no name, which <see cref="CompiledSourceChecksums.FileOf"/> passes
    /// over.</summary>
    /// <param name="isDynamic">Whether it is generated.</param>
    /// <param name="name">Its name, or <see langword="null"/>.</param>
    private sealed class StandInAssembly(bool isDynamic, string? name) : System.Reflection.Assembly
    {
        /// <inheritdoc/>
        public override bool IsDynamic => isDynamic;

        /// <inheritdoc/>
        public override System.Reflection.AssemblyName GetName() => new() { Name = name };
    }

    /// <summary>Returns a portable PDB as another build would have written it: the same, with another PDB ID.</summary>
    /// <param name="pdb">The PDB file.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>The PDB's bytes, with the first byte of its ID changed.</returns>
    private static async Task<byte[]> WithAnotherIdAsync(string pdb, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(pdb, ct);
        byte[] id;
        using (var provider = System.Reflection.Metadata.MetadataReaderProvider.FromPortablePdbImage(System.Collections.Immutable.ImmutableArray.Create(bytes)))
            id = [.. provider.GetMetadataReader().DebugMetadataHeader!.Id];
        var at = bytes.AsSpan().IndexOf(id);
        bytes[at] ^= 0xFF;
        return bytes;
    }

    /// <summary>Returns the path of this source file, as the compiler recorded it.</summary>
    /// <param name="path">Filled by the compiler.</param>
    /// <returns>The path.</returns>
    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    /// <summary>Returns the path of the copy of the compiled text kept next to a source file's journal.</summary>
    /// <param name="path">The source file.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>The copy's path.</returns>
    private static async Task<string> JournalBaseAsync(string path, CancellationToken ct)
    {
        var lockFolder = await ExclusiveFileGate.LockFolderAsync(ct);
        return InlineRewriteJournal.BasePath(InlineSnapshotRewriter.JournalPath(lockFolder, Path.GetFullPath(path)));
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
