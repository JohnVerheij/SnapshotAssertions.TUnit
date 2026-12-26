using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// Orchestrates a single snapshot comparison: reads the expected baseline from disk if
/// present, compares against the actual content under the supplied options, applies
/// accept-mode when active, and writes the normalized actual content to the actual file
/// on failure. Every baseline-candidate is persisted in normalized form so an accepted
/// baseline matches the form the comparison reads back.
/// </summary>
/// <remarks>
/// The evaluator is the integration point between the pure helpers (<see cref="SnapshotComparer"/>,
/// <see cref="SnapshotAcceptMode"/>, <see cref="LineDiffRenderer"/>, <see cref="SnapshotFileResolver"/>)
/// and the filesystem. Test-framework adapters call <see cref="EvaluateAsync(string, SnapshotPaths, SnapshotOptions, CancellationToken)"/> and translate
/// the returned <see cref="SnapshotResult"/> into their framework's pass/fail vocabulary.
/// <para>
/// A match deletes an actual file that was written before this process started. A later one stays, as the message of a failed
/// comparison can point to it. The write time of the file tells the two apart, so one that another process writes at about the
/// same moment as this one starts, writes or deletes can still go.
/// </para>
/// </remarks>
public static class SnapshotEvaluator
{
    /// <summary>The encoding of the snapshot files this evaluator writes: UTF-8 without a byte order mark. Like
    /// <see cref="File.WriteAllTextAsync(string, string?, CancellationToken)"/>, it refuses half a surrogate pair with an
    /// <see cref="System.Text.EncoderFallbackException"/> rather than write U+FFFD in its place.</summary>
    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Compares <paramref name="actualContent"/> against the baseline at
    /// <paramref name="paths"/>'s expected path, with accept-mode taken from the environment
    /// (<see cref="SnapshotAcceptMode.IsActive()"/>). On mismatch or missing baseline, writes the
    /// normalized actual content to the actual path (or, if accept-mode is active, over the
    /// expected path) and returns a result describing the outcome. The written form is the
    /// option-driven normalized form, not the raw subject.
    /// </summary>
    /// <param name="actualContent">The string produced by the test.</param>
    /// <param name="paths">The expected and actual file paths.</param>
    /// <param name="options">The comparison options.</param>
    /// <param name="cancellationToken">Cancellation token propagated to the underlying file IO.</param>
    /// <returns>The comparison outcome.</returns>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>, or one of the two paths in
    /// <paramref name="paths"/> is.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="SnapshotOptions.LineEndingMode"/> holds a value outside
    /// its enum, or <see cref="SnapshotOptions.TrailingNewline"/> does while the line endings are normalized.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="IOException">A file operation failed. A sharing failure is retried for about one to two seconds
    /// first and then thrown again with the file in its message. A missing file or directory, a path that is too long
    /// and a missing drive fail at once with their own exception, as does, in accept mode, a baseline whose access kept changing
    /// while it was written. One that was deleted meanwhile does too, on Windows after about a tenth of a second.</exception>
    /// <exception cref="UnauthorizedAccessException">An access denial, such as a read-only baseline, that outlasted the
    /// same retries; its message names the file. Or, in accept mode on Windows, the new file cannot get the baseline's access
    /// rules, which fails at once.</exception>
    /// <exception cref="System.Text.EncoderFallbackException">A snapshot file is written (a baseline in accept mode, or the
    /// <c>.actual</c> file of a mismatch) with text that holds half a surrogate pair, which UTF-8 cannot hold.</exception>
    public static Task<SnapshotResult> EvaluateAsync(
        string actualContent,
        SnapshotPaths paths,
        SnapshotOptions options,
        CancellationToken cancellationToken = default)
        => EvaluateAsync(actualContent, paths, options, acceptModeOverride: null, test: null, cancellationToken);

