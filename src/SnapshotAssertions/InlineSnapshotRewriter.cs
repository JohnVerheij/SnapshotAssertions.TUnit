using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// Accept mode for inline snapshots: finds the call in its source file and writes the value into its literal, one
/// rewrite of a file at a time across test processes. The file is trusted only when it is the text this build compiled
/// (its checksum in the test assembly's PDB, <see cref="CompiledSourceChecksums"/>) or that text as accept mode rewrote it
/// for this build (<see cref="InlineRewriteJournal"/>); the recorded line is then moved by every rewrite above it,
/// whichever process made it. A file that cannot be trusted is refused for a write and not checked for a matching value.
/// Keeps, for the life of the process, the value each call was reached with, so that a call reached with a second value
/// is refused.
/// </summary>
internal static class InlineSnapshotRewriter
{
    /// <summary>The prefix of a source file's lock file name.</summary>
    private const string LockPrefix = "source-";

    /// <summary>The longest expression shown in a refusal.</summary>
    private const int ShownExpressionLength = 60;

    /// <summary>The message for a source file that is not valid text in its encoding.</summary>
    private const string InvalidTextMessage = "The source file '{0}' is not valid {1} text, so accept mode cannot rewrite its inline snapshot. A source file is read as UTF-8, or as UTF-16 or UTF-32 when it starts with that byte order mark.";

    /// <summary>Per call (recorded path, line and expected expression, compared ordinally): the value it was reached
    /// with in accept mode.</summary>
    private static readonly ConcurrentDictionary<string, string> ReachedValues = new(StringComparer.Ordinal);

    /// <summary>What locating a call found.</summary>
    private enum Finding
    {
        /// <summary>No call: see the problem.</summary>
        None,

        /// <summary>The call, holding the expected expression the build recorded.</summary>
        Target,

        /// <summary>The call, already holding the value.</summary>
        UpToDate,
    }

