using System;
using System.Collections.Generic;

namespace SnapshotAssertions;

/// <summary>
/// Finds which lines two texts have in common, in their order, so that an added or removed line is one difference and the lines
/// after it still match. It looks for the fewest lines that have to be removed and added, with the algorithm of Myers, as other
/// diff tools do.
/// </summary>
internal static class LineAlignment
{
    /// <summary>The most lines to remove and add that the search goes up to, as its memory grows with the square of that number,
    /// and its time with it and with the number of lines. Texts with more differences are compared line by line, apart from the
    /// same lines at their start and end.</summary>
    internal const int MostChanges = 1_000;

    /// <summary>Returns the parts in which two texts differ, in their order.</summary>
    /// <param name="expected">The expected lines.</param>
    /// <param name="actual">The actual lines.</param>
    /// <returns>The parts; none when the lines are the same.</returns>
    internal static List<LineDifference> Compare(string[] expected, string[] actual)
    {
        var start = CountSame(expected, 0, actual, 0);
        var mostAtEnd = Math.Min(expected.Length, actual.Length) - start;
        var end = 0;
        while (end < mostAtEnd && AreSame(expected[^(end + 1)], actual[^(end + 1)]))
            end++;

        var removed = new bool[expected.Length];
        var added = new bool[actual.Length];
        ReadOnlySpan<string> expectedPart = expected.AsSpan()[start..^end];
        ReadOnlySpan<string> actualPart = actual.AsSpan()[start..^end];
        if (!TryMarkFewest(expectedPart, actualPart, removed.AsSpan(start), added.AsSpan(start)))
            MarkByPlace(expectedPart, actualPart, removed.AsSpan(start), added.AsSpan(start));
        return Collect(removed, added);
    }

    /// <summary>Returns the lines that two texts have in common, as the index in each of them.</summary>
    /// <param name="differences">The parts in which they differ.</param>
    /// <param name="expectedCount">How many lines the expected text has.</param>
    /// <returns>The indexes, in their order.</returns>
    internal static IEnumerable<(int Expected, int Actual)> SameLines(List<LineDifference> differences, int expectedCount)
    {
        var (expected, actual) = (0, 0);
        foreach (var difference in differences)
        {
            while (expected < difference.ExpectedFrom)
                yield return (expected++, actual++);
            (expected, actual) = (difference.ExpectedTo, difference.ActualTo);
        }

        while (expected < expectedCount)
            yield return (expected++, actual++);
    }

    /// <summary>Marks the fewest lines that have to be removed and added.</summary>
    /// <param name="expected">The expected lines.</param>
    /// <param name="actual">The actual lines.</param>
    /// <param name="removed">Gets <see langword="true"/> for each expected line that has to be removed.</param>
    /// <param name="added">Gets <see langword="true"/> for each actual line that has to be added.</param>
    /// <returns><see langword="false"/>, with nothing marked, when there are more than <see cref="MostChanges"/>.</returns>
    private static bool TryMarkFewest(ReadOnlySpan<string> expected, ReadOnlySpan<string> actual, Span<bool> removed, Span<bool> added)
    {
        // Entry i of step n is for n changes of which i are removals: how many expected lines they get past at most.
        var steps = new List<int[]>();
        for (var changes = 0; changes <= Math.Min(expected.Length + actual.Length, MostChanges); changes++)
        {
            var step = new int[changes + 1];
            for (var removals = 0; removals <= changes; removals++)
            {
                var passed = changes is 0 ? 0 : PassedAfter(steps[^1], removals);
                var surplus = SurplusOf(changes, removals);
                passed += CountSame(expected, passed, actual, passed - surplus);
                if (passed == expected.Length && passed - surplus == actual.Length)
                {
                    MarkBack(steps, removals, removed, added);
                    return true;
                }

                step[removals] = passed;
            }

            steps.Add(step);
        }

        return false;
    }

    /// <summary>Counts the lines that are the same from a place in each text on, up to the first that is not.</summary>
    /// <param name="expected">The expected lines.</param>
    /// <param name="expectedFrom">The first one to compare; it can be past the last line.</param>
    /// <param name="actual">The actual lines.</param>
    /// <param name="actualFrom">The first one to compare; it can be past the last line.</param>
    /// <returns>The number of lines.</returns>
    private static int CountSame(ReadOnlySpan<string> expected, int expectedFrom, ReadOnlySpan<string> actual, int actualFrom)
    {
        var count = 0;
        while (expectedFrom + count < expected.Length && actualFrom + count < actual.Length
            && AreSame(expected[expectedFrom + count], actual[actualFrom + count]))
        {
            count++;
        }

        return count;
    }

