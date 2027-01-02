using System;
using System.Runtime.CompilerServices;
using CoreAssertions;
using SnapshotAssertions.Render;

namespace SnapshotAssertions;

/// <summary>
/// The snapshot assertions for <c>Assert.That(value)</c> in MSTest, NUnit and xUnit.net, with the package of
/// <see href="https://www.nuget.org/packages/CoreAssertions/">CoreAssertions</see> for that framework. In TUnit they come from
/// SnapshotAssertions.TUnit.
/// </summary>
public static class SnapshotSubjectExtensions
{
    /// <summary>Asserts that the text is that of the snapshot file named after the running test.</summary>
    /// <param name="subject">The text: <c>Assert.That(text)</c>.</param>
    /// <returns>The assertion, to await.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> is <see langword="null"/>.</exception>
    public static SnapshotCheck<string> MatchesSnapshot(this Subject<string> subject)
        => Text(subject, ".MatchesSnapshot()");

    /// <summary>Asserts that the text is that of the snapshot file with a name. The same as
    /// <c>MatchesSnapshot().WithName(snapshotName)</c>.</summary>
    /// <param name="subject">The text: <c>Assert.That(text)</c>.</param>
    /// <param name="snapshotName">The name of the file in the project's <c>Snapshots/</c> folder, without
    /// <c>.expected.txt</c>.</param>
    /// <returns>The assertion, to await.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static SnapshotCheck<string> MatchesSnapshot(this Subject<string> subject, string snapshotName)
    {
        ArgumentNullException.ThrowIfNull(snapshotName);
        return Text(subject, $".MatchesSnapshot(\"{snapshotName}\")").Named(snapshotName);
    }

