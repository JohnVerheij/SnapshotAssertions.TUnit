using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;

namespace SnapshotAssertions;

/// <summary>
/// The outcome of a snapshot comparison, including paths to the expected baseline and (on
/// mismatch or no-baseline) the written actual file, plus a rendered line-based diff for
/// failure messages.
/// </summary>
public sealed record SnapshotResult
{
    /// <summary>The scrubber suggestions of a mismatch, as they are shown below the diff; otherwise empty. They do not count
    /// for equality, as no property shows them.</summary>
    private readonly string _suggestions;

    private SnapshotResult(
        SnapshotMatchOutcome outcome,
        string expectedFilePath,
        string? actualFilePath,
        string? diff,
        string suggestions = "")
    {
        _suggestions = suggestions;
        Outcome = outcome;
        ExpectedFilePath = expectedFilePath;
        ActualFilePath = actualFilePath;
        Diff = diff;
    }

    /// <summary>The classification of the comparison outcome.</summary>
    public SnapshotMatchOutcome Outcome { get; }

    /// <summary>Absolute path to the expected baseline file. Always populated.</summary>
    public string ExpectedFilePath { get; }

    /// <summary>Absolute path to the written actual file (<c>.actual.txt</c>; <see cref="SnapshotFileResolver.ResolveByFile(string)"/> names it for a custom path) when
    /// <see cref="Outcome"/> is <see cref="SnapshotMatchOutcome.Mismatched"/> or
    /// <see cref="SnapshotMatchOutcome.NoBaseline"/>; <see langword="null"/> otherwise.</summary>
    public string? ActualFilePath { get; }

    /// <summary>Rendered line-based diff between expected and actual content when
    /// <see cref="Outcome"/> is <see cref="SnapshotMatchOutcome.Mismatched"/>;
    /// <see langword="null"/> otherwise. Format is not stable; intended for failure-message
    /// display, not programmatic parsing.</summary>
    public string? Diff { get; }

    /// <summary>Whether the comparison should be treated as a pass.
    /// <see cref="SnapshotMatchOutcome.Matched"/> and <see cref="SnapshotMatchOutcome.Accepted"/>
    /// pass; the others fail.</summary>
    public bool IsPass => Outcome is SnapshotMatchOutcome.Matched or SnapshotMatchOutcome.Accepted;

    /// <summary>Returns whether another result has the same outcome, paths and diff.</summary>
    /// <param name="other">The other result.</param>
    /// <returns><see langword="true"/> when all of them are equal.</returns>
    public bool Equals([NotNullWhen(true)] SnapshotResult? other)
        => other is not null
            && Outcome == other.Outcome
            && string.Equals(ExpectedFilePath, other.ExpectedFilePath, StringComparison.Ordinal)
            && string.Equals(ActualFilePath, other.ActualFilePath, StringComparison.Ordinal)
            && string.Equals(Diff, other.Diff, StringComparison.Ordinal);

    /// <summary>Returns a hash code of the outcome, the paths and the diff.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode() => HashCode.Combine(Outcome, ExpectedFilePath, ActualFilePath, Diff);

    /// <summary>Constructs a <see cref="SnapshotMatchOutcome.Matched"/> result.</summary>
    /// <param name="expectedFilePath">Absolute path to the matching expected file.</param>
    /// <returns>A passing result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="expectedFilePath"/> is <see langword="null"/>.</exception>
    public static SnapshotResult Matched(string expectedFilePath)
    {
        ArgumentNullException.ThrowIfNull(expectedFilePath);
        return new SnapshotResult(SnapshotMatchOutcome.Matched, expectedFilePath, actualFilePath: null, diff: null);
    }

    /// <summary>Constructs a <see cref="SnapshotMatchOutcome.Mismatched"/> result.</summary>
    /// <param name="expectedFilePath">Absolute path to the expected file.</param>
    /// <param name="actualFilePath">Absolute path to the written actual file (<c>.actual.txt</c>; <see cref="SnapshotFileResolver.ResolveByFile(string)"/> names it for a custom path).</param>
    /// <param name="diff">Rendered line-based diff for failure-message display.</param>
    /// <returns>A failing result describing the mismatch.</returns>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    public static SnapshotResult Mismatched(string expectedFilePath, string actualFilePath, string diff)
    {
        ArgumentNullException.ThrowIfNull(expectedFilePath);
        ArgumentNullException.ThrowIfNull(actualFilePath);
        ArgumentNullException.ThrowIfNull(diff);
        return Mismatched(expectedFilePath, actualFilePath, new MismatchDiff(diff, DiffSuggestionWriter.Render(DiffSuggestionAnalyzer.Analyze(diff))));
    }

    /// <summary>Constructs a <see cref="SnapshotMatchOutcome.Mismatched"/> result with the suggestions for the whole
    /// texts.</summary>
    /// <param name="expectedFilePath">Absolute path to the expected baseline file.</param>
    /// <param name="actualFilePath">Absolute path to the written actual file.</param>
    /// <param name="diff">The diff and its suggestions.</param>
    /// <returns>A failing result describing the mismatch.</returns>
    internal static SnapshotResult Mismatched(string expectedFilePath, string actualFilePath, MismatchDiff diff)
        => new(SnapshotMatchOutcome.Mismatched, expectedFilePath, actualFilePath, diff.Text, diff.Suggestions);

