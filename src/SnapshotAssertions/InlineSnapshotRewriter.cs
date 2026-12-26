using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// Accept mode for inline snapshots: finds the call in its source file and writes the value into its literal, one
/// rewrite of a file at a time across test processes. The file is trusted only when it is the text this build compiled
/// (its checksum in the test assembly's PDB, <see cref="CompiledSourceChecksums"/>) or that text as accept mode rewrote it
/// for this build (<see cref="InlineRewriteJournal"/>). A call is found in the compiled text, where its recorded line and
/// expected expression are exact, by its place among the calls of the method; the call at that place in the file is the
/// one, as a rewrite never adds or removes a call. A file that cannot be trusted is refused for a write and not checked
/// for a matching value. Keeps, for the life of the process, the value each call was reached with, so that a call reached
/// with a second value is refused.
/// </summary>
internal static class InlineSnapshotRewriter
{
    /// <summary>The prefix of a source file's journal file name.</summary>
    private const string JournalPrefix = "source-";

    /// <summary>The longest expression shown in a refusal.</summary>
    private const int ShownExpressionLength = 60;

    /// <summary>The message for a source file that is not valid text in its encoding.</summary>
    private const string InvalidTextMessage = "The source file '{0}' is not valid {1} text, so accept mode cannot rewrite its inline snapshot. A source file is read as UTF-8, or as UTF-16 or UTF-32 when it starts with that byte order mark.";

    /// <summary>The refusal for a file no PDB records.</summary>
    private const string NoChecksumMessage = "Accept mode cannot rewrite the inline snapshot at {0}: the test assembly has no portable PDB, or no PDB in its folder records a checksum for the source file (DebugType none, a Windows PDB, a native or single-file test host, or a PDB that could not be read), so accept mode cannot tell whether the file is the text this build compiled. Accept mode needs a portable PDB (DebugType portable or embedded, the default).";

    /// <summary>The refusals for a file the PDBs record without a usable checksum.</summary>
    private static readonly Dictionary<RecordedChecksumState, string> UnusableChecksumMessages = new()
    {
        [RecordedChecksumState.OtherAlgorithm] = "Accept mode cannot rewrite the inline snapshot at {0}: the test assembly's PDB records the source file's checksum with an algorithm other than SHA-256 (ChecksumAlgorithm), so accept mode cannot tell whether the file is the text this build compiled. Accept mode needs SHA-256, the default.",
        [RecordedChecksumState.Conflicting] = "Accept mode cannot rewrite the inline snapshot at {0}: two PDBs in the test assembly's folder record different checksums for the source file (two libraries that compile one linked file from different texts, such as a stale copy of one), so accept mode cannot tell which text this build compiled. Rebuild (a clean build removes stale files) and run again.",
    };

