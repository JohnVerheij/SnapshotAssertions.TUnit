using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Assertions.Enums;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Which lines <see cref="LineAlignment"/> finds in both texts: as many as there can be, checked by looking at all
/// pairs of lines, and by their place when the texts have too little in common.
/// </summary>
[Category("Smoke")]
[Timeout(30_000)]
internal sealed class LineAlignmentTests
{
    /// <summary>The parts in which two short texts differ.</summary>
    /// <param name="expected">The expected lines, one character each.</param>
    /// <param name="actual">The actual lines.</param>
    /// <param name="parts">Each part as its expected and its actual lines.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments("", "", "")]
    [Arguments("abc", "abc", "")]
    [Arguments("abc", "axc", "b/x")]
    [Arguments("abc", "abxc", "/x")]
    [Arguments("abc", "xabc", "/x")]
    [Arguments("abc", "abcx", "/x")]
    [Arguments("abc", "ac", "b/")]
    [Arguments("abc", "", "abc/")]
    [Arguments("", "abc", "/abc")]
    [Arguments("abc", "xyz", "abc/xyz")]
    [Arguments("abc", "bca", "a/ /a")]
    [Arguments("aaa", "aa", "a/")]
    [Arguments("a{}b{}", "a{}c{}b{}", "/c{}")]
    [Arguments("abcdef", "xbcyef", "a/x d/y")]
    public async Task Compare_FindsTheParts(string expected, string actual, string parts, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var differences = LineAlignment.Compare(Lines(expected), Lines(actual));

        await Assert.That(string.Join(' ', differences.Select(part =>
                $"{expected[part.ExpectedFrom..part.ExpectedTo]}/{actual[part.ActualFrom..part.ActualTo]}")))
            .IsEqualTo(parts);
    }

    /// <summary>For texts of lines that come back often: the lines outside the parts are the same in both texts, there are as
    /// many of them as there can be, and no two parts touch.</summary>
    /// <param name="kinds">How many different lines there are.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(8)]
    public async Task Compare_KeepsAsManyLinesAsItCan(int kinds, CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        for (var number = 0; number < 3_000; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expected = LinesOf(number, kinds, length: number % 13);
            var actual = LinesOf(number + 7_919, kinds, length: number % 11);
            var differences = LineAlignment.Compare(expected, actual);
            var same = LineAlignment.SameLines(differences, expected.Length).ToArray();

            var areSame = Array.TrueForAll(same, line => string.Equals(expected[line.Expected], actual[line.Actual], StringComparison.Ordinal));
            var areAll = same.Length + differences.Sum(static part => part.ExpectedCount) == expected.Length
                && same.Length + differences.Sum(static part => part.ActualCount) == actual.Length;
            var touch = differences.Zip(differences.Skip(1)).Any(static pair => pair.First.ExpectedTo == pair.Second.ExpectedFrom);
            if (!areSame || !areAll || touch || same.Length != MostInCommon(expected, actual))
                failures.Add($"{string.Concat(expected)} / {string.Concat(actual)}");
        }

        await Assert.That(failures).IsEmpty();
    }

    /// <summary>With more changes than the search goes up to, lines are compared by their place, apart from those at the start
    /// and the end: a line that is in both texts, but further on in the actual one, is then not found. The documentation names
    /// the number, so it is written out here.</summary>
    /// <param name="removed">How many lines only the expected text has.</param>
    /// <param name="added">How many only the actual text has.</param>
    /// <param name="parts">How many parts differ.</param>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    [Arguments(500, 500, 2)]
    [Arguments(499, 501, 2)]
    [Arguments(500, 501, 1)]
    [Arguments(501, 501, 1)]
    public async Task Compare_TooManyChanges_ComparesByPlace(int removed, int added, int parts, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string[] expected = ["start", .. Numbered("e", removed - 1), "same", "e", "end"];
        string[] actual = ["start", .. Numbered("a", added), "same", "end"];

        var differences = LineAlignment.Compare(expected, actual);

        await Assert.That(differences).Count().IsEqualTo(parts);
        await Assert.That(differences[0].ExpectedFrom).IsEqualTo(1);
        await Assert.That(differences[^1].ExpectedTo).IsEqualTo(expected.Length - 1);
        await Assert.That(differences[^1].ActualTo).IsEqualTo(actual.Length - 1);
    }

    /// <summary>By their place too: a line that is in the same place is found, and the lines that one text has more are at the
    /// end.</summary>
    /// <param name="cancellationToken">The test's token.</param>
    [Test]
    public async Task Compare_ByPlace_FindsALineInTheSamePlace(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string[] few = [.. Numbered("e", 600), "same", .. Numbered("f", 10)];
        string[] many = [.. Numbered("a", 600), "same", .. Numbered("b", 700)];

        await Assert.That(LineAlignment.Compare(few, many))
            .IsEquivalentTo([new LineDifference(0, 600, 0, 600), new LineDifference(601, 10, 601, 700)], CollectionOrdering.Matching);
        await Assert.That(LineAlignment.Compare(many, few))
            .IsEquivalentTo([new LineDifference(0, 600, 0, 600), new LineDifference(601, 700, 601, 10)], CollectionOrdering.Matching);
    }

    /// <summary>Returns numbered lines.</summary>
    /// <param name="name">How each line starts.</param>
    /// <param name="count">How many.</param>
    /// <returns>The lines.</returns>
    private static IEnumerable<string> Numbered(string name, int count)
        => Enumerable.Range(0, count).Select(i => name + i.ToString(CultureInfo.InvariantCulture));

    /// <summary>Returns a line for each character.</summary>
    /// <param name="text">The characters.</param>
    /// <returns>The lines.</returns>
    private static string[] Lines(string text) => [.. text.Select(static character => character.ToString())];

    /// <summary>Returns lines that look random and are the same ones in each run.</summary>
    /// <param name="number">The number of the text.</param>
    /// <param name="kinds">How many different lines there are.</param>
    /// <param name="length">How many lines the text has.</param>
    /// <returns>The lines.</returns>
    private static string[] LinesOf(int number, int kinds, int length)
    {
        var state = ((uint)number * 2_654_435_761) + 12_345;
        var lines = new string[length];
        for (var i = 0; i < length; i++)
        {
            state = (state * 1_664_525) + 1_013_904_223;
            lines[i] = ((char)('a' + (state >> 16) % (uint)kinds)).ToString();
        }

        return lines;
    }

    /// <summary>Counts how many lines two texts can have in common, in their order, by looking at all pairs of lines.</summary>
    /// <param name="expected">The expected lines.</param>
    /// <param name="actual">The actual lines.</param>
    /// <returns>The number of lines.</returns>
    private static int MostInCommon(string[] expected, string[] actual)
    {
        // Entry j is for the first j actual lines, and the expected lines so far.
        var most = new int[actual.Length + 1];
        foreach (var line in expected)
        {
            var before = most.ToArray();
            for (var j = 1; j <= actual.Length; j++)
            {
                most[j] = string.Equals(line, actual[j - 1], StringComparison.Ordinal)
                    ? before[j - 1] + 1
                    : Math.Max(before[j], most[j - 1]);
            }
        }

        return most[actual.Length];
    }
}