    /// <summary>
    /// Compares <paramref name="actualContent"/> against the baseline at
    /// <paramref name="paths"/>'s expected path. On mismatch or missing baseline, writes the
    /// normalized actual content to the actual path (or, if accept-mode is active, over the
    /// expected path) and returns a result describing the outcome. The written form is the
    /// option-driven normalized form, not the raw subject.
    /// </summary>
    /// <param name="actualContent">The string produced by the test.</param>
    /// <param name="paths">The expected and actual file paths.</param>
    /// <param name="options">The comparison options.</param>
    /// <param name="acceptModeOverride">Override for accept-mode detection. When
    /// <see langword="null"/>, the live environment is consulted via
    /// <see cref="SnapshotAcceptMode.IsActive()"/>. Tests pass an explicit value to keep their
    /// behavior independent of the host environment.</param>
    /// <param name="cancellationToken">Cancellation token propagated to the underlying file IO.</param>
    /// <returns>The comparison outcome.</returns>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>, or one of the two paths in
    /// <paramref name="paths"/> is.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="SnapshotOptions.LineEndingMode"/> holds a value outside
    /// its enum, or <see cref="SnapshotOptions.TrailingNewline"/> does while the line endings are normalized.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="IOException">A file operation failed. A sharing failure is retried for about one to two seconds
    /// first and then thrown again with the file in its message. A missing file or directory, a path that is too long
    /// and a missing drive fail at once with their own exception, as does, in accept mode, a baseline whose access kept changing
    /// while it was written. One that was deleted meanwhile does too, on Windows after about a tenth of a second.</exception>
    /// <exception cref="UnauthorizedAccessException">An access denial, such as a read-only baseline, that outlasted the
    /// same retries; its message names the file. Or, in accept mode on Windows, the new file cannot get the baseline's access
    /// rules, which fails at once.</exception>
    /// <exception cref="System.Text.EncoderFallbackException">A snapshot file is written (a baseline in accept mode, or the
    /// <c>.actual</c> file of a mismatch) with text that holds half a surrogate pair, which UTF-8 cannot hold.</exception>
    public static Task<SnapshotResult> EvaluateAsync(
        string actualContent,
        SnapshotPaths paths,
        SnapshotOptions options,
        bool? acceptModeOverride,
        CancellationToken cancellationToken = default)
        => EvaluateAsync(actualContent, paths, options, acceptModeOverride, test: null, cancellationToken);

    /// <summary>Compares like the public overloads, for a caller that knows which test it is for: the actual file of a test
    /// that failed goes when that test passes after all, such as on a retry, and no other test deletes it in this run.</summary>
    /// <param name="actualContent">The string produced by the test.</param>
    /// <param name="paths">The expected and actual file paths.</param>
    /// <param name="options">The comparison options.</param>
    /// <param name="acceptModeOverride">Override for accept-mode detection, or <see langword="null"/>.</param>
    /// <param name="test">The ID of the test, the same one for each of its attempts, or <see langword="null"/> when it is not
    /// known.</param>
    /// <param name="cancellationToken">Cancellation token propagated to the underlying file IO.</param>
    /// <returns>The comparison outcome.</returns>
    internal static async Task<SnapshotResult> EvaluateAsync(
        string actualContent,
        SnapshotPaths paths,
        SnapshotOptions options,
        bool? acceptModeOverride,
        string? test,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualContent);
        ArgumentNullException.ThrowIfNull(options);

        // SnapshotPaths is a struct so cannot itself be null, but its string fields can if a
        // caller constructed it directly with null. Validate them so the contract documented
        // on the method (ArgumentNullException for null inputs) holds end-to-end rather than
        // surfacing as a NullReferenceException from File.WriteAllTextAsync downstream.
        if (paths.ExpectedFilePath is null)
            throw new ArgumentNullException(nameof(paths), "paths.ExpectedFilePath must not be null.");
        if (paths.ActualFilePath is null)
            throw new ArgumentNullException(nameof(paths), "paths.ActualFilePath must not be null.");

