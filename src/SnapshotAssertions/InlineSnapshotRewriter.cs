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
/// rewrite of a file at a time across test processes. The recorded line is moved by every rewrite of the run above it,
/// from the file's <see cref="InlineRewriteJournal"/>; a source file that changed since the build in any other way is
/// refused rather than guessed at. Keeps, for the life of the process, the value each call was reached with, so that a
/// call reached with a second value is refused.
/// </summary>
internal static class InlineSnapshotRewriter
{
    /// <summary>The prefix of a source file's lock file name.</summary>
    private const string LockPrefix = "source-";

    /// <summary>The longest expression shown in a refusal.</summary>
    private const int ShownExpressionLength = 60;

    /// <summary>Per call (recorded path, line and expected expression, compared ordinally): the value it was reached
    /// with in accept mode.</summary>
    private static readonly ConcurrentDictionary<string, string> ReachedValues = new(StringComparer.Ordinal);

    /// <summary>When this process's test assembly was built, or <see langword="null"/> when it cannot be told.</summary>
    private static readonly Lazy<DateTime?> BuildTime = new(
        static () => FindBuildTime(AppDomain.CurrentDomain.FriendlyName, AppContext.BaseDirectory, Environment.ProcessPath));

    /// <summary>What locating a call found.</summary>
    private enum Finding
    {
        /// <summary>The call, holding the expected expression the build recorded.</summary>
        Target,

        /// <summary>The call, already holding the value.</summary>
        UpToDate,
    }

    /// <summary>
    /// Writes a value into the call's literal, finds it written there, or, for a value that matched the compiled
    /// expected value, checks that the call still holds it.
    /// </summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value, in the form written for the options.</param>
    /// <param name="options">The options, to compare values.</param>
    /// <param name="matched">Whether the value matched the compiled expected value.</param>
    /// <param name="baseDirectory">The folder to search up from for a mapped source path.</param>
    /// <param name="buildTimeUtc">When the tests were built (<see cref="BuildTimeUtc"/>), or <see langword="null"/> when
    /// it cannot be told.</param>
    /// <param name="cancellationToken">A token to cancel the wait and the write.</param>
    /// <returns>A matched or accepted result.</returns>
    /// <exception cref="InvalidOperationException">The call cannot be rewritten.</exception>
    /// <exception cref="IOException">The source file is a symbolic link, or cannot be read or replaced.</exception>
    internal static Task<InlineSnapshotResult> AcceptAsync(
        InlineSnapshotSite site, string value, SnapshotOptions options, bool matched, string baseDirectory, DateTime? buildTimeUtc, CancellationToken cancellationToken)
    {
        if (ReachedBefore(site, value, options, matched) is { } earlier)
            return Task.FromResult(earlier);

        var fullPath = Writable(site, baseDirectory, refuse: !matched);
        if (fullPath is null)
            return Task.FromResult(InlineSnapshotResult.Matched(site));

        return ExclusiveFileGate.RunAsync(
            fullPath, LockPrefix, () => RewriteAsync(site, value, options, matched, fullPath, buildTimeUtc, cancellationToken), cancellationToken);
    }

    /// <summary>When this process's test assembly was built (<see cref="FindBuildTime"/>), or <see langword="null"/>
    /// when it cannot be told.</summary>
    internal static DateTime? BuildTimeUtc => BuildTime.Value;