    /// <summary>Asserts that the text is that of the snapshot file named after the running test, compared with options. The same
    /// as <c>MatchesSnapshot().WithOptions(options)</c>.</summary>
    /// <param name="subject">The text: <c>Assert.That(text)</c>.</param>
    /// <param name="options">The comparison options.</param>
    /// <returns>The assertion, to await.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static SnapshotCheck<string> MatchesSnapshot(this Subject<string> subject, SnapshotOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Text(subject, ".MatchesSnapshot(options)").Comparing(options);
    }

    /// <summary>Asserts that the text is that of the snapshot file with a name, compared with options. The same as
    /// <c>MatchesSnapshot().WithName(snapshotName).WithOptions(options)</c>.</summary>
    /// <param name="subject">The text: <c>Assert.That(text)</c>.</param>
    /// <param name="snapshotName">The name of the file in the project's <c>Snapshots/</c> folder, without
    /// <c>.expected.txt</c>.</param>
    /// <param name="options">The comparison options.</param>
    /// <returns>The assertion, to await.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static SnapshotCheck<string> MatchesSnapshot(this Subject<string> subject, string snapshotName, SnapshotOptions options)
    {
        ArgumentNullException.ThrowIfNull(snapshotName);
        ArgumentNullException.ThrowIfNull(options);
        return Text(subject, $".MatchesSnapshot(\"{snapshotName}\", options)").Named(snapshotName).Comparing(options);
    }

    /// <summary>Asserts that the text of a value is that of the snapshot file named after the running test.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="subject">The value: <c>Assert.That(value)</c>.</param>
    /// <param name="renderer">Gives the text of the value.</param>
    /// <returns>The assertion, to await.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static SnapshotCheck<T> MatchesSnapshot<T>(this Subject<T> subject, SnapshotRenderer<T> renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        return new SnapshotCheck<T>(subject, ".MatchesSnapshot(renderer)", renderer.Render);
    }

    /// <summary>Asserts that the text of a value is that of the snapshot file named after the running test.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="subject">The value: <c>Assert.That(value)</c>.</param>
    /// <param name="render">Gives the text of the value, as in <c>order => order.ToText()</c>.</param>
    /// <returns>The assertion, to await.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static SnapshotCheck<T> MatchesSnapshot<T>(this Subject<T> subject, Func<T, string> render)
    {
        ArgumentNullException.ThrowIfNull(render);
        return new SnapshotCheck<T>(subject, ".MatchesSnapshot(render)", render);
    }

    /// <summary>Asserts that the text is that of the file at a path. The same as
    /// <c>MatchesSnapshot().AtPath(filePath)</c>.</summary>
    /// <param name="subject">The text: <c>Assert.That(text)</c>.</param>
    /// <param name="filePath">The path of the snapshot file. A relative one starts at the current directory of the test
    /// process.</param>
    /// <returns>The assertion, to await.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static SnapshotCheck<string> MatchesSnapshotFile(this Subject<string> subject, string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        return Text(subject, $".MatchesSnapshotFile(\"{filePath}\")").InFile(filePath);
    }

    /// <summary>Asserts that the text is that of the file at a path, compared with options. The same as
    /// <c>MatchesSnapshot().AtPath(filePath).WithOptions(options)</c>.</summary>
    /// <param name="subject">The text: <c>Assert.That(text)</c>.</param>
    /// <param name="filePath">The path of the snapshot file. A relative one starts at the current directory of the test
    /// process.</param>
    /// <param name="options">The comparison options.</param>
    /// <returns>The assertion, to await.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static SnapshotCheck<string> MatchesSnapshotFile(this Subject<string> subject, string filePath, SnapshotOptions options)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(options);
        return Text(subject, $".MatchesSnapshotFile(\"{filePath}\", options)").InFile(filePath).Comparing(options);
    }

    /// <summary>
    /// Asserts that the text is the one written in this call. With <c>SNAPSHOT_ACCEPT=1</c> (see
    /// <see cref="SnapshotAcceptMode"/>) a missing or different text is written into the call, in the test source, and the
    /// assertion passes.
    /// </summary>
    /// <remarks>
    /// Line endings are not compared, so a source file checked out with CRLF matches; the final line break counts, as for
    /// file snapshots. Accept mode writes a text of one line as a regular literal (a raw literal when it holds a quote or
    /// backslash), more lines as a raw literal indented under the call, and a text with characters an editor could change or
    /// hide as one escaped literal. It rewrites only an absent argument, <see langword="null"/> or a string literal (regular,
    /// verbatim or raw, not interpolated or concatenated), and refuses with an <see cref="InvalidOperationException"/> what it
    /// cannot do safely: two calls on one line with the same text, one call reached with two different texts in one test
    /// process, a call that another test process (such as the run of another target framework) gave a different text, or a
    /// source file that changed since the build. See <see cref="InlineSnapshotEvaluator"/> for the comparison and the rewrite.
    /// </remarks>
    /// <param name="subject">The text: <c>Assert.That(text)</c>.</param>
    /// <param name="expected">The expected text, as a string literal (regular, verbatim or raw). Leave it out for a new
    /// snapshot; accept mode writes it.</param>
    /// <param name="expectedExpression">Filled by the compiler with the source text of <paramref name="expected"/>; do
    /// not pass it.</param>
    /// <param name="callerFilePath">Filled by the compiler; do not pass it.</param>
    /// <param name="callerLineNumber">Filled by the compiler; do not pass it.</param>
    /// <param name="callerMemberName">Filled by the compiler; do not pass it.</param>
    /// <returns>The assertion, to await.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> is <see langword="null"/>.</exception>
    public static InlineSnapshotCheck MatchesInlineSnapshot(
        this Subject<string> subject,
        string? expected = null,
        [CallerArgumentExpression(nameof(expected))] string? expectedExpression = null,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0,
        [CallerMemberName] string callerMemberName = "")
        => new(subject, new InlineSnapshotSite
        {
            MethodName = nameof(MatchesInlineSnapshot),
            FilePath = callerFilePath,
            LineNumber = callerLineNumber,
            MemberName = callerMemberName,
            Expected = expected,
            ExpectedExpression = expectedExpression,
        });

    /// <summary>
    /// Asserts that the text is the block of lines between two marker lines of a document, such as a generated table in a
    /// Markdown file. With <c>SNAPSHOT_ACCEPT=1</c> (see <see cref="SnapshotAcceptMode"/>) a block that differs is written
    /// there and the assertion passes; the rest of the document is not changed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The lines of the text are each ended by a line feed or a carriage return and line feed (the last line break is
    /// optional), and the empty string is a block of no lines. A marker is a whole line of the document, compared
    /// ordinally; the begin marker must be on exactly one line, and the block ends at the first end marker line after it.
    /// A document without the block fails the assertion, also in accept mode: a block is written only between marker
    /// lines the document has. See <see cref="DocumentBlockEvaluator"/> for the comparison and the rewrite, and for the
    /// exceptions of a misuse or a file problem, which come when the assertion is awaited. A path that is not fully qualified
    /// throws an <see cref="InvalidOperationException"/> when the build recorded no existing project directory.
    /// </para>
    /// </remarks>
    /// <param name="subject">The text: <c>Assert.That(text)</c>.</param>
    /// <param name="documentPath">The document: a fully qualified path, or a path relative to the test project's
    /// directory (such as <c>"../../docs/manual.md"</c>).</param>
    /// <param name="beginMarker">The line that opens the block: not empty, without a line break.</param>
    /// <param name="endMarker">The line that closes the block: not empty, without a line break, other than
    /// <paramref name="beginMarker"/>.</param>
    /// <returns>The assertion, to await.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="documentPath"/> is empty or white space; a marker is empty or
    /// holds a line break; or the markers are equal.</exception>
    public static DocumentBlockCheck MatchesDocumentBlock(
        this Subject<string> subject,
        string documentPath,
        string beginMarker,
        string endMarker)
    {
        DocumentBlockCall.ThrowIfInvalid(documentPath, beginMarker, endMarker);
        return new DocumentBlockCheck(subject, documentPath, beginMarker, endMarker);
    }

    /// <summary>Creates the assertion on a text.</summary>
    /// <param name="subject">The text.</param>
    /// <param name="call">The source text of the call, for the failure message.</param>
    /// <returns>The assertion.</returns>
    private static SnapshotCheck<string> Text(Subject<string> subject, string call) => new(subject, call, static text => text);
}