    /// <summary>Per call (method name, recorded path, line, calling member and expected expression, compared ordinally):
    /// the value it was reached with in accept mode.</summary>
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
    /// expected value, checks that the call still holds it.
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
    internal static async Task<InlineSnapshotResult> AcceptAsync(
        InlineSnapshotSite site, string value, SnapshotOptions options, bool matched, string baseDirectory, CancellationToken cancellationToken)
    {
        if (ReachedBefore(site, value, options, matched) is { } earlier)
            return earlier;

        var fullPath = await WritableAsync(site, baseDirectory, refuse: !matched, cancellationToken).ConfigureAwait(false);
        if (fullPath is null)
            return Remember(site, value, InlineSnapshotResult.Matched(site));

        return await ExclusiveFileGate.RunAsync(
            fullPath, file => RewriteAsync(site, value, options, matched, file, cancellationToken), cancellationToken).ConfigureAwait(false);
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
        // The same value, normalized as the options say; not AreEqual, under which a Forbidden trailing newline makes
        // a value unequal to itself.
        if (!string.Equals(SnapshotComparer.Normalize(value, options), SnapshotComparer.Normalize(earlier, options), StringComparison.Ordinal))
            throw new InvalidOperationException(Format("The inline snapshot at {0} was reached with two different values in this test process (a test with several [Arguments] rows, a loop, or a helper shared by tests). An inline snapshot holds one value: give each value its own call, or use MatchesSnapshot(), which names a baseline per row.", Where(site)));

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
    /// <param name="cancellationToken">A token to cancel the search for the source file.</param>
    /// <returns>The full path of the source file, or <see langword="null"/> when a matching value cannot be
    /// checked.</returns>
    /// <exception cref="InvalidOperationException">The call cannot be rewritten.</exception>
    /// <exception cref="IOException">The source file is a symbolic link.</exception>
    private static async Task<string?> WritableAsync(InlineSnapshotSite site, string baseDirectory, bool refuse, CancellationToken cancellationToken)
    {
        var problem = Unwritable(site);
        var looks = refuse ? FileLookup.Looks : 1;
        var fullPath = problem is null
            ? await FileLookup.FindAsync(() => Task.FromResult(SourcePathResolver.Resolve(site.FilePath, baseDirectory)), looks, cancellationToken).ConfigureAwait(false)
            : null;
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

    /// <summary>Reads the file, finds the call, and writes the value or checks the match, under the file's gate.</summary>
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
        if (state is null)
            return Remember(site, value, InlineSnapshotResult.Matched(site));

        var located = Locate(state, fullPath, site, value);
        if (matched)
        {
            // A matching value is checked, not recorded in the journal: a call that another process gave a different value
            // is refused; one that cannot be found or told apart is not checked, and not remembered either, so that a
            // call it cannot be told apart from gets that refusal rather than one about two values.
            if (located.ThirdValue)
                throw new InvalidOperationException(located.Problem);
            return located.Problem is null ? Remember(site, value, InlineSnapshotResult.Matched(site)) : InlineSnapshotResult.Matched(site);
        }

        if (located.Problem is not null)
            throw new InvalidOperationException(located.Problem);
        if (located.Finding is Finding.Target)
            await WriteAsync(value, located, state, cancellationToken).ConfigureAwait(false);

        return Remember(site, value, InlineSnapshotResult.Accepted(site));
    }

    /// <summary>Writes the value into the call and records the rewrite in the journal: for a new journal the copy of the
    /// compiled text first, then the file, then the journal.</summary>
    /// <param name="value">The value.</param>
    /// <param name="located">The call and its place.</param>
    /// <param name="state">The source file and its journal.</param>
    /// <param name="cancellationToken">A token to cancel the source write.</param>
    /// <returns>A task that completes when the file and the journal are written.</returns>
    private static async Task WriteAsync(string value, Located located, TrustedState state, CancellationToken cancellationToken)
    {
        await state.Journal.WriteBaseAsync(state.JournalFile, state.CompiledBytes, cancellationToken).ConfigureAwait(false);
        var document = state.Document;
        var call = located.Call;
        var literal = LiteralFor(document.Text, call, value);
        var bytes = document.ReplaceSpan(call.ArgumentStart, call.ArgumentLength, literal);
        await AtomicFile.WriteAsync(document.Path, bytes, document.Bytes, cancellationToken).ConfigureAwait(false);

        // The source file is written: the journal must follow it, whatever the test's token says now, or the file would
        // be refused for the rest of the run.
        state.Journal.Checksum = CompiledSourceChecksums.Of(bytes);
        await state.Journal.WriteAsync(state.JournalFile, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the source file and returns it with the compiled text and the journal: the journal of this build's compiled
    /// text when the file is as its last rewrite left it (with the copy of the compiled text kept next to it), or a new
    /// one when the file is the compiled text itself.
    /// </summary>
    /// <param name="site">The call, for a refusal.</param>
    /// <param name="fullPath">The source file.</param>
    /// <param name="refuse">Whether a file that cannot be trusted is refused; otherwise (a matching value) nothing is
    /// returned.</param>
    /// <param name="cancellationToken">A token to cancel the reads.</param>
    /// <returns>The trusted state, or <see langword="null"/> when the file cannot be trusted and is not refused.</returns>
    /// <exception cref="InvalidOperationException">The file cannot be trusted.</exception>
    /// <exception cref="InvalidDataException">The file is not valid text in its encoding.</exception>
    private static async Task<TrustedState?> TrustedStateAsync(InlineSnapshotSite site, string fullPath, bool refuse, CancellationToken cancellationToken)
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

        var journalPath = JournalPath(await ExclusiveFileGate.LockFolderAsync(cancellationToken).ConfigureAwait(false), fullPath);
        var recorded = await CompiledSourceChecksums.FindAsync(site.FilePath, cancellationToken).ConfigureAwait(false);
        var problem = recorded is { State: RecordedChecksumState.Sha256 } compiled
            ? await FromJournalAsync(document, compiled.Value, journalPath, cancellationToken).ConfigureAwait(false)
            : Untrusted(recorded);
        if (problem.State is { } state)
            return state;

        return refuse ? throw new InvalidOperationException(Format(problem.Message!, Where(site))) : null;
    }

    /// <summary>Returns the trusted state of a file with a compiled checksum: the file as the compiled text, or as the
    /// journal of the compiled text says accept mode left it.</summary>
    /// <param name="document">The file.</param>
    /// <param name="compiled">The compiled checksum.</param>
    /// <param name="journalPath">The journal file.</param>
    /// <param name="cancellationToken">A token to cancel the reads.</param>
    /// <returns>The state, or the refusal.</returns>
    private static async Task<(TrustedState? State, string? Message)> FromJournalAsync(DocumentText document, string compiled, string journalPath, CancellationToken cancellationToken)
    {
        var current = CompiledSourceChecksums.Of(document.Bytes);
        if (string.Equals(current, compiled, StringComparison.Ordinal))
            return (new TrustedState(document, document.Text, document.Bytes, new InlineRewriteJournal(compiled, current, isNew: true), journalPath), null);

        var journal = await InlineRewriteJournal.ReadAsync(journalPath, cancellationToken).ConfigureAwait(false);
        var described = journal is not null
            && string.Equals(journal.BaseChecksum, compiled, StringComparison.Ordinal)
            && string.Equals(journal.Checksum, current, StringComparison.Ordinal);
        var compiledText = described ? await CompiledCopyAsync(journalPath, compiled, cancellationToken).ConfigureAwait(false) : null;
        return compiledText is null
            ? (null, "Accept mode cannot rewrite the inline snapshot at {0}: the source file is not the text this build compiled (its checksum in the test assembly's PDB differs), nor that text as accept mode rewrote it for this build. Rebuild and run with SNAPSHOT_ACCEPT=1 again.")
            : (new TrustedState(document, compiledText.Text, compiledText.Bytes, journal!, journalPath), null);
    }

    /// <summary>Reads the copy of the compiled text kept next to a journal, when it is there and has the compiled
    /// checksum.</summary>
    /// <param name="journalPath">The journal file.</param>
    /// <param name="compiled">The compiled checksum.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The compiled text, or <see langword="null"/>.</returns>
    private static async Task<DocumentText?> CompiledCopyAsync(string journalPath, string compiled, CancellationToken cancellationToken)
    {
        var basePath = InlineRewriteJournal.BasePath(journalPath);
        if (!File.Exists(basePath))
            return null;

        var bytes = await BaselineReader.ReadAllBytesSharedAsync(basePath, cancellationToken).ConfigureAwait(false);
        return string.Equals(CompiledSourceChecksums.Of(bytes), compiled, StringComparison.Ordinal)
            ? DocumentText.Decode(bytes, basePath, InvalidTextMessage)
            : null;
    }

    /// <summary>Returns the refusal for a file without a usable compiled checksum.</summary>
    /// <param name="recorded">What the PDBs record, or <see langword="null"/> for nothing.</param>
    /// <returns>No state, and the refusal.</returns>
    private static (TrustedState? State, string? Message) Untrusted(RecordedChecksum? recorded)
        => (null, recorded is { } unusable ? UnusableChecksumMessages[unusable.State] : NoChecksumMessage);

    /// <summary>Returns the path of a source file's journal: next to its lock file, named after a hash of the file's
    /// exact key (<see cref="ExclusiveFileGate.LockKey"/>), so that one file reached through two folder paths has one
    /// journal, and paths that differ only in case (different files on a case-sensitive file system) have their own.</summary>
    /// <param name="lockFolder">The lock folder.</param>
    /// <param name="fullPath">The source file.</param>
    /// <returns>The journal's path.</returns>
    internal static string JournalPath(string lockFolder, string fullPath)
        => Path.Combine(
            lockFolder,
            JournalPrefix + CompiledSourceChecksums.Of(MemoryMarshal.AsBytes(ExclusiveFileGate.LockKey(fullPath).AsSpan()))[..32] + ".journal");

    /// <summary>
    /// Finds the call: in the compiled text, the one call of the method on its recorded line, in the calling member, with
    /// its recorded expected expression; then, in the file, the call at the same place among the calls of the method.
    /// </summary>
    /// <param name="state">The file, the compiled text and the journal.</param>
    /// <param name="fullPath">The source file, for a refusal.</param>
    /// <param name="site">The call's site.</param>
    /// <param name="value">The value.</param>
    /// <returns>The call, holding the recorded expected expression or the value, or the problem.</returns>
    private static Located Locate(TrustedState state, string fullPath, InlineSnapshotSite site, string value)
    {
        var compiledCalls = CallsOf(state.CompiledText, site, out var compiledTokens, out var renumbersLines);
        var calls = CallsOf(state.Document.Text, site, out _, out _);
        if (compiledCalls is null || calls is null)
            return Located.Refused(Format("Accept mode cannot read the C# source of '{0}': {1}. Rewrite the expected value by hand.", MessageText.EscapeLineBreaks(fullPath), ScanProblem(state.CompiledText, state.Document.Text)));

        var hidden = HiddenCallProblem(state.CompiledText, compiledTokens!, renumbersLines, site);
        if (hidden is not null)
            return Located.Refused(hidden);

        var expected = site.ExpectedExpression is null ? null : InlineSnapshotLocator.WithLineFeeds(site.ExpectedExpression);
        var places = Places(state.CompiledText, compiledTokens!, compiledCalls, site, expected);
        if (places.Count > 1)
            return Located.Refused(Format("Accept mode cannot tell which call to {0} to rewrite at {1}: {2} calls on that line hold the same expected value. Put each call on its own line.", site.MethodName, Where(site), places.Count));
        if (places.Count is 0 || calls.Count != compiledCalls.Count)
            return Located.Refused(Format("Accept mode cannot find the call to {0} at {1} whose expected value is {2}: the call is in a form accept mode cannot read (such as the method called as a static method, or a member body the scanner cannot follow). Write the expected value by hand.", site.MethodName, Where(site), FirstLine(site.ExpectedExpression)));

        return Judge(state.Document.Text, calls[places[0]], site, value, expected);
    }

    /// <summary>Returns the places, among the calls of the method in the compiled text, of the calls on the recorded line
    /// with the recorded expected expression; when there are several, of those in the calling member's bodies, if any is.
    /// The member only tells such calls apart: a call in a property or a constructor has no body the scanner finds.</summary>
    /// <param name="compiledText">The compiled text.</param>
    /// <param name="tokens">Its tokens.</param>
    /// <param name="calls">Its calls of the method.</param>
    /// <param name="site">The call's site.</param>
    /// <param name="expected">The recorded expected expression with line feeds, or <see langword="null"/>.</param>
    /// <returns>The places.</returns>
    private static List<int> Places(string compiledText, IReadOnlyList<CSharpToken> tokens, List<InlineCall> calls, InlineSnapshotSite site, string? expected)
    {
        var places = new List<int>();
        for (var i = 0; i < calls.Count; i++)
        {
            if (calls[i].Line == site.LineNumber && string.Equals(Argument(compiledText, calls[i]), expected, StringComparison.Ordinal))
                places.Add(i);
        }

        if (places.Count < 2 || string.IsNullOrEmpty(site.MemberName))
            return places;

        var bodies = InlineSnapshotLocator.FindMemberBodies(compiledText, tokens, site.MemberName);
        var inMember = places.FindAll(place => InBodies(tokens, bodies, calls[place]));
        return inMember.Count > 0 ? inMember : places;
    }

    /// <summary>Returns what the call at its place in the file holds: the recorded expected expression, the value, or a
    /// third value.</summary>
    /// <param name="text">The file's text.</param>
    /// <param name="call">The call at the place.</param>
    /// <param name="site">The call's site.</param>
    /// <param name="value">The value.</param>
    /// <param name="expected">The recorded expected expression with line feeds, or <see langword="null"/>.</param>
    /// <returns>What locating found.</returns>
    private static Located Judge(string text, InlineCall call, InlineSnapshotSite site, string value, string? expected)
    {
        var argument = Argument(text, call);
        if (string.Equals(argument, expected, StringComparison.Ordinal))
            return new Located(Finding.Target, call, Problem: null, ThirdValue: false);
        if (call.Kind is InlineArgumentKind.Literal && string.Equals(argument, InlineSnapshotLocator.WithLineFeeds(LiteralFor(text, call, value)), StringComparison.Ordinal))
            return new Located(Finding.UpToDate, call, Problem: null, ThirdValue: false);

        var message = Format("Accept mode cannot rewrite the call to {0} at {1}: the call holds {2} instead, written by another test process of this build (such as the run of another target framework, or an earlier accepting run without a rebuild) with a different value. Content that differs per target framework or per [Arguments] row cannot be one inline snapshot: give each value its own call, or use MatchesSnapshot(), which names a baseline per row and can take a name per framework. If an earlier accepting run wrote it, rebuild and run again.", site.MethodName, Where(site), FirstLine(argument));
        return new Located(Finding.None, call, message, ThirdValue: true);
    }

    /// <summary>
    /// Returns why the recorded line cannot be trusted to tell the call apart, or <see langword="null"/>: a <c>#line</c>
    /// directive that renumbers lines (the compiler records the renumbered line, the scanner counts the file's lines),
    /// or the method's name inside an interpolated string on the recorded line (the scanner does not look into a hole, so
    /// a call there would leave another call on the line as the only one).
    /// </summary>
    /// <param name="compiledText">The compiled text.</param>
    /// <param name="tokens">Its tokens.</param>
    /// <param name="renumbersLines">Whether the compiled text has a <c>#line</c> directive that renumbers its lines.</param>
    /// <param name="site">The call's site.</param>
    /// <returns>The problem, or <see langword="null"/>.</returns>
    private static string? HiddenCallProblem(string compiledText, IReadOnlyList<CSharpToken> tokens, bool renumbersLines, InlineSnapshotSite site)
    {
        if (renumbersLines)
            return Format("Accept mode cannot rewrite the call to {0} at {1}: the file has a #line directive that renumbers its lines, so the line the compiler recorded is not a line of the file. Write the expected value by hand.", site.MethodName, Where(site));

        foreach (var token in tokens)
        {
            if (token.Kind is not CSharpTokenKind.InterpolatedString || token.Line > site.LineNumber)
                continue;

            if (NameOnLine(compiledText.AsSpan(token.Start, token.Length), token.Line, site))
                return Format("Accept mode cannot rewrite the call to {0} at {1}: an interpolated string on that line holds {0}, and accept mode does not look into an interpolation hole, so it cannot tell a call there from the others. Move the call out of the interpolated string, or write the expected value by hand.", site.MethodName, Where(site));
        }

        return null;
    }

    /// <summary>Returns whether the method's name is in an interpolated string on the recorded line, also with Unicode
    /// escapes in it: the line of each occurrence, counting the line breaks before it as the scanner does, or the line of
    /// the opening parenthesis that follows it (<see cref="ParenthesisLine"/>), which the compiler records for a call split
    /// between its name and the parenthesis.</summary>
    /// <param name="text">The interpolated string.</param>
    /// <param name="line">The line it starts on.</param>
    /// <param name="site">The call's site.</param>
    /// <returns><see langword="true"/> when an occurrence is on the recorded line.</returns>
    internal static bool NameOnLine(ReadOnlySpan<char> text, int line, InlineSnapshotSite site)
    {
        var occurrenceLine = line;
        for (var i = 0; i < text.Length && occurrenceLine <= site.LineNumber; i++)
        {
            if (InlineSnapshotLocator.StartsWithName(text[i..], site.MethodName, out var length)
                && (occurrenceLine == site.LineNumber || ParenthesisLine(text, i + length, occurrenceLine) == site.LineNumber))
            {
                return true;
            }

            if (CSharpSourceScanner.EndsLine(text, i))
                occurrenceLine++;
        }

        return false;
    }

    /// <summary>Returns the line of the opening parenthesis of a call whose name ends at a position: the first character
    /// after it that is not white space, a line end or part of a comment must be <c>(</c>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="start">The position right after the name.</param>
    /// <param name="line">The line at <paramref name="start"/>.</param>
    /// <returns>The line of the parenthesis, or -1 when the name is not followed by one.</returns>
    internal static int ParenthesisLine(ReadOnlySpan<char> text, int start, int line)
    {
        var i = start;
        while (i < text.Length)
        {
            var c = text[i];
            if (c is '(')
                return line;
            if (CSharpSourceScanner.EndsLine(text, i))
            {
                line++;
            }
            else if (!CSharpSourceScanner.IsWhiteSpace(c))
            {
                var end = CommentEnd(text, i, ref line);
                if (end < 0)
                    return -1;
                i = end;
            }

            i++;
        }

        return -1;
    }

    /// <summary>Returns where a comment that starts at a position ends, counting the line ends of a block comment: the
    /// last character of a block comment, or the last one before the line end of a line comment.</summary>
    /// <param name="text">The text.</param>
    /// <param name="start">The position.</param>
    /// <param name="line">The line, raised by the line ends in a block comment.</param>
    /// <returns>The position of the comment's last character, or -1 when no comment starts there.</returns>
    private static int CommentEnd(ReadOnlySpan<char> text, int start, ref int line)
    {
        if (text[start] is not '/' || start + 1 >= text.Length)
            return -1;

        return text[start + 1] switch
        {
            '/' => LineCommentEnd(text, start + 2),
            '*' => BlockCommentEnd(text, start + 2, ref line),
            _ => -1,
        };
    }

    /// <summary>Returns the last position of a line comment: the one before its line end, or the text's last.</summary>
    /// <param name="text">The text.</param>
    /// <param name="i">The position after the comment's <c>//</c>.</param>
    /// <returns>The position.</returns>
    private static int LineCommentEnd(ReadOnlySpan<char> text, int i)
    {
        while (i < text.Length && !CSharpSourceScanner.EndsLine(text, i) && text[i] is not '\r')
            i++;
        return i - 1;
    }

    /// <summary>Returns the position of the <c>/</c> that closes a block comment, or the text's last position when it is
    /// not closed, counting the line ends in it.</summary>
    /// <param name="text">The text.</param>
    /// <param name="i">The position after the comment's <c>/*</c>.</param>
    /// <param name="line">The line, raised by the comment's line ends.</param>
    /// <returns>The position.</returns>
    private static int BlockCommentEnd(ReadOnlySpan<char> text, int i, ref int line)
    {
        while (i + 1 < text.Length && !(text[i] is '*' && text[i + 1] is '/'))
        {
            if (CSharpSourceScanner.EndsLine(text, i))
                line++;
            i++;
        }

        return Math.Min(i + 1, text.Length - 1);
    }

    /// <summary>Returns the calls of the site's method in a text, in source order.</summary>
    /// <param name="text">The text.</param>
    /// <param name="site">The call's site.</param>
    /// <param name="tokens">The text's tokens, or <see langword="null"/> when it cannot be read.</param>
    /// <param name="renumbersLines">Whether the text has a <c>#line</c> directive that renumbers its lines.</param>
    /// <returns>The calls, or <see langword="null"/> when the text cannot be read.</returns>
    private static List<InlineCall>? CallsOf(string text, InlineSnapshotSite site, out IReadOnlyList<CSharpToken>? tokens, out bool renumbersLines)
    {
        if (!CSharpSourceScanner.TryScan(text, out var scanned, out _, out renumbersLines))
        {
            tokens = null;
            return null;
        }

        tokens = scanned;
        return InlineSnapshotLocator.FindCalls(text, scanned, site.MethodName, 0, scanned.Count - 1);
    }

    /// <summary>Returns what the scanner could not read: in the compiled text or the file, with its line.</summary>
    /// <param name="compiledText">The compiled text.</param>
    /// <param name="text">The file's text.</param>
    /// <returns>The problem.</returns>
    private static string ScanProblem(string compiledText, string text)
    {
        if (CSharpSourceScanner.TryScan(compiledText, out _, out var error))
            CSharpSourceScanner.TryScan(text, out _, out error);
        return Format("at line {0}, {1}", error.Line, error.Reason);
    }

    /// <summary>Returns whether a call is inside one of the calling member's bodies.</summary>
    /// <param name="tokens">The text's tokens.</param>
    /// <param name="bodies">The token ranges of the member's bodies.</param>
    /// <param name="call">The call.</param>
    /// <returns><see langword="true"/> when the call can be the member's.</returns>
    private static bool InBodies(IReadOnlyList<CSharpToken> tokens, List<(int First, int Last)> bodies, InlineCall call)
        => bodies.Exists(body => tokens[body.First].Start <= call.NameStart && call.NameStart < tokens[body.Last].End);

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

    /// <summary>Returns the line break for the lines of a literal written at a position: the one that ends its line when
    /// that is a carriage return and line feed, a line feed or a carriage return; else (the last line, or a line that
    /// ends with U+0085, U+2028 or U+2029, which the comparison does not take as a line break) the file's first such
    /// break; a line feed for a file without one.</summary>
    /// <param name="text">The source.</param>
    /// <param name="position">The position.</param>
    /// <returns>The line break.</returns>
    internal static string LineBreakOf(string text, int position)
    {
        var lineEnd = position;
        while (lineEnd < text.Length && !CSharpSourceScanner.IsLineTerminator(text[lineEnd]))
            lineEnd++;
        if (lineEnd >= text.Length || text[lineEnd] is not ('\r' or '\n'))
            lineEnd = text.AsSpan().IndexOfAny('\r', '\n');
        if (lineEnd < 0)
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

    /// <summary>Returns a call's argument text with line feeds, or <see langword="null"/> when it has none.</summary>
    /// <param name="text">The source.</param>
    /// <param name="call">The call.</param>
    /// <returns>The argument.</returns>
    private static string? Argument(string text, InlineCall call)
        => InlineSnapshotLocator.ArgumentText(text, call) is { } argument ? InlineSnapshotLocator.WithLineFeeds(argument) : null;

    /// <summary>Returns the key of a call for <see cref="ReachedValues"/>: its method name, recorded path, line, calling
    /// member and expected expression.</summary>
    /// <param name="site">The call's site.</param>
    /// <returns>The key.</returns>
    private static string Key(InlineSnapshotSite site)
        => string.Join('\n', site.MethodName, site.FilePath, site.LineNumber.ToString(CultureInfo.InvariantCulture), site.MemberName ?? "\0", site.ExpectedExpression ?? "\0");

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

    /// <summary>A source file that accept mode trusts, with the text the build compiled and the journal.</summary>
    /// <param name="Document">The file as read now.</param>
    /// <param name="CompiledText">The text the build compiled.</param>
    /// <param name="CompiledBytes">Its bytes, for the copy kept next to a new journal.</param>
    /// <param name="Journal">The journal.</param>
    /// <param name="JournalFile">The journal file.</param>
    private sealed record TrustedState(DocumentText Document, string CompiledText, byte[] CompiledBytes, InlineRewriteJournal Journal, string JournalFile);

    /// <summary>What locating a call found.</summary>
    /// <param name="Finding">The call's state, or none.</param>
    /// <param name="Call">The call in the file, when found at its place.</param>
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