    /// <summary>Returns when the test assembly was built: the write time of the entry assembly in the base directory,
    /// else of the process's own executable (a native one), else <see langword="null"/>.</summary>
    /// <param name="friendlyName">The application's name, the entry assembly's.</param>
    /// <param name="baseDirectory">The application's folder.</param>
    /// <param name="processPath">The process's executable, or <see langword="null"/>.</param>
    /// <returns>The build time in UTC, or <see langword="null"/>.</returns>
    internal static DateTime? FindBuildTime(string friendlyName, string baseDirectory, string? processPath)
    {
        var assembly = Path.Combine(baseDirectory, friendlyName + ".dll");
        if (File.Exists(assembly))
            return File.GetLastWriteTimeUtc(assembly);

        var isHost = processPath is null || string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase);
        return !isHost && File.Exists(processPath) ? File.GetLastWriteTimeUtc(processPath) : null;
    }

    /// <summary>Returns the result for a call this process reached before with an equal value; refuses a second
    /// value.</summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value now.</param>
    /// <param name="options">The options to compare values with.</param>
    /// <param name="matched">Whether the value matched the compiled expected value.</param>
    /// <returns>The result, or <see langword="null"/> when the call was not reached before.</returns>
    /// <exception cref="InvalidOperationException">The call was reached with another value.</exception>
    private static InlineSnapshotResult? ReachedBefore(InlineSnapshotSite site, string value, SnapshotOptions options, bool matched)
    {
        if (!ReachedValues.TryGetValue(Key(site), out var earlier))
            return null;
        if (!SnapshotComparer.AreEqual(value, earlier, options))
            throw new InvalidOperationException(Format("The inline snapshot at {0} was reached with two different values in this run (a test with several [Arguments] rows, a loop, or a helper shared by tests). An inline snapshot holds one value: give each value its own call, or use MatchesSnapshot(), which names a baseline per row.", Where(site)));

        return matched ? InlineSnapshotResult.Matched(site) : InlineSnapshotResult.Accepted(site);
    }

    /// <summary>Checks that the call can be rewritten and finds its source file.</summary>
    /// <param name="site">The call.</param>
    /// <param name="baseDirectory">The folder to search up from for a mapped source path.</param>
    /// <param name="refuse">Whether a call that cannot be rewritten is refused; otherwise (a matching value) it is not
    /// checked.</param>
    /// <returns>The full path of the source file, or <see langword="null"/> when a matching value cannot be
    /// checked.</returns>
    /// <exception cref="InvalidOperationException">The call cannot be rewritten.</exception>
    /// <exception cref="IOException">The source file is a symbolic link.</exception>
    private static string? Writable(InlineSnapshotSite site, string baseDirectory, bool refuse)
    {
        var problem = Unwritable(site);
        var fullPath = problem is null ? SourcePathResolver.Resolve(site.FilePath, baseDirectory) : null;
        if (problem is null && fullPath is null)
            problem = Format("Accept mode cannot find the source file '{0}' of the inline snapshot at line {1}. A path that starts with /_/ comes from a build that maps source paths (ContinuousIntegrationBuild or PathMap) and was not found under the test binary's folders; accept needs a build of the sources on this machine.", MessageText.EscapeLineBreaks(site.FilePath), site.LineNumber);

        if (problem is not null)
            return refuse ? throw new InvalidOperationException(problem) : null;
        if (new FileInfo(fullPath!).LinkTarget is null)
            return fullPath;

        return refuse
            ? throw new IOException(Format("The source file '{0}' is a symbolic link. Accept mode replaces the file it writes, which would turn the link into a file.", MessageText.EscapeLineBreaks(fullPath!)))
            : null;
    }

    /// <summary>Returns why a call cannot be rewritten whatever its file holds: an expected expression that is not a
    /// literal, or a file that is not C#.</summary>
    /// <param name="site">The call.</param>
    /// <returns>The refusal, or <see langword="null"/>.</returns>
    private static string? Unwritable(InlineSnapshotSite site)
    {
        if (!InlineSnapshotLocator.IsRewritable(site.ExpectedExpression))
            return Format("Accept mode cannot rewrite the inline snapshot at {0}: its expected value is {1}, not a string literal. Write the expected text as a regular, verbatim or raw string literal (not interpolated or concatenated), or leave the argument out, and run the test again.", Where(site), site.ExpectedExpression);
        return site.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            ? null
            : Format("Accept mode rewrites C# source files only; '{0}' is not one.", MessageText.EscapeLineBreaks(site.FilePath));
    }

    /// <summary>Reads the file, finds the call, and writes the value when it differs, under the file's gate.</summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value.</param>
    /// <param name="options">The options.</param>
    /// <param name="matched">Whether the value matched the compiled expected value.</param>
    /// <param name="fullPath">The source file.</param>
    /// <param name="buildTimeUtc">When the tests were built, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A matched or accepted result.</returns>
    private static async Task<InlineSnapshotResult> RewriteAsync(
        InlineSnapshotSite site, string value, SnapshotOptions options, bool matched, string fullPath, DateTime? buildTimeUtc, CancellationToken cancellationToken)
    {
        if (ReachedBefore(site, value, options, matched) is { } earlier)
            return earlier;

        var document = await DocumentText.ReadAsync(fullPath, cancellationToken, "The source file '{0}' is not valid {1} text, so accept mode cannot rewrite its inline snapshot. A source file is read as UTF-8, or as UTF-16 or UTF-32 when it starts with that byte order mark.").ConfigureAwait(false);
        var text = document.Text;
        var journalPath = Path.ChangeExtension(ExclusiveFileGate.LockFilePath(fullPath, LockPrefix), ".journal");
        var journal = await CurrentJournalAsync(fullPath, text, journalPath, site, buildTimeUtc, refuse: !matched, cancellationToken).ConfigureAwait(false);
        if (journal is null)
            return InlineSnapshotResult.Matched(site);

        var (finding, call) = FindCall(text, fullPath, site, value, journal);
        if (finding is Finding.Target && !matched)
        {
            var literal = LiteralFor(text, call, value);
            var old = text.Substring(call.ArgumentStart, call.ArgumentLength);
            await DocumentBlockEvaluator.WriteAtomicAsync(fullPath, document.ReplaceSpan(call.ArgumentStart, call.ArgumentLength, literal), cancellationToken).ConfigureAwait(false);
            journal.Shifts.Add((site.LineNumber, LineBreaks(literal) - LineBreaks(old)));
            journal.TextHash = InlineRewriteJournal.Hash(string.Concat(text.AsSpan(0, call.ArgumentStart), literal, text.AsSpan(call.ArgumentStart + call.ArgumentLength)));
            await journal.WriteAsync(journalPath, cancellationToken).ConfigureAwait(false);
        }

        ReachedValues[Key(site)] = value;
        return matched ? InlineSnapshotResult.Matched(site) : InlineSnapshotResult.Accepted(site);
    }

    /// <summary>
    /// Returns the journal that moves the recorded lines to the file as it is now: the run's journal when it started
    /// after this build and the file is as its last rewrite left it, or a new one when the file has not changed since the
    /// build. A matching value is not checked against a file that cannot be trusted.
    /// </summary>
    /// <param name="fullPath">The source file.</param>
    /// <param name="text">Its text now.</param>
    /// <param name="journalPath">The journal file.</param>
    /// <param name="site">The call, for a refusal.</param>
    /// <param name="buildTimeUtc">When the tests were built, or <see langword="null"/>.</param>
    /// <param name="refuse">Whether a file that cannot be trusted is refused; otherwise (a matching value) no journal is
    /// returned.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The journal, or <see langword="null"/> when the file cannot be trusted and is not refused.</returns>
    /// <exception cref="InvalidOperationException">The build time cannot be told, or the file changed since the build in
    /// a way no rewrite of this run explains.</exception>
    private static async Task<InlineRewriteJournal?> CurrentJournalAsync(
        string fullPath, string text, string journalPath, InlineSnapshotSite site, DateTime? buildTimeUtc, bool refuse, CancellationToken cancellationToken)
    {
        string problem;
        if (buildTimeUtc is { } buildTime)
        {
            var hash = InlineRewriteJournal.Hash(text);
            var journal = await InlineRewriteJournal.ReadAsync(journalPath, cancellationToken).ConfigureAwait(false);
            if (journal is not null && journal.StartedUtc > buildTime && string.Equals(journal.TextHash, hash, StringComparison.Ordinal))
                return journal;
            if (File.GetLastWriteTimeUtc(fullPath) <= buildTime)
                return new InlineRewriteJournal(DateTime.UtcNow, hash);

            problem = "Accept mode cannot rewrite the inline snapshot at {0}: the source file changed since the build, other than by accept mode in this run, so the recorded line cannot be trusted. Rebuild and run with SNAPSHOT_ACCEPT=1 again.";
        }
        else
        {
            problem = "Accept mode cannot rewrite the inline snapshot at {0}: it cannot tell when the tests were built (no entry assembly next to the test binary), so it cannot tell whether the source file changed since the build.";
        }

        return refuse ? throw new InvalidOperationException(Format(problem, Where(site))) : null;
    }

    /// <summary>Finds the call on its recorded line, moved by the journal's rewrites above it (and, on the same line,
    /// before it), in the calling member.</summary>
    /// <param name="text">The source.</param>
    /// <param name="fullPath">The source file, for a refusal.</param>
    /// <param name="site">The call's site.</param>
    /// <param name="value">The value.</param>
    /// <param name="journal">The journal.</param>
    /// <returns>The call, holding the recorded expected expression or the value.</returns>
    /// <exception cref="InvalidOperationException">The source cannot be read, or the call is not found or not
    /// unique.</exception>
    private static (Finding Finding, InlineCall Call) FindCall(string text, string fullPath, InlineSnapshotSite site, string value, InlineRewriteJournal journal)
    {
        if (!CSharpSourceScanner.TryScan(text, out var tokens, out var error))
            throw new InvalidOperationException(Format("Accept mode cannot read the C# source of '{0}' at line {1}: {2}. Rewrite the expected value by hand.", MessageText.EscapeLineBreaks(fullPath), error.Line, error.Reason));

        var (from, to) = LineRange(journal.Shifts, site.LineNumber);
        var bodies = string.IsNullOrEmpty(site.MemberName) ? [] : InlineSnapshotLocator.FindMemberBodies(text, tokens, site.MemberName);
        var calls = InlineSnapshotLocator.FindCalls(text, tokens, site.MethodName, 0, tokens.Count - 1)
            .FindAll(call => call.Line >= from && call.Line <= to && InBodies(tokens, bodies, call));

        var expected = site.ExpectedExpression is null ? null : InlineSnapshotLocator.WithLineFeeds(site.ExpectedExpression);
        var targets = calls.FindAll(call => string.Equals(Argument(text, call), expected, StringComparison.Ordinal));
        if (targets.Count > 1)
            throw new InvalidOperationException(Format("Accept mode cannot tell which call to {0} to rewrite at {1}: {2} calls on that line hold the same expected value. Put each call on its own line.", site.MethodName, Where(site), targets.Count));
        if (targets.Count is 1)
            return (Finding.Target, targets[0]);

        var upToDate = calls.FindAll(call => call.Kind is InlineArgumentKind.Literal
            && string.Equals(Argument(text, call), InlineSnapshotLocator.WithLineFeeds(LiteralFor(text, call, value)), StringComparison.Ordinal));
        if (upToDate.Count is 1)
            return (Finding.UpToDate, upToDate[0]);

        throw NotFound(text, calls, site);
    }

    /// <summary>Returns the lines the call's method name can be on now: the recorded line moved by the rewrites on lines
    /// above it, up to the line it is on when every rewrite earlier on its own line added lines.</summary>
    /// <param name="shifts">The rewrites of the run.</param>
    /// <param name="recordedLine">The recorded line.</param>
    /// <returns>The first and last line.</returns>
    private static (int From, int To) LineRange(List<(int Line, int Delta)> shifts, int recordedLine)
    {
        var from = recordedLine;
        var sameLine = 0;
        foreach (var (line, delta) in shifts)
        {
            if (line < recordedLine)
                from += delta;
            else if (line == recordedLine)
                sameLine += Math.Max(0, delta);
        }

        return (from, from + sameLine);
    }

    /// <summary>Returns whether a call is inside one of the calling member's bodies, or there are none to check (a
    /// constructor, a property, top-level statements).</summary>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="bodies">The token ranges of the member's bodies.</param>
    /// <param name="call">The call.</param>
    /// <returns><see langword="true"/> when the call can be the member's.</returns>
    private static bool InBodies(IReadOnlyList<CSharpToken> tokens, List<(int First, int Last)> bodies, InlineCall call)
        => bodies.Count is 0 || bodies.Exists(body => tokens[body.First].Start <= call.NameStart && call.NameStart < tokens[body.Last].End);

    /// <summary>Returns the refusal for a call that was not found: the call holds a third value (one call where it
    /// should be, with another literal), or none is there.</summary>
    /// <param name="text">The source.</param>
    /// <param name="calls">The calls where the call should be.</param>
    /// <param name="site">The call's site.</param>
    /// <returns>The exception.</returns>
    private static InvalidOperationException NotFound(string text, List<InlineCall> calls, InlineSnapshotSite site)
    {
        if (calls is [{ Kind: InlineArgumentKind.Literal } only])
            return new InvalidOperationException(Format("Accept mode cannot rewrite the call to {0} at {1}: the call holds {2} instead, written by another test process (such as the run of another target framework) with a different value. Content that differs per target framework or per [Arguments] row cannot be one inline snapshot: give each value its own call, or use MatchesSnapshot(), which names a baseline per row and can take a name per framework.", site.MethodName, Where(site), FirstLine(Argument(text, only))));

        return new InvalidOperationException(Format("Accept mode cannot find the call to {0} at {1} whose expected value is {2}: the source file does not hold it where the build recorded it. Rebuild and run with SNAPSHOT_ACCEPT=1 again.", site.MethodName, Where(site), FirstLine(site.ExpectedExpression)));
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

    /// <summary>Returns the key of a call for <see cref="ReachedValues"/>: its recorded path, line and expected
    /// expression.</summary>
    /// <param name="site">The call's site.</param>
    /// <returns>The key.</returns>
    private static string Key(InlineSnapshotSite site)
        => string.Join('\n', site.FilePath, site.LineNumber.ToString(CultureInfo.InvariantCulture), site.ExpectedExpression ?? "\0");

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
