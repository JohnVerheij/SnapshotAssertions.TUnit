using System;
using System.Globalization;
using System.IO;

namespace SnapshotAssertions;

/// <summary>
/// The outcome of an inline snapshot comparison: the classification, the call's source file and line, and a description
/// for failure messages.
/// </summary>
public sealed class InlineSnapshotResult
{
    /// <summary>What to do when the source file changed after the build: the expected value of this run is an old
    /// one.</summary>
    private const string SourceChangedAdvice = "The source file changed after the build, as it does when accept mode writes a value into it, so this run compared with the text of the build. Build, and run the test again.";

    /// <summary>The value without an expected value, as it would be written; <see langword="null"/> otherwise.</summary>
    private readonly string? _actual;

    /// <summary>The diff of a mismatch, with its suggestions; empty otherwise.</summary>
    private readonly MismatchDiff _diff;

    /// <summary>Whether the source file changed after the build, for a result that fails.</summary>
    private readonly bool _sourceChanged;

    /// <summary>Initializes a result.</summary>
    /// <param name="outcome">The classification.</param>
    /// <param name="site">The call.</param>
    /// <param name="actual">The value, for a call without an expected value.</param>
    /// <param name="diff">The diff, for a mismatch.</param>
    /// <param name="sourceChanged">Whether the source file changed after the build.</param>
    private InlineSnapshotResult(SnapshotMatchOutcome outcome, InlineSnapshotSite site, string? actual = null, MismatchDiff diff = default, bool sourceChanged = false)
    {
        Outcome = outcome;
        FilePath = site.FilePath;
        LineNumber = site.LineNumber;
        _actual = actual;
        _diff = diff;
        _sourceChanged = sourceChanged;
    }

    /// <summary>The classification. <see cref="SnapshotMatchOutcome.NoBaseline"/> means the call has no expected value;
    /// <see cref="SnapshotMatchOutcome.Accepted"/> that accept mode wrote the value into the call, or found it written
    /// there already.</summary>
    public SnapshotMatchOutcome Outcome { get; }

    /// <summary>The source file, as the compiler recorded it.</summary>
    public string FilePath { get; }

    /// <summary>The 1-based line of the call's opening parenthesis (the method name's line unless the call is split
    /// there), as the compiler recorded it.</summary>
    public int LineNumber { get; }

    /// <summary>Whether the comparison passes: <see cref="SnapshotMatchOutcome.Matched"/> and
    /// <see cref="SnapshotMatchOutcome.Accepted"/> pass, the others fail.</summary>
    public bool IsPass => Outcome is SnapshotMatchOutcome.Matched or SnapshotMatchOutcome.Accepted;

