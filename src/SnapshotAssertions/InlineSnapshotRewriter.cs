using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// Accept mode for inline snapshots: finds the call in its source file and writes the value into its literal, one
/// rewrite of a file at a time. Keeps, for the life of the process, the line shifts of its own rewrites per file (so a
/// later call's recorded line can be moved by them) and the value each call was accepted with (so a call reached with a
/// second value is refused rather than rewritten twice).
/// </summary>
internal static class InlineSnapshotRewriter
{
    /// <summary>The prefix of a source file's lock file name.</summary>
    private const string LockPrefix = "source-";

    /// <summary>The longest expression shown in a refusal.</summary>
    private const int ShownExpressionLength = 60;

    /// <summary>Per source file (full path, case-insensitive): the recorded line and the change in its line count of each
    /// rewrite this process made. Read and written under the file's gate.</summary>
    private static readonly ConcurrentDictionary<string, List<(int Line, int Delta)>> Shifts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per call (full path, recorded line and expected expression): the value it was accepted with.</summary>
    private static readonly ConcurrentDictionary<string, string> AcceptedValues = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What locating a call found.</summary>
    private enum Finding
    {
        /// <summary>No call to rewrite or up to date.</summary>
        None,

        /// <summary>The call to rewrite.</summary>
        Target,

        /// <summary>A call that already holds the value.</summary>
        UpToDate,
    }

    /// <summary>Writes a value into the call's literal, or finds it written there.</summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value, in the form written for the options.</param>
    /// <param name="options">The options, to compare with an earlier accepted value.</param>
    /// <param name="baseDirectory">The folder to search up from for a mapped source path.</param>
    /// <param name="cancellationToken">A token to cancel the wait and the write.</param>
    /// <returns>An accepted result.</returns>
    /// <exception cref="InvalidOperationException">The call cannot be rewritten.</exception>
    /// <exception cref="IOException">The source file is a symbolic link, or cannot be read or replaced.</exception>
    internal static Task<InlineSnapshotResult> AcceptAsync(
        InlineSnapshotSite site, string value, SnapshotOptions options, string baseDirectory, CancellationToken cancellationToken)
    {
        if (!InlineSnapshotLocator.IsRewritable(site.ExpectedExpression))
            throw new InvalidOperationException(Format("Accept mode cannot rewrite the inline snapshot at {0}: its expected value is {1}, not a string literal. Write the expected text as a regular, verbatim or raw string literal (not interpolated or concatenated), or leave the argument out, and run the test again.", Where(site), site.ExpectedExpression));
        if (!site.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Format("Accept mode rewrites C# source files only; '{0}' is not one.", MessageText.EscapeLineBreaks(site.FilePath)));

        var fullPath = SourcePathResolver.Resolve(site.FilePath, baseDirectory)
            ?? throw new InvalidOperationException(Format("Accept mode cannot find the source file '{0}' of the inline snapshot at line {1}. A path that starts with /_/ comes from a build that maps source paths (ContinuousIntegrationBuild or PathMap) and was not found under the test binary's folders; accept needs a build of the sources on this machine.", MessageText.EscapeLineBreaks(site.FilePath), site.LineNumber));
        if (new FileInfo(fullPath).LinkTarget is not null)
            throw new IOException(Format("The source file '{0}' is a symbolic link. Accept mode replaces the file it writes, which would turn the link into a file.", MessageText.EscapeLineBreaks(fullPath)));

        return ExclusiveFileGate.RunAsync(
            fullPath, LockPrefix, () => RewriteAsync(site, value, options, fullPath, cancellationToken), cancellationToken);
    }

