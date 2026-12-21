using System;
using System.Runtime.CompilerServices;
using SnapshotAssertions;
using SnapshotAssertions.TUnit;
using TUnit.Assertions.Core;

namespace TUnit.Assertions.Extensions;

/// <summary>
/// The inline snapshot entry point: the expected text is a string literal in the call itself, written there by accept
/// mode.
/// </summary>
public static class MatchesInlineSnapshotExtensions
{
    /// <summary>
    /// Asserts that the string is the expected text written in this call. With <c>SNAPSHOT_ACCEPT=1</c> (in a non-CI
    /// environment, or with <c>SNAPSHOT_ACCEPT_IN_CI=1</c>) a missing or different value is written into the call's
    /// string literal in the test source, and the assertion passes.
    /// </summary>
    /// <remarks>
    /// Line endings are not compared, so a source file checked out with CRLF matches; the final line break counts, as for
    /// file snapshots. Accept mode writes a one-line value as a regular literal (a raw literal when it holds a quote or
    /// backslash), several lines as a raw literal indented under the call, and a value with characters an editor could
    /// change or hide as one escaped literal. It rewrites
    /// only an absent argument, <see langword="null"/> or a string literal (regular, verbatim or raw, not interpolated or
    /// concatenated), and refuses with an <see cref="InvalidOperationException"/> what it cannot do safely: two calls on
    /// one line with the same value, one call reached with two different values in one test process, a call that
    /// another test process (such as the run of another target framework) gave a different value, or a source file that
    /// changed since the build. See <see cref="InlineSnapshotEvaluator"/> for the comparison and the rewrite.
    /// </remarks>
    /// <param name="source">The string source.</param>
    /// <param name="expected">The expected text, as a string literal (regular, verbatim or raw). Leave it out for a new
    /// snapshot; accept mode writes it.</param>
    /// <param name="expectedExpression">Filled by the compiler with the source text of <paramref name="expected"/>; do
    /// not pass it.</param>
    /// <param name="callerFilePath">Filled by the compiler; do not pass it.</param>
    /// <param name="callerLineNumber">Filled by the compiler; do not pass it.</param>
    /// <param name="callerMemberName">Filled by the compiler; do not pass it.</param>
    /// <returns>The assertion, to chain on or await.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    public static InlineSnapshotAssertion MatchesInlineSnapshot(
        this IAssertionSource<string> source,
        string? expected = null,
        [CallerArgumentExpression(nameof(expected))] string? expectedExpression = null,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0,
        [CallerMemberName] string callerMemberName = "")
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Context.ExpressionBuilder.Append(".MatchesInlineSnapshot(...)");
        var site = new InlineSnapshotSite
        {
            MethodName = nameof(MatchesInlineSnapshot),
            FilePath = callerFilePath,
            LineNumber = callerLineNumber,
            MemberName = callerMemberName,
            Expected = expected,
            ExpectedExpression = expectedExpression,
        };
        return new InlineSnapshotAssertion(source.Context, site);
    }
}