    /// <summary>Walks back from the end over the steps, and marks the line that each of them removed or added.</summary>
    /// <param name="steps">The steps before the last one.</param>
    /// <param name="removals">How many of the changes are removals.</param>
    /// <param name="removed">Gets the removed lines.</param>
    /// <param name="added">Gets the added lines.</param>
    private static void MarkBack(List<int[]> steps, int removals, Span<bool> removed, Span<bool> added)
    {
        for (var changes = steps.Count; changes > 0; changes--)
        {
            var before = steps[changes - 1];
            if (IsAddition(before, removals))
            {
                added[before[removals] - SurplusOf(changes - 1, removals)] = true;
            }
            else
            {
                removals--;
                removed[before[removals]] = true;
            }
        }
    }

    /// <summary>Returns how many expected lines a step gets past before the lines that are the same: all that the step before it
    /// got past, and one more when it removes a line.</summary>
    /// <param name="before">The step before it.</param>
    /// <param name="removals">How many of its changes are removals.</param>
    /// <returns>The number of lines.</returns>
    private static int PassedAfter(int[] before, int removals)
        => IsAddition(before, removals) ? before[removals] : before[removals - 1] + 1;

    /// <summary>Whether a step gets furthest by adding a line rather than by removing one.</summary>
    /// <param name="before">The step before it.</param>
    /// <param name="removals">How many of its changes are removals.</param>
    /// <returns>Whether it does.</returns>
    private static bool IsAddition(int[] before, int removals)
        => removals is 0 || (removals < before.Length && before[removals - 1] < before[removals]);

    /// <summary>Returns how many more expected than actual lines a number of changes gets past.</summary>
    /// <param name="changes">The number of changes.</param>
    /// <param name="removals">How many of them are removals; the others are additions.</param>
    /// <returns>The number, below 0 when there are more actual lines.</returns>
    private static int SurplusOf(int changes, int removals) => (2 * removals) - changes;

    /// <summary>Marks each line that is not the same as the one in the same place.</summary>
    /// <param name="expected">The expected lines.</param>
    /// <param name="actual">The actual lines.</param>
    /// <param name="removed">Gets the expected lines that differ.</param>
    /// <param name="added">Gets the actual lines that differ.</param>
    private static void MarkByPlace(ReadOnlySpan<string> expected, ReadOnlySpan<string> actual, Span<bool> removed, Span<bool> added)
    {
        var both = Math.Min(expected.Length, actual.Length);
        for (var i = 0; i < both; i++)
        {
            if (!AreSame(expected[i], actual[i]))
                removed[i] = added[i] = true;
        }

        removed[both..expected.Length].Fill(value: true);
        added[both..actual.Length].Fill(value: true);
    }

    /// <summary>Returns the parts that marked lines form.</summary>
    /// <param name="removed">Which expected lines are marked.</param>
    /// <param name="added">Which actual lines are marked.</param>
    /// <returns>The parts, in their order.</returns>
    private static List<LineDifference> Collect(bool[] removed, bool[] added)
    {
        var differences = new List<LineDifference>();
        var (expected, actual) = (0, 0);
        while (expected < removed.Length || actual < added.Length)
        {
            var (expectedFrom, actualFrom) = (expected, actual);
            while (expected < removed.Length && removed[expected])
                expected++;
            while (actual < added.Length && added[actual])
                actual++;
            if (expected > expectedFrom || actual > actualFrom)
            {
                differences.Add(new LineDifference(expectedFrom, expected - expectedFrom, actualFrom, actual - actualFrom));
            }
            else
            {
                expected++;
                actual++;
            }
        }

        return differences;
    }

    /// <summary>Whether two lines are the same.</summary>
    /// <param name="expected">The expected line.</param>
    /// <param name="actual">The actual line.</param>
    /// <returns>Whether they are.</returns>
    private static bool AreSame(string expected, string actual) => string.Equals(expected, actual, StringComparison.Ordinal);
}