    /// <summary>Renders a multi-line description for failure messages; the format is not stable. A carriage return or
    /// line feed in the path is shown escaped.</summary>
    /// <returns>The description.</returns>
    public string Describe()
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        WriteDescription(writer);
        return writer.ToString();
    }

    /// <summary>Writes the same description as <see cref="Describe"/> to <paramref name="writer"/>.</summary>
    /// <param name="writer">The destination.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "MA0045:Do not use blocking calls in a sync method (need to make calling method async)", Justification = "A synchronous TextWriter contract, as SnapshotResult.WriteDescription.")]
    public void WriteDescription(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var call = MessageText.EscapeLineBreaks(FilePath) + ":" + LineNumber.ToString(CultureInfo.InvariantCulture);
        if (Outcome is SnapshotMatchOutcome.Matched)
            writer.WriteLine("Inline snapshot matched: " + call);
        else if (Outcome is SnapshotMatchOutcome.Accepted)
            writer.WriteLine("Inline snapshot accepted (SNAPSHOT_ACCEPT=1): " + call);
        else if (Outcome is SnapshotMatchOutcome.NoBaseline)
            WriteNoExpectedValue(writer, call);
        else
            WriteMismatch(writer, call);
    }

    /// <summary>Creates a result for a value that matched the call's expected value.</summary>
    /// <param name="site">The call.</param>
    /// <returns>The result.</returns>
    internal static InlineSnapshotResult Matched(InlineSnapshotSite site)
        => new(SnapshotMatchOutcome.Matched, site);

    /// <summary>Creates a result for a value accept mode wrote into the call, or found written there.</summary>
    /// <param name="site">The call.</param>
    /// <returns>The result.</returns>
    internal static InlineSnapshotResult Accepted(InlineSnapshotSite site)
        => new(SnapshotMatchOutcome.Accepted, site);

    /// <summary>Creates a result for a call without an expected value.</summary>
    /// <param name="site">The call.</param>
    /// <param name="actual">The value as it would be written.</param>
    /// <param name="sourceChanged">Whether the source file changed after the build.</param>
    /// <returns>The result.</returns>
    internal static InlineSnapshotResult NoExpectedValue(InlineSnapshotSite site, string actual, bool sourceChanged)
        => new(SnapshotMatchOutcome.NoBaseline, site, actual, sourceChanged: sourceChanged);

    /// <summary>Creates a result for a value that differs from the call's expected value.</summary>
    /// <param name="site">The call.</param>
    /// <param name="diff">The diff and its suggestions.</param>
    /// <param name="sourceChanged">Whether the source file changed after the build.</param>
    /// <returns>The result.</returns>
    internal static InlineSnapshotResult Mismatched(InlineSnapshotSite site, MismatchDiff diff, bool sourceChanged)
        => new(SnapshotMatchOutcome.Mismatched, site, diff: diff, sourceChanged: sourceChanged);

    /// <summary>Writes the description of a call without an expected value: the value on one line, or its lines
    /// indented (at most <see cref="LineDiffRenderer.MaxDifferingLines"/>), and how to write it into the call. Without an
    /// expected value nothing differs yet, so there is no scrubber suggestion: a value that looks volatile can be what the
    /// test checks.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="call">The call's file and line.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "MA0045:Do not use blocking calls in a sync method (need to make calling method async)", Justification = "A synchronous TextWriter contract.")]
    private void WriteNoExpectedValue(TextWriter writer, string call)
    {
        writer.WriteLine("Inline snapshot has no expected value.");
        writer.WriteLine("  Call:   " + call);
        var value = _actual!.Replace("\r\n", "\n", StringComparison.Ordinal);
        var endsWithLineBreak = value.Length > 0 && value[^1] is '\n';
        var lines = (endsWithLineBreak ? value[..^1] : value).Split('\n');
        if (lines.Length is 1 && !endsWithLineBreak)
            writer.WriteLine("  Actual: " + (value.Length is 0 ? "(the empty string)" : value));
        else
            WriteActualLines(writer, lines);

        writer.WriteLine();
        writer.WriteLine(_sourceChanged ? SourceChangedAdvice : "To write the actual value into the call, set SNAPSHOT_ACCEPT=1 (in a non-CI shell) and run the test again.");
    }

    /// <summary>Writes the lines of a value without an expected value, indented, at most
    /// <see cref="LineDiffRenderer.MaxDifferingLines"/>.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="lines">The value's lines.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "MA0045:Do not use blocking calls in a sync method (need to make calling method async)", Justification = "A synchronous TextWriter contract.")]
    private static void WriteActualLines(TextWriter writer, string[] lines)
    {
        writer.WriteLine(string.Format(CultureInfo.InvariantCulture, "  Actual ({0} {1}):", lines.Length, lines.Length is 1 ? "line" : "lines"));
        var shown = Math.Min(lines.Length, LineDiffRenderer.MaxDifferingLines);
        for (var i = 0; i < shown; i++)
            writer.WriteLine("    " + lines[i]);

        if (lines.Length > shown)
            writer.WriteLine(string.Format(CultureInfo.InvariantCulture, "    ... ({0} more lines)", lines.Length - shown));
    }

    /// <summary>Writes the description of a mismatch: the diff, the scrubber suggestions for it, and how to rewrite the
    /// call.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="call">The call's file and line.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "MA0045:Do not use blocking calls in a sync method (need to make calling method async)", Justification = "A synchronous TextWriter contract.")]
    private void WriteMismatch(TextWriter writer, string call)
    {
        writer.WriteLine("Inline snapshot did not match.");
        writer.WriteLine("  Call: " + call);
        writer.WriteLine("  Diff: '-' lines are the inline snapshot's, '+' lines the actual value's");
        writer.WriteLine();
        writer.Write(_diff.Text);
        writer.Write(_diff.Suggestions);
        writer.WriteLine();
        writer.WriteLine(_sourceChanged ? SourceChangedAdvice : "To rewrite the inline snapshot with the actual value, set SNAPSHOT_ACCEPT=1 (in a non-CI shell) and run the test again.");
    }
}