    /// <summary>Reads the file, finds the call, and writes the value, under the file's gate.</summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value.</param>
    /// <param name="options">The options.</param>
    /// <param name="fullPath">The source file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>An accepted result.</returns>
    private static async Task<InlineSnapshotResult> RewriteAsync(
        InlineSnapshotSite site, string value, SnapshotOptions options, string fullPath, CancellationToken cancellationToken)
    {
        var key = string.Join('\n', fullPath, site.LineNumber.ToString(CultureInfo.InvariantCulture), site.ExpectedExpression ?? "\0");
        if (AcceptedValues.TryGetValue(key, out var earlier))
            return AcceptAgain(site, value, earlier, options);

        var document = await DocumentText.ReadAsync(fullPath, cancellationToken, "The source file '{0}' is not valid {1} text, so accept mode cannot rewrite its inline snapshot. A source file is read as UTF-8, or as UTF-16 or UTF-32 when it starts with that byte order mark.").ConfigureAwait(false);
        var shifts = Shifts.GetOrAdd(fullPath, static _ => []);
        var (finding, target) = FindCall(document.Text, fullPath, site, value, ShiftedLine(shifts, site.LineNumber));
        if (finding is Finding.Target)
        {
            var literal = LiteralFor(document.Text, target, value);
            var old = document.Text.Substring(target.ArgumentStart, target.ArgumentLength);
            await DocumentBlockEvaluator.WriteAtomicAsync(fullPath, document.ReplaceSpan(target.ArgumentStart, target.ArgumentLength, literal), cancellationToken).ConfigureAwait(false);
            shifts.Add((site.LineNumber, LineBreaks(literal) - LineBreaks(old)));
        }

        AcceptedValues[key] = value;
        return InlineSnapshotResult.Accepted(site);
    }

    /// <summary>Accepts a call again that this process accepted before: with the same value, or refuses a second
    /// value.</summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value now.</param>
    /// <param name="earlier">The value it was accepted with.</param>
    /// <param name="options">The options to compare them with.</param>
    /// <returns>An accepted result.</returns>
    /// <exception cref="InvalidOperationException">The values differ.</exception>
    private static InlineSnapshotResult AcceptAgain(InlineSnapshotSite site, string value, string earlier, SnapshotOptions options)
    {
        if (SnapshotComparer.AreEqual(value, earlier, options))
            return InlineSnapshotResult.Accepted(site);

        throw new InvalidOperationException(Format("The inline snapshot at {0} was reached with two different values in this run (a test with several [Arguments] rows, a loop, or a helper shared by tests). An inline snapshot holds one value: give each value its own call, or use MatchesSnapshot(), which names a baseline per row.", Where(site)));
    }

    /// <summary>Finds the call in the source: on its line (moved by this process's rewrites), else in the calling
    /// member.</summary>
    /// <param name="text">The source.</param>
    /// <param name="fullPath">The source file, for a refusal.</param>
    /// <param name="site">The call's site.</param>
    /// <param name="value">The value.</param>
    /// <param name="line">The call's line in the file as it is now.</param>
    /// <returns>The call to rewrite, or one that is up to date.</returns>
    /// <exception cref="InvalidOperationException">The source cannot be read, or the call is not found or not
    /// unique.</exception>
    private static (Finding Finding, InlineCall Call) FindCall(string text, string fullPath, InlineSnapshotSite site, string value, int line)
    {
        if (!CSharpSourceScanner.TryScan(text, out var tokens, out var error))
            throw new InvalidOperationException(Format("Accept mode cannot read the C# source of '{0}' at line {1}: {2}. Rewrite the expected value by hand.", MessageText.EscapeLineBreaks(fullPath), error.Line, error.Reason));

        var onLine = InlineSnapshotLocator.FindCalls(text, tokens, site.MethodName, 0, tokens.Count - 1).FindAll(call => call.Line == line);
        var found = Locate(text, onLine, site, value, refuseSeveral: true);
        if (found.Finding is Finding.None && site.MemberName is not null)
            found = Locate(text, CallsInMember(text, tokens, site), site, value, refuseSeveral: false);

        return found.Finding is Finding.None ? throw NotFound(text, onLine, site) : found;
    }