        cancellationToken.ThrowIfCancellationRequested();

        var expectedPath = paths.ExpectedFilePath;
        var actualPath = paths.ActualFilePath;
        var acceptMode = acceptModeOverride ?? SnapshotAcceptMode.IsActive();

        // Ensure both directories exist. The expected and actual paths usually share a parent
        // directory (default file resolver puts both under Snapshots/), but ResolveByFile lets
        // a caller supply an explicit expected path whose actual sibling may live elsewhere.
        EnsureDirectoryExists(expectedPath);
        EnsureDirectoryExists(actualPath);

        // Every baseline-candidate written to disk (the .actual file a consumer renames to
        // accept, and the expected file accept-mode overwrites) is written in normalized form,
        // never raw. The comparison applies the same normalization to both sides, so a raw
        // write would let an accepted baseline carry un-canonicalized / unscrubbed volatile
        // text that the very next comparison normalizes away. Writing the normalized form keeps
        // the committed baseline consistent with what the read path compares against, matching
        // how Verify scrubs before writing its .received file.
        var normalizedActual = SnapshotComparer.NormalizeForWrite(actualContent, options);

        var expectedContent = await FileLookup.FindAsync(
            async () => File.Exists(expectedPath) ? await BaselineReader.ReadAsync(expectedPath, options.BomHandling, cancellationToken).ConfigureAwait(false) : null,
            acceptMode ? 1 : FileLookup.Looks,
            cancellationToken).ConfigureAwait(false);
        if (expectedContent is null)
        {
            if (acceptMode)
                return await AcceptAsync(paths, normalizedActual, test, cancellationToken).ConfigureAwait(false);

            await WriteActualAsync(actualPath, normalizedActual, test, cancellationToken).ConfigureAwait(false);
            return SnapshotResult.NoBaseline(expectedPath, actualPath);
        }

        if (SnapshotComparer.AreEqual(actualContent, expectedContent, options))
        {
            await ActualFile.DeleteAsync(actualPath, test, cancellationToken).ConfigureAwait(false);
            return SnapshotResult.Matched(expectedPath);
        }

        if (acceptMode)
            return await AcceptAsync(paths, normalizedActual, test, cancellationToken).ConfigureAwait(false);

        await WriteActualAsync(actualPath, normalizedActual, test, cancellationToken).ConfigureAwait(false);

