using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>Runs a snapshot assertion once its files are known: the scrubbers, the comparison and the text of a failure. Every
/// test framework uses it.</summary>
internal static class SnapshotRun
{
    /// <summary>
    /// Applies the scrubbers (if any) and compares the text with the baseline. A failure of a file is not a failed
    /// comparison: it propagates to the caller, for which that is more useful. When
    /// <see cref="ResolvedSnapshot.ProjectBaselinePath"/> is known, a description gets one extra line naming that path. When
    /// <see cref="ResolvedSnapshot.OutputCopy"/> is set, a snapshot that passed also updates that copy.
    /// </summary>
    /// <param name="content">The actual text.</param>
    /// <param name="scrubbers">The scrubbers to apply first, or <see langword="null"/>.</param>
    /// <param name="options">The comparison options.</param>
    /// <param name="snapshot">The resolved files.</param>
    /// <param name="testId">The ID of the running test, or <see langword="null"/> when it is not known.</param>
    /// <param name="cancellationToken">A token to cancel the comparison.</param>
    /// <returns>The description of the difference, or <see langword="null"/> when the snapshot passed.</returns>
    /// <exception cref="InvalidOperationException">A scrubber returned <see langword="null"/>.</exception>
    internal static async Task<string?> FindFailureAsync(
        string content,
        IReadOnlyList<SnapshotScrubber>? scrubbers,
        SnapshotOptions options,
        ResolvedSnapshot snapshot,
        string? testId,
        CancellationToken cancellationToken)
    {
        content = ApplyScrubbers(content, scrubbers);
        var result = await SnapshotEvaluator.EvaluateAsync(
            content, snapshot.Paths, options, acceptModeOverride: null, testId, cancellationToken).ConfigureAwait(false);
        if (!result.IsPass)
        {
            return snapshot.ProjectBaselinePath is { } project
                ? result.Describe() + "Project baseline: " + MessageText.EscapeLineBreaks(project) + Environment.NewLine
                : result.Describe();
        }

        if (snapshot.OutputCopy is { } outputCopy)
            await OutputCopy.UpdateAsync(snapshot.Paths.ExpectedFilePath, outputCopy, cancellationToken).ConfigureAwait(false);

        return null;
    }

    /// <summary>Applies scrubbers to a text, left to right with one shared <see cref="SnapshotScrubberState"/>.</summary>
    /// <param name="content">The actual text.</param>
    /// <param name="scrubbers">The scrubbers, or <see langword="null"/>.</param>
    /// <returns>The scrubbed text.</returns>
    /// <exception cref="InvalidOperationException">A scrubber returned <see langword="null"/>.</exception>
    internal static string ApplyScrubbers(string content, IReadOnlyList<SnapshotScrubber>? scrubbers)
    {
        if (scrubbers is not { Count: > 0 })
            return content;

        var state = new SnapshotScrubberState();
        for (var i = 0; i < scrubbers.Count; i++)
        {
            var scrubber = scrubbers[i];
            content = scrubber.Apply(content, state)
                ?? throw new InvalidOperationException(
                    $"The scrubber {scrubber.GetType().Name} returned null; a scrubber must return a string.");
        }

        return content;
    }
}