    /// <summary>Finds, among calls, the one to rewrite (its argument is the expected expression) or one that already holds
    /// the value.</summary>
    /// <param name="text">The source.</param>
    /// <param name="calls">The calls.</param>
    /// <param name="site">The call's site.</param>
    /// <param name="value">The value.</param>
    /// <param name="refuseSeveral">Whether several calls with the expected expression are refused (on the recorded line)
    /// rather than not found (in the member search).</param>
    /// <returns>What was found, and the call.</returns>
    /// <exception cref="InvalidOperationException">Several calls on the line hold the expected expression.</exception>
    private static (Finding Finding, InlineCall Call) Locate(string text, List<InlineCall> calls, InlineSnapshotSite site, string value, bool refuseSeveral)
    {
        var expected = site.ExpectedExpression is null ? null : InlineSnapshotLocator.WithLineFeeds(site.ExpectedExpression);
        var targets = calls.FindAll(call => string.Equals(Argument(text, call), expected, StringComparison.Ordinal));
        if (targets.Count is 1)
            return (Finding.Target, targets[0]);
        if (targets.Count > 1 && refuseSeveral)
            throw new InvalidOperationException(Format("Accept mode cannot tell which call to {0} to rewrite at {1}: {2} calls on that line hold the same expected value. Put each call on its own line.", site.MethodName, Where(site), targets.Count));

        var upToDate = calls.Find(call => call.Kind is InlineArgumentKind.Literal
            && string.Equals(Argument(text, call), InlineSnapshotLocator.WithLineFeeds(LiteralFor(text, call, value)), StringComparison.Ordinal));
        return upToDate.Kind is InlineArgumentKind.Literal ? (Finding.UpToDate, upToDate) : (Finding.None, default);
    }

    /// <summary>Returns the calls in the bodies of the members named like the calling member.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="site">The call's site, with a member name.</param>
    /// <returns>The calls.</returns>
    private static List<InlineCall> CallsInMember(string text, IReadOnlyList<CSharpToken> tokens, InlineSnapshotSite site)
    {
        var calls = new List<InlineCall>();
        foreach (var (first, last) in InlineSnapshotLocator.FindMemberBodies(text, tokens, site.MemberName!))
            calls.AddRange(InlineSnapshotLocator.FindCalls(text, tokens, site.MethodName, first, last));
        return calls;
    }

    /// <summary>Returns the refusal for a call that was not found: the call holds a third value (one call on the line
    /// with another literal), or the file changed since the build.</summary>
    /// <param name="text">The source.</param>
    /// <param name="onLine">The calls on the recorded line.</param>
    /// <param name="site">The call's site.</param>
    /// <returns>The exception.</returns>
    private static InvalidOperationException NotFound(string text, List<InlineCall> onLine, InlineSnapshotSite site)
    {
        if (onLine is [{ Kind: InlineArgumentKind.Literal } only])
            return new InvalidOperationException(Format("Accept mode cannot rewrite the call to {0} at {1}: the call holds {2} instead, written by another test process (such as the run of another target framework) with a different value. Content that differs per target framework or per [Arguments] row cannot be one inline snapshot: give each value its own call, or use MatchesSnapshot(), which names a baseline per row and can take a name per framework.", site.MethodName, Where(site), FirstLine(Argument(text, only))));

        return new InvalidOperationException(Format("Accept mode cannot find the call to {0} at {1} whose expected value is {2}: the source file changed since the build (edited, or rewritten by another test process, such as the run of another target framework). Rebuild and run with SNAPSHOT_ACCEPT=1 again.", site.MethodName, Where(site), FirstLine(site.ExpectedExpression)));
    }

    /// <summary>Writes the literal for a call: in the indentation of a multi-line raw literal it replaces, otherwise one
    /// step past the call's line (a tab when that line is indented with tabs, else four spaces), with the call's line
    /// break.</summary>
    /// <param name="text">The source.</param>
    /// <param name="call">The call.</param>
    /// <param name="value">The value.</param>
    /// <returns>The literal.</returns>
    private static string LiteralFor(string text, InlineCall call, string value)
    {
        var lineStart = call.NameStart;
        while (lineStart > 0 && !CSharpSourceScanner.IsLineTerminator(text[lineStart - 1]))
            lineStart--;
        var indentEnd = lineStart;
        while (indentEnd < text.Length && text[indentEnd] is ' ' or '\t')
            indentEnd++;
        var indent = text[lineStart..indentEnd];

        var contentIndent = ExistingRawIndent(text, call) ?? indent + (indent.Contains('\t', StringComparison.Ordinal) ? "\t" : "    ");
        return InlineLiteralWriter.Write(value, LineBreakOf(text, call.NameStart), contentIndent);
    }