        var diff = RenderMismatchDiff(expectedContent, normalizedActual, options);
        return SnapshotResult.Mismatched(expectedPath, actualPath, diff);
    }

    /// <summary>
    /// Renders the failure diff for a mismatch, with the scrubber suggestions: the line view of the two normalized
    /// forms, followed by the trailing-newline policy hint when a
    /// <see cref="SnapshotTrailingNewline.Forbidden"/> violation is a reason the comparison failed.
    /// The line view alone can show no difference in that case (both sides end with a
    /// newline and are otherwise identical), so the hint names the cause explicitly. The renderer's
    /// output is newline-terminated whenever it emitted anything, so the hint always starts on its own line.
    /// </summary>
    /// <param name="expectedContent">The raw expected baseline content as read from disk.</param>
    /// <param name="normalizedActual">The already-normalized actual content.</param>
    /// <param name="options">The comparison options.</param>
    /// <returns>The rendered diff and its suggestions.</returns>
    internal static MismatchDiff RenderMismatchDiff(string expectedContent, string normalizedActual, SnapshotOptions options)
    {
        var normalizedExpected = SnapshotComparer.NormalizeForWrite(expectedContent, options);
        var diff = LineDiffRenderer.Render(normalizedExpected, normalizedActual);
        var policyViolation = SnapshotComparer.DescribeTrailingNewlineViolation(normalizedActual, normalizedExpected, options);
        return new MismatchDiff(
            policyViolation is null ? diff : diff + policyViolation + Environment.NewLine,
            DiffSuggestionWriter.Render(DiffSuggestionAnalyzer.Compare(normalizedExpected, normalizedActual)));
    }

    /// <summary>
    /// Writes <paramref name="normalizedContent"/> over the expected baseline (accept-mode),
    /// removes an actual sibling that no failing test needs, and returns an <see cref="SnapshotResult.Accepted"/>
    /// result. The content is already normalized by the caller so the persisted baseline
    /// matches the form the comparison reads back.
    /// </summary>
    /// <param name="paths">The expected baseline to overwrite and the actual sibling to delete if present.</param>
    /// <param name="normalizedContent">The normalized content to persist.</param>
    /// <param name="test">The ID of the test, or <see langword="null"/> when it is not known.</param>
    /// <param name="cancellationToken">Cancellation token propagated to the file IO.</param>
    /// <returns>An accepted result for the expected path.</returns>
    private static async Task<SnapshotResult> AcceptAsync(
        SnapshotPaths paths,
        string normalizedContent,
        string? test,
        CancellationToken cancellationToken)
    {
        await AtomicFile.WriteAsync(paths.ExpectedFilePath, Utf8WithoutBom.GetBytes(normalizedContent), cancellationToken).ConfigureAwait(false);
        await ActualFile.DeleteAsync(paths.ActualFilePath, test, cancellationToken).ConfigureAwait(false);
        return SnapshotResult.Accepted(paths.ExpectedFilePath);
    }

    /// <summary>Writes the actual output of a failing test atomically, as UTF-8 without a byte order mark. It is a new file
    /// each time, as the one of an earlier run is deleted when the test passes: so a test also reports its result when a new
    /// file cannot get the access rules of that one. One that cannot be replaced, such as a read-only file on Windows, fails
    /// the test with the reason.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="content">The file's new text.</param>
    /// <param name="test">The ID of the test, or <see langword="null"/> when it is not known.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is written.</returns>
    private static Task WriteActualAsync(string path, string content, string? test, CancellationToken cancellationToken)
        => ActualFile.WriteAsync(path, Utf8WithoutBom.GetBytes(content), test, AtomicFile.MoveOver, cancellationToken);

    private static void EnsureDirectoryExists(string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
    }

    /// <summary>
    /// Runs a file operation on <paramref name="path"/> and repeats it when it fails because another evaluation of the
    /// same snapshot is replacing, reading or deleting that file at that moment. On Windows that shows as an
    /// <see cref="IOException"/> (sharing violation) or an <see cref="UnauthorizedAccessException"/> (the file is pending
    /// deletion or being replaced), and it passes within milliseconds. Two evaluations meet on one file when the test
    /// processes of two target frameworks accept the same project baseline, or when tests share a default name. The
    /// operation is repeated a bounded number of times (about one to two seconds in all), so a file that stays
    /// inaccessible, such as a read-only baseline, still fails promptly. A failure that remains is rethrown as an
    /// exception of the same kind with the path in its message, which the operating system's own text may leave out. A
    /// missing file or directory, a path that is too long and a missing drive cannot pass by waiting: those exceptions
    /// (<see cref="FileNotFoundException"/>, <see cref="DirectoryNotFoundException"/>, <see cref="PathTooLongException"/>
    /// and <see cref="DriveNotFoundException"/>) are not retried and propagate unchanged on the first attempt.
    /// </summary>
    /// <param name="operation">The file operation to run.</param>
    /// <param name="path">The file the operation changes.</param>
    /// <param name="cancellationToken">Cancels the wait between attempts.</param>
    /// <returns>A task that completes when the operation succeeded.</returns>
    internal static Task RetryTransientAsync(Action operation, string path, CancellationToken cancellationToken)
        => RetryTransientAsync(operation, path, MaxFileAttempts, cancellationToken);

    /// <summary>Runs a file operation like <see cref="RetryTransientAsync(Action, string, CancellationToken)"/>, with
    /// a number of attempts of its own (each <see cref="RetryDelayMilliseconds"/> apart), for a file another process may
    /// hold longer, such as a lock file.</summary>
    /// <param name="operation">The file operation to run.</param>
    /// <param name="path">The file the operation changes.</param>
    /// <param name="maxAttempts">How often the operation is tried.</param>
    /// <param name="cancellationToken">Cancels the wait between attempts.</param>
    /// <returns>A task that completes when the operation succeeded.</returns>
    internal static Task RetryTransientAsync(Action operation, string path, int maxAttempts, CancellationToken cancellationToken)
        => RetryTransientAsync(
            () =>
            {
                operation();
                return Task.CompletedTask;
            },
            path,
            maxAttempts,
            cancellationToken);

    /// <summary>Runs an asynchronous file operation like <see cref="RetryTransientAsync(Action, string, CancellationToken)"/>,
    /// such as one that reads the file before it changes it.</summary>
    /// <param name="operation">The file operation to run.</param>
    /// <param name="path">The file the operation changes.</param>
    /// <param name="cancellationToken">Cancels the wait between attempts.</param>
    /// <returns>A task that completes when the operation succeeded.</returns>
    internal static Task RetryTransientAsync(Func<Task> operation, string path, CancellationToken cancellationToken)
        => RetryTransientAsync(operation, path, MaxFileAttempts, cancellationToken);

    /// <summary>Runs a file operation until it succeeds, for the other overloads.</summary>
    /// <param name="operation">The file operation to run.</param>
    /// <param name="path">The file the operation changes.</param>
    /// <param name="maxAttempts">How often the operation is tried.</param>
    /// <param name="cancellationToken">Cancels the wait between attempts.</param>
    /// <returns>A task that completes when the operation succeeded.</returns>
    private static async Task RetryTransientAsync(Func<Task> operation, string path, int maxAttempts, CancellationToken cancellationToken)
    {
        var attempt = 1;
        while (true)
        {
            var failure = await TryRunAsync(operation).ConfigureAwait(false);
            if (failure is null)
                return;

            if (attempt >= maxAttempts)
                throw ToPathNamingException(failure, path);

            attempt++;
            await Task.Delay(TimeSpan.FromMilliseconds(RetryDelayMilliseconds), TimeProvider.System, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs <paramref name="operation"/> and returns the transient file failure it threw, if any.</summary>
    /// <param name="operation">The file operation.</param>
    /// <returns>The <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>, or <see langword="null"/> on success.</returns>
    private static async Task<Exception?> TryRunAsync(Func<Task> operation)
    {
        try
        {
            await operation().ConfigureAwait(false);
            return null;
        }
        catch (IOException exception) when (exception is not (
            FileNotFoundException or DirectoryNotFoundException or PathTooLongException or DriveNotFoundException))
        {
            return exception;
        }
        catch (UnauthorizedAccessException exception)
        {
            return exception;
        }
    }

    /// <summary>Wraps a failure that outlasted the attempts in an exception of the same kind whose message names the file.</summary>
    /// <param name="failure">The last failure.</param>
    /// <param name="path">The file the operation changes.</param>
    /// <returns>The exception to throw, with <paramref name="failure"/> as its inner exception.</returns>
    private static Exception ToPathNamingException(Exception failure, string path)
    {
        var message = string.Format(
            CultureInfo.InvariantCulture,
            "Access to the file '{0}' failed after repeated attempts: {1} The file may be read-only or locked by another process.",
            MessageText.EscapeLineBreaks(path),
            failure.Message);
        return failure is UnauthorizedAccessException
            ? new UnauthorizedAccessException(message, failure)
            : new IOException(message, failure);
    }

    /// <summary>How often a file operation is tried when another evaluation holds the file at that moment.</summary>
    private const int MaxFileAttempts = 50;

    /// <summary>The wait in milliseconds between two attempts of a file operation.</summary>
    private const int RetryDelayMilliseconds = 20;
}