    /// <summary>Constructs a <see cref="SnapshotMatchOutcome.NoBaseline"/> result.</summary>
    /// <param name="expectedFilePath">Absolute path to where the expected file would be.</param>
    /// <param name="actualFilePath">Absolute path to the written actual file (<c>.actual.txt</c>; <see cref="SnapshotFileResolver.ResolveByFile(string)"/> names it for a custom path) the
    /// caller can inspect and copy to the expected path to accept (for an <c>.expected.txt</c> file in the build
    /// output's <c>Snapshots/</c> folder, to the matching path in the project's <c>Snapshots/</c> folder
    /// instead).</param>
    /// <returns>A failing result describing the missing baseline.</returns>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    public static SnapshotResult NoBaseline(string expectedFilePath, string actualFilePath)
    {
        ArgumentNullException.ThrowIfNull(expectedFilePath);
        ArgumentNullException.ThrowIfNull(actualFilePath);
        return new SnapshotResult(SnapshotMatchOutcome.NoBaseline, expectedFilePath, actualFilePath, diff: null);
    }

    /// <summary>Constructs a <see cref="SnapshotMatchOutcome.Accepted"/> result.</summary>
    /// <param name="expectedFilePath">Absolute path to the now-overwritten expected file.</param>
    /// <returns>A passing result indicating the actual content was written over the baseline
    /// (accept-mode).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="expectedFilePath"/> is <see langword="null"/>.</exception>
    public static SnapshotResult Accepted(string expectedFilePath)
    {
        ArgumentNullException.ThrowIfNull(expectedFilePath);
        return new SnapshotResult(SnapshotMatchOutcome.Accepted, expectedFilePath, actualFilePath: null, diff: null);
    }

    /// <summary>Renders a multi-line description of the result for use in assertion failure
    /// messages and diagnostic output. Includes the expected path, the actual path (when
    /// applicable), the diff (when applicable), and accept-flow guidance. A carriage return or line feed
    /// in a path is shown escaped (<c>\r</c>, <c>\n</c>), so each path stays on its own line; the diff shows
    /// the compared lines as they are.</summary>
    /// <returns>A multi-line description; format is not stable.</returns>
    public string Describe()
    {
        using var writer = new StringWriter();
        WriteDescription(writer);
        return writer.ToString();
    }

    /// <summary>Writes the same description as <see cref="Describe"/> to <paramref name="writer"/>.</summary>
    /// <param name="writer">The destination text writer.</param>
    /// <exception cref="System.ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    public void WriteDescription(TextWriter writer)
    {
        System.ArgumentNullException.ThrowIfNull(writer);
        // An if/else chain rather than a switch: a switch over the enum compiles to a jump table with an
        // out-of-range branch that no SnapshotMatchOutcome value can reach.
        if (Outcome is SnapshotMatchOutcome.Matched)
        {
            writer.Write("Snapshot matched: ");
            writer.WriteLine(MessageText.EscapeLineBreaks(ExpectedFilePath));
        }
        else if (Outcome is SnapshotMatchOutcome.Accepted)
        {
            writer.Write("Snapshot accepted (SNAPSHOT_ACCEPT=1): ");
            writer.WriteLine(MessageText.EscapeLineBreaks(ExpectedFilePath));
        }
        else if (Outcome is SnapshotMatchOutcome.NoBaseline)
        {
            writer.WriteLine("Snapshot baseline does not exist.");
            writer.Write("  Expected: ");
            writer.WriteLine(MessageText.EscapeLineBreaks(ExpectedFilePath));
            writer.Write("  Actual:   ");
            writer.WriteLine(MessageText.EscapeLineBreaks(ActualFilePath!));
            writer.WriteLine();
            writer.WriteLine("To accept it as the baseline, inspect the actual file and copy it to the expected path");
            writer.WriteLine("(for an .expected.txt file in the build output's Snapshots/ folder, to the matching path in the project's Snapshots/ folder instead),");
            writer.WriteLine("or set SNAPSHOT_ACCEPT=1 (in a non-CI shell) to accept automatically.");
        }
        else
        {
            // SnapshotMatchOutcome.Mismatched, and the fallback for any value added later.
            writer.WriteLine("Snapshot did not match the baseline.");
            writer.Write("  Expected: ");
            writer.WriteLine(MessageText.EscapeLineBreaks(ExpectedFilePath));
            writer.Write("  Actual:   ");
            writer.WriteLine(MessageText.EscapeLineBreaks(ActualFilePath!));
            if (!string.IsNullOrEmpty(Diff))
            {
                writer.WriteLine();
                writer.Write(Diff);
                if (Diff[^1] != '\n')
                    writer.WriteLine();
                writer.Write(_suggestions);
            }
            writer.WriteLine();
            writer.WriteLine("To accept the change, copy the actual file over the expected file");
            writer.WriteLine("(for an .expected.txt file in the build output's Snapshots/ folder, over the one at the matching path in the project's Snapshots/ folder),");
            writer.WriteLine("or set SNAPSHOT_ACCEPT=1 (in a non-CI shell) to accept automatically.");
        }
    }
}
