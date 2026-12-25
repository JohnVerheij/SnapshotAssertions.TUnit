using System;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// Compares content with the expected text of an inline snapshot, a string literal in a C# source file, and in accept
/// mode rewrites that literal when they differ. Test-framework adapters call it and translate the
/// <see cref="InlineSnapshotResult"/> into their framework's pass/fail vocabulary.
/// </summary>
/// <remarks>
/// Accept mode finds the call in the text the build compiled, by its method name on the recorded line in the calling
/// member and its expected source text, and takes the call at the same place among the calls of the method in the file.
/// It rewrites only an absent argument, <see langword="null"/> or a string literal without interpolation, and refuses
/// with an <see cref="InvalidOperationException"/> what it cannot do safely. It rewrites a source file only when the file
/// is the text the build compiled (the checksum the compiler recorded in the test assembly's portable PDB) or that text as
/// accept mode rewrote it, which a journal next to the file's lock file records for every process of the build. Rewrites
/// of one file run one at a time, within a process and across processes. A call that another process already rewrote
/// with the same value passes. In accept mode a matching value is checked against the source file too, when the file can
/// be trusted. Without accept mode the source file is read only when the comparison fails, to say in the message that it
/// changed after the build.
/// </remarks>
public static class InlineSnapshotEvaluator
{
    /// <summary>
    /// Compares <paramref name="actualContent"/> with <see cref="InlineSnapshotSite.Expected"/> and, when accept mode is
    /// active (<see cref="SnapshotAcceptMode.IsActive()"/>), rewrites the call's literal when they differ or the call has
    /// no expected value.
    /// </summary>
    /// <param name="actualContent">The value produced by the test, after any scrubbers.</param>
    /// <param name="site">The call.</param>
    /// <param name="options">The comparison options; <see cref="SnapshotLineEndingMode.Ordinal"/> is refused.</param>
    /// <param name="cancellationToken">A token to cancel the evaluation.</param>
    /// <returns>The result.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> compares line endings, or
    /// <paramref name="site"/> has no method name or file path.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The site's line number is below 1, or an option holds a value
    /// outside its enum.</exception>
    /// <exception cref="InvalidOperationException">Accept mode cannot rewrite the call.</exception>
    /// <exception cref="System.IO.InvalidDataException">In accept mode, the source file is not valid text in its
    /// encoding.</exception>
    /// <exception cref="System.IO.IOException">The source file cannot be read or replaced, or is a symbolic link; in
    /// accept mode, another process held the source file's lock file for the whole wait (about 30 seconds), the lock
    /// folder fails its checks, or the file changed while accept mode was writing it (an editor saved it).</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the source file (after repeated attempts), the lock
    /// file or the lock folder was refused; or, in accept mode on Windows, the new file cannot get the source file's access
    /// rules.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<InlineSnapshotResult> EvaluateAsync(
        string actualContent, InlineSnapshotSite site, SnapshotOptions options, CancellationToken cancellationToken = default)
        => EvaluateAsync(actualContent, site, options, SnapshotAcceptMode.IsActive(), cancellationToken);

    /// <summary>
    /// Compares <paramref name="actualContent"/> with <see cref="InlineSnapshotSite.Expected"/> and, when
    /// <paramref name="acceptMode"/> is set, rewrites the call's literal when they differ or the call has no expected
    /// value, whatever the environment says.
    /// </summary>
    /// <param name="actualContent">The value produced by the test, after any scrubbers.</param>
    /// <param name="site">The call.</param>
    /// <param name="options">The comparison options; <see cref="SnapshotLineEndingMode.Ordinal"/> is refused.</param>
    /// <param name="acceptMode">Whether to rewrite a literal that differs.</param>
    /// <param name="cancellationToken">A token to cancel the evaluation.</param>
    /// <returns>The result.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> compares line endings, or
    /// <paramref name="site"/> has no method name or file path.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The site's line number is below 1, or an option holds a value
    /// outside its enum.</exception>
    /// <exception cref="InvalidOperationException">Accept mode cannot rewrite the call.</exception>
    /// <exception cref="System.IO.InvalidDataException">In accept mode, the source file is not valid text in its
    /// encoding.</exception>
    /// <exception cref="System.IO.IOException">The source file cannot be read or replaced, or is a symbolic link; in
    /// accept mode, another process held the source file's lock file for the whole wait (about 30 seconds), the lock
    /// folder fails its checks, or the file changed while accept mode was writing it (an editor saved it).</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the source file (after repeated attempts), the lock
    /// file or the lock folder was refused; or, in accept mode on Windows, the new file cannot get the source file's access
    /// rules.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static async Task<InlineSnapshotResult> EvaluateAsync(
        string actualContent, InlineSnapshotSite site, SnapshotOptions options, bool acceptMode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actualContent);
        ArgumentNullException.ThrowIfNull(site);
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfInvalid(site, options);
        cancellationToken.ThrowIfCancellationRequested();

        var matched = site.Expected is not null && SnapshotComparer.AreEqual(actualContent, site.Expected, options);
        if (matched && !acceptMode)
            return InlineSnapshotResult.Matched(site);

        // In accept mode a matching value is checked too: the call must still hold it (another test process may have
        // written a different one), and a call reached with two values in one test process is refused either way.
        var written = SnapshotComparer.NormalizeForWrite(actualContent, options);
        if (acceptMode)
            return await InlineSnapshotRewriter.AcceptAsync(site, written, options, matched, AppContext.BaseDirectory, cancellationToken).ConfigureAwait(false);

        var sourceChanged = await InlineSourceFile.ChangedSinceBuildAsync(site.FilePath, AppContext.BaseDirectory, cancellationToken).ConfigureAwait(false);
        return site.Expected is null
            ? InlineSnapshotResult.NoExpectedValue(site, written, sourceChanged)
            : InlineSnapshotResult.Mismatched(site, SnapshotEvaluator.RenderMismatchDiff(site.Expected, written, options), sourceChanged);
    }

    /// <summary>The refusal of options that compare line endings.</summary>
    internal const string OrdinalRefusal = "An inline snapshot cannot compare line endings (LineEndingMode = Ordinal): its literal has the line endings of the source file as checked out. Leave LineEndingMode at NormalizeToLF, or use MatchesSnapshot() for output whose line endings are the contract.";

    /// <summary>Checks a site and the options.</summary>
    /// <param name="site">The call.</param>
    /// <param name="options">The options.</param>
    /// <exception cref="ArgumentException">The options compare line endings, or the site has no method name or file
    /// path.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The site's line number is below 1.</exception>
    private static void ThrowIfInvalid(InlineSnapshotSite site, SnapshotOptions options)
    {
        if (options.LineEndingMode is SnapshotLineEndingMode.Ordinal)
            throw new ArgumentException(OrdinalRefusal, nameof(options));
        if (string.IsNullOrWhiteSpace(site.MethodName))
            throw new ArgumentException("The site has no method name.", nameof(site));
        if (string.IsNullOrWhiteSpace(site.FilePath))
            throw new ArgumentException("The site has no file path.", nameof(site));
        if (site.LineNumber < 1)
            throw new ArgumentOutOfRangeException(nameof(site), site.LineNumber, "The site's line number must be 1 or more.");
    }
}