    /// <summary>Returns the line break that ends the line of a position: a carriage return and line feed, or the one
    /// character; a line feed for the last line, which has none.</summary>
    /// <param name="text">The source.</param>
    /// <param name="position">The position.</param>
    /// <returns>The line break.</returns>
    private static string LineBreakOf(string text, int position)
    {
        var lineEnd = position;
        while (lineEnd < text.Length && !CSharpSourceScanner.IsLineTerminator(text[lineEnd]))
            lineEnd++;
        if (lineEnd >= text.Length)
            return "\n";
        return text.AsSpan(lineEnd).StartsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : text[lineEnd].ToString();
    }

    /// <summary>Returns the indentation of the closing delimiter of a multi-line raw literal the call holds, so that a
    /// rewrite keeps the user's layout.</summary>
    /// <param name="text">The source.</param>
    /// <param name="call">The call.</param>
    /// <returns>The indentation, or <see langword="null"/> when the call holds no multi-line raw literal.</returns>
    private static string? ExistingRawIndent(string text, InlineCall call)
    {
        if (call.Kind is not InlineArgumentKind.Literal)
            return null;

        var literal = text.AsSpan(call.ArgumentStart, call.ArgumentLength);
        var lastBreak = literal.LastIndexOfAny("\r\n\u0085\u2028\u2029");
        if (!literal.StartsWith("\"\"\"") || lastBreak < 0)
            return null;

        var closing = literal[(lastBreak + 1)..];
        return closing[..closing.IndexOf('"')].ToString();
    }

    /// <summary>Returns the recorded line moved by this process's rewrites of the file above it.</summary>
    /// <param name="shifts">The rewrites of the file.</param>
    /// <param name="recordedLine">The recorded line.</param>
    /// <returns>The line in the file as it is now.</returns>
    private static int ShiftedLine(List<(int Line, int Delta)> shifts, int recordedLine)
    {
        var line = recordedLine;
        foreach (var (shiftLine, delta) in shifts)
        {
            if (shiftLine < recordedLine)
                line += delta;
        }

        return line;
    }

    /// <summary>Counts the line breaks of a text, a carriage return and line feed as one.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The number of line breaks.</returns>
    private static int LineBreaks(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (CSharpSourceScanner.IsLineTerminator(text[i]) && !(text[i] is '\r' && i + 1 < text.Length && text[i + 1] is '\n'))
                count++;
        }

        return count;
    }

    /// <summary>Returns a call's argument text with line feeds, or <see langword="null"/> when it has none.</summary>
    /// <param name="text">The source.</param>
    /// <param name="call">The call.</param>
    /// <returns>The argument.</returns>
    private static string? Argument(string text, InlineCall call)
        => InlineSnapshotLocator.ArgumentText(text, call) is { } argument ? InlineSnapshotLocator.WithLineFeeds(argument) : null;

    /// <summary>Returns the first line of an expression, cut at <see cref="ShownExpressionLength"/> characters, for a
    /// refusal; <c>(none)</c> for no argument.</summary>
    /// <param name="expression">The expression.</param>
    /// <returns>The text to show.</returns>
    private static string FirstLine(string? expression)
    {
        if (expression is null)
            return "(none)";

        var lineBreak = expression.AsSpan().IndexOfAny('\r', '\n');
        var first = lineBreak < 0 ? expression : expression[..lineBreak] + " ...";
        return first.Length <= ShownExpressionLength ? first : first[..ShownExpressionLength] + "...";
    }

    /// <summary>Returns the call's file and line for a message.</summary>
    /// <param name="site">The call's site.</param>
    /// <returns><c>file:line</c>.</returns>
    private static string Where(InlineSnapshotSite site)
        => MessageText.EscapeLineBreaks(site.FilePath) + ":" + site.LineNumber.ToString(CultureInfo.InvariantCulture);

    /// <summary>Formats a message with the invariant culture.</summary>
    /// <param name="format">The format.</param>
    /// <param name="args">The arguments.</param>
    /// <returns>The message.</returns>
    private static string Format(string format, params object?[] args) => string.Format(CultureInfo.InvariantCulture, format, args);
}