    /// <summary>
    /// Writes a value into the call's literal, finds it written there, or, for a value that matched the compiled
    /// expected value, checks that the call still holds it and records that it passed.
    /// </summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value, in the form written for the options.</param>
    /// <param name="options">The options, to compare values.</param>
    /// <param name="matched">Whether the value matched the compiled expected value.</param>
    /// <param name="baseDirectory">The folder to search up from for a mapped source path.</param>
    /// <param name="cancellationToken">A token to cancel the wait and the write.</param>
    /// <returns>A matched or accepted result.</returns>
    /// <exception cref="InvalidOperationException">The call cannot be rewritten.</exception>
    /// <exception cref="IOException">The source file is a symbolic link, or cannot be read or replaced.</exception>
    internal static Task<InlineSnapshotResult> AcceptAsync(
        InlineSnapshotSite site, string value, SnapshotOptions options, bool matched, string baseDirectory, CancellationToken cancellationToken)
    {
        if (ReachedBefore(site, value, options, matched) is { } earlier)
            return Task.FromResult(earlier);

        var fullPath = Writable(site, baseDirectory, refuse: !matched);
        if (fullPath is null)
            return Task.FromResult(Remember(site, value, InlineSnapshotResult.Matched(site)));

        return ExclusiveFileGate.RunAsync(
            fullPath, LockPrefix, () => RewriteAsync(site, value, options, matched, fullPath, cancellationToken), cancellationToken);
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

    /// <summary>Remembers the value a call was reached with, and returns the result.</summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value.</param>
    /// <param name="result">The result.</param>
    /// <returns><paramref name="result"/>.</returns>
    private static InlineSnapshotResult Remember(InlineSnapshotSite site, string value, InlineSnapshotResult result)
    {
        ReachedValues[Key(site)] = value;
        return result;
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

    /// <summary>Reads the file, finds the call, and writes the value or records the match, under the file's gate.</summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value.</param>
    /// <param name="options">The options.</param>
    /// <param name="matched">Whether the value matched the compiled expected value.</param>
    /// <param name="fullPath">The source file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A matched or accepted result.</returns>
    private static async Task<InlineSnapshotResult> RewriteAsync(
        InlineSnapshotSite site, string value, SnapshotOptions options, bool matched, string fullPath, CancellationToken cancellationToken)
    {
        if (ReachedBefore(site, value, options, matched) is { } earlier)
            return earlier;

        var state = await TrustedStateAsync(site, fullPath, refuse: !matched, cancellationToken).ConfigureAwait(false);
        if (state is not { } trusted)
            return Remember(site, value, InlineSnapshotResult.Matched(site));

        var (document, journal, journalPath) = trusted;
        var located = Locate(document.Text, fullPath, site, value, journal);
        if (matched)
            return await KeepAsync(site, value, located, journal, journalPath, cancellationToken).ConfigureAwait(false);
        if (located.Problem is not null)
            throw new InvalidOperationException(located.Problem);
        if (located.Finding is Finding.Target)
            await WriteAsync(site, value, document, located.Call, journal, journalPath, cancellationToken).ConfigureAwait(false);

        return Remember(site, value, InlineSnapshotResult.Accepted(site));
    }

    /// <summary>
    /// Records that a call passed with its compiled value, so that no process of this build rewrites it with another
    /// one. A call that holds a third value is refused; one that cannot be found or told apart is not checked.
    /// </summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value.</param>
    /// <param name="located">What locating found.</param>
    /// <param name="journal">The journal.</param>
    /// <param name="journalPath">The journal file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A matched result.</returns>
    /// <exception cref="InvalidOperationException">The call holds a value another process wrote.</exception>
    private static async Task<InlineSnapshotResult> KeepAsync(
        InlineSnapshotSite site, string value, Located located, InlineRewriteJournal journal, string journalPath, CancellationToken cancellationToken)
    {
        if (located.ThirdValue)
            throw new InvalidOperationException(located.Problem);
        if (located.Finding is not Finding.None && journal.Kept.Add(InlineRewriteJournal.CallKey(site.LineNumber, site.ExpectedExpression)))
            await journal.WriteAsync(journalPath, cancellationToken).ConfigureAwait(false);

        return Remember(site, value, InlineSnapshotResult.Matched(site));
    }

    /// <summary>Writes the value into the call, unless another process passed the call with its compiled value, and
    /// records the rewrite in the journal.</summary>
    /// <param name="site">The call.</param>
    /// <param name="value">The value.</param>
    /// <param name="document">The source file as read.</param>
    /// <param name="call">The call.</param>
    /// <param name="journal">The journal.</param>
    /// <param name="journalPath">The journal file.</param>
    /// <param name="cancellationToken">A token to cancel the source write.</param>
    /// <returns>A task that completes when the file and the journal are written.</returns>
    /// <exception cref="InvalidOperationException">Another process passed the call with its compiled value.</exception>
    private static async Task WriteAsync(
        InlineSnapshotSite site, string value, DocumentText document, InlineCall call, InlineRewriteJournal journal, string journalPath, CancellationToken cancellationToken)
    {
        if (journal.Kept.Contains(InlineRewriteJournal.CallKey(site.LineNumber, site.ExpectedExpression)))
            throw new InvalidOperationException(Format("Accept mode cannot rewrite the call to {0} at {1}: another test process (such as the run of another target framework) passed it with its current value in this run. Content that differs per target framework or per [Arguments] row cannot be one inline snapshot: give each value its own call, or use MatchesSnapshot(), which names a baseline per row and can take a name per framework.", site.MethodName, Where(site)));

        var text = document.Text;
        var literal = LiteralFor(text, call, value);
        var old = text.Substring(call.ArgumentStart, call.ArgumentLength);
        var bytes = document.ReplaceSpan(call.ArgumentStart, call.ArgumentLength, literal);
        await DocumentBlockEvaluator.WriteAtomicAsync(document.Path, bytes, cancellationToken).ConfigureAwait(false);

        // The source file is written: the journal must follow it, whatever the test's token says now, or the file would
        // be refused for the rest of the run.
        journal.Shifts.Add((site.LineNumber, LineBreaks(literal) - LineBreaks(old)));
        journal.Checksum = CompiledSourceChecksums.Of(bytes);
        await journal.WriteAsync(journalPath, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the source file and returns it with the journal that moves the recorded lines to it: the journal of this
    /// build's compiled text when the file is as its last rewrite left it, or a new one when the file is the compiled
    /// text itself.
    /// </summary>
    /// <param name="site">The call, for a refusal.</param>
    /// <param name="fullPath">The source file.</param>
    /// <param name="refuse">Whether a file that cannot be trusted is refused; otherwise (a matching value) nothing is
    /// returned.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The file, the journal and the journal's path, or <see langword="null"/> when the file cannot be trusted
    /// and is not refused.</returns>
    /// <exception cref="InvalidOperationException">The file cannot be trusted.</exception>
    /// <exception cref="InvalidDataException">The file is not valid text in its encoding.</exception>
    private static async Task<(DocumentText Document, InlineRewriteJournal Journal, string JournalPath)?> TrustedStateAsync(
        InlineSnapshotSite site, string fullPath, bool refuse, CancellationToken cancellationToken)
    {
        DocumentText document;
        try
        {
            document = await DocumentText.ReadAsync(fullPath, cancellationToken, InvalidTextMessage).ConfigureAwait(false);
        }
        catch (InvalidDataException) when (!refuse)
        {
            return null;
        }

        var journalPath = JournalPath(fullPath);
        var compiled = await CompiledSourceChecksums.FindAsync(site.FilePath, cancellationToken).ConfigureAwait(false);
        string problem;
        if (compiled is not null)
        {
            var current = CompiledSourceChecksums.Of(document.Bytes);
            var journal = await InlineRewriteJournal.ReadAsync(journalPath, cancellationToken).ConfigureAwait(false);
            if (journal is not null && string.Equals(journal.BaseChecksum, compiled, StringComparison.Ordinal) && string.Equals(journal.Checksum, current, StringComparison.Ordinal))
                return (document, journal, journalPath);
            if (string.Equals(current, compiled, StringComparison.Ordinal))
                return (document, new InlineRewriteJournal(compiled, current), journalPath);

            problem = "Accept mode cannot rewrite the inline snapshot at {0}: the source file is not the text this build compiled (its checksum in the test assembly's PDB differs), nor that text as accept mode rewrote it for this build. Rebuild and run with SNAPSHOT_ACCEPT=1 again.";
        }
        else
        {
            problem = "Accept mode cannot rewrite the inline snapshot at {0}: no PDB next to the test assembly records a checksum for its source file, so accept mode cannot tell whether the file is the text this build compiled. Accept mode needs a portable PDB (DebugType portable or embedded, the default).";
        }

        return refuse ? throw new InvalidOperationException(Format(problem, Where(site))) : null;
    }

    /// <summary>Returns the path of a source file's journal: next to its lock file, named after a hash of the exact full
    /// path, so that paths that differ only in case (different files on a case-sensitive file system) have their own.</summary>
    /// <param name="fullPath">The source file.</param>
    /// <returns>The journal's path.</returns>
    private static string JournalPath(string fullPath)
        => Path.Combine(
            Path.GetDirectoryName(ExclusiveFileGate.LockFilePath(fullPath, LockPrefix))!,
            LockPrefix + CompiledSourceChecksums.Of(MemoryMarshal.AsBytes(fullPath.AsSpan()))[..32] + ".journal");

    /// <summary>Finds the call on its recorded line, moved by the journal's rewrites above it (and, on the same line,
    /// before it), in the calling member.</summary>
    /// <param name="text">The source.</param>
    /// <param name="fullPath">The source file, for a refusal.</param>
    /// <param name="site">The call's site.</param>
    /// <param name="value">The value.</param>
    /// <param name="journal">The journal.</param>
    /// <returns>The call, holding the recorded expected expression or the value, or the problem.</returns>
    private static Located Locate(string text, string fullPath, InlineSnapshotSite site, string value, InlineRewriteJournal journal)
    {
        if (!CSharpSourceScanner.TryScan(text, out var tokens, out var error))
            return Located.Refused(Format("Accept mode cannot read the C# source of '{0}' at line {1}: {2}. Rewrite the expected value by hand.", MessageText.EscapeLineBreaks(fullPath), error.Line, error.Reason));

        var (from, to) = LineRange(journal.Shifts, site.LineNumber);
        var bodies = string.IsNullOrEmpty(site.MemberName) ? [] : InlineSnapshotLocator.FindMemberBodies(text, tokens, site.MemberName);
        var calls = InlineSnapshotLocator.FindCalls(text, tokens, site.MethodName, 0, tokens.Count - 1)
            .FindAll(call => call.Line >= from && call.Line <= to && InBodies(tokens, bodies, call));

        var expected = site.ExpectedExpression is null ? null : InlineSnapshotLocator.WithLineFeeds(site.ExpectedExpression);
        var targets = calls.FindAll(call => string.Equals(Argument(text, call), expected, StringComparison.Ordinal));
        if (targets.Count > 1)
            return Located.Refused(Format("Accept mode cannot tell which call to {0} to rewrite at {1}: {2} calls on that line hold the same expected value. Put each call on its own line.", site.MethodName, Where(site), targets.Count));
        if (targets.Count is 1)
            return new Located(Finding.Target, targets[0], Problem: null, ThirdValue: false);

        var upToDate = calls.FindAll(call => call.Kind is InlineArgumentKind.Literal
            && string.Equals(Argument(text, call), InlineSnapshotLocator.WithLineFeeds(LiteralFor(text, call, value)), StringComparison.Ordinal));
        if (upToDate.Count is 1)
            return new Located(Finding.UpToDate, upToDate[0], Problem: null, ThirdValue: false);

        return NotFound(text, calls, site);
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

    /// <summary>Returns the problem for a call that was not found: the call holds a third value (one call where it
    /// should be, with another literal), or none is there.</summary>
    /// <param name="text">The source.</param>
    /// <param name="calls">The calls where the call should be.</param>
    /// <param name="site">The call's site.</param>
    /// <returns>The problem.</returns>
    private static Located NotFound(string text, List<InlineCall> calls, InlineSnapshotSite site)
    {
        if (calls is [{ Kind: InlineArgumentKind.Literal } only])
        {
            var message = Format("Accept mode cannot rewrite the call to {0} at {1}: the call holds {2} instead, written by another test process (such as the run of another target framework) with a different value. Content that differs per target framework or per [Arguments] row cannot be one inline snapshot: give each value its own call, or use MatchesSnapshot(), which names a baseline per row and can take a name per framework.", site.MethodName, Where(site), FirstLine(Argument(text, only)));
            return new Located(Finding.None, default, message, ThirdValue: true);
        }

        return Located.Refused(Format("Accept mode cannot find the call to {0} at {1} whose expected value is {2}: the source file does not hold it where the build recorded it. Rebuild and run with SNAPSHOT_ACCEPT=1 again.", site.MethodName, Where(site), FirstLine(site.ExpectedExpression)));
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

    /// <summary>What locating a call found.</summary>
    /// <param name="Finding">The call's state, or none.</param>
    /// <param name="Call">The call, when found.</param>
    /// <param name="Problem">Why no call was found, or <see langword="null"/>.</param>
    /// <param name="ThirdValue">Whether the call was found holding a value another process wrote.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Located(Finding Finding, InlineCall Call, string? Problem, bool ThirdValue)
    {
        /// <summary>Returns a result with a problem.</summary>
        /// <param name="problem">The problem.</param>
        /// <returns>The result.</returns>
        internal static Located Refused(string problem) => new(Finding.None, default, problem, ThirdValue: false);
    }
}
