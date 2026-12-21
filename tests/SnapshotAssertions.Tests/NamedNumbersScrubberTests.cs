using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins <see cref="Scrubbers.NamedNumbers(IEnumerable{string}, string)"/>: which numbers it replaces, which it leaves,
/// its argument checks, and that it gives the same text as the equivalent chain of
/// <see cref="Scrubbers.Pattern(string, string)"/> calls.
/// </summary>
[Category("Smoke")]
[Timeout(5_000)]
internal sealed class NamedNumbersScrubberTests
{
    private static readonly SnapshotScrubber Sample = Scrubbers.NamedNumbers(["Gen0", "x", "GC heap"], "n");

    /// <summary>The number after a name and an equals sign becomes the token; everything around it stays.</summary>
    /// <param name="input">The text to scrub.</param>
    /// <param name="expected">The scrubbed text.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("Gen0=5", "Gen0=<n>")]
    [Arguments("XGen0=5", "XGen0=5")]
    [Arguments("x=-3", "x=<n>")]
    [Arguments("x=1.25s", "x=<n>s")]
    [Arguments("x=12,5", "x=<n>,5")]
    [Arguments("x=1e5", "x=<n>e5")]
    [Arguments("x= 5", "x= 5")]
    [Arguments("x =5", "x =5")]
    [Arguments("GC heap=7 MB", "GC heap=<n> MB")]
    [Arguments("a.x=4", "a.x=<n>")]
    [Arguments("x=007", "x=<n>")]
    [Arguments("x=12.", "x=<n>.")]
    [Arguments("x=-", "x=-")]
    [Arguments("x=", "x=")]
    [Arguments("xy=5 yx=6", "xy=5 yx=6")]
    [Arguments("x=1,x=2;Gen0=3", "x=<n>,x=<n>;Gen0=<n>")]
    [Arguments("x=١٢", "x=١٢")]
    [Arguments("", "")]
    public async Task Sample_ScrubsNamedNumbers(string input, string expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Assert.That(Sample.Apply(input, new SnapshotScrubberState())).IsEqualTo(expected);
    }

    /// <summary>A name that ends another name never wins over it, whatever the order of the names.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task LongerName_WinsOverTheNameItEndsWith(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var shortFirst = Scrubbers.NamedNumbers(["heap", "GC heap"], "mb");
        var longFirst = Scrubbers.NamedNumbers(["GC heap", "heap"], "mb");

        await Assert.That(shortFirst.Apply("GC heap=7 heap=8", new SnapshotScrubberState())).IsEqualTo("GC heap=<mb> heap=<mb>");
        await Assert.That(longFirst.Apply("GC heap=7 heap=8", new SnapshotScrubberState())).IsEqualTo("GC heap=<mb> heap=<mb>");
    }

    /// <summary>A name that starts with another character than a word character matches right after a word character,
    /// regular-expression characters in a name are literal, and a duplicate name is harmless.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task NamesWithSymbols_AreLiteral(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scrubber = Scrubbers.NamedNumbers([".rate", "a+b", "(n)", "a+b"], "v");

        await Assert.That(scrubber.Apply("cpu.rate=3 a+b=4 aab=5 (n)=6", new SnapshotScrubberState()))
            .IsEqualTo("cpu.rate=<v> a+b=<v> aab=5 (n)=<v>");
    }

    /// <summary>The token is literal, so a <c>$</c> in the kind is not a substitution, and scrubbing twice changes
    /// nothing more.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Token_IsLiteral_AndScrubbingIsIdempotent(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scrubber = Scrubbers.NamedNumbers(["x"], "$1");
        var once = scrubber.Apply("x=3", new SnapshotScrubberState());

        await Assert.That(once).IsEqualTo("x=<$1>");
        await Assert.That(scrubber.Apply(once, new SnapshotScrubberState())).IsEqualTo(once);
    }

    /// <summary>The names are copied: changing the list afterwards does not change the scrubber.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Names_AreCopied(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var names = new List<string> { "a" };
        var scrubber = Scrubbers.NamedNumbers(names, "n");
        names[0] = "b";

        await Assert.That(scrubber.Apply("a=1 b=2", new SnapshotScrubberState())).IsEqualTo("a=<n> b=2");
    }

    /// <summary>Runtime-statistics lines scrubbed with one call per kind give the same text as one
    /// <see cref="Scrubbers.Pattern(string, string)"/> per name.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task SameOutput_AsOnePatternPerName(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string text = "uptime=12s ws=4096B heap=2048B gc0=3 gc1=1 gc2=0 tp_busy=2\n"
            + "UptimeSeconds=12 WorkingSetBytes=4096 HeapBytes=2048 Gen0Collections=3 Gen1Collections=1 Gen2Collections=0 ThreadPoolBusy=2\n";
        var patterns = Scrubbers.Combine(
            Scrubbers.Pattern(@"uptime=\d+s", "uptime=<seconds>s"),
            Scrubbers.Pattern(@"ws=\d+B", "ws=<bytes>B"),
            Scrubbers.Pattern(@"heap=\d+B", "heap=<bytes>B"),
            Scrubbers.Pattern(@"gc0=\d+", "gc0=<count>"),
            Scrubbers.Pattern(@"gc1=\d+", "gc1=<count>"),
            Scrubbers.Pattern(@"gc2=\d+", "gc2=<count>"),
            Scrubbers.Pattern(@"tp_busy=\d+", "tp_busy=<count>"),
            Scrubbers.Pattern(@"UptimeSeconds=\d+", "UptimeSeconds=<seconds>"),
            Scrubbers.Pattern(@"WorkingSetBytes=\d+", "WorkingSetBytes=<bytes>"),
            Scrubbers.Pattern(@"HeapBytes=\d+", "HeapBytes=<bytes>"),
            Scrubbers.Pattern(@"Gen0Collections=\d+", "Gen0Collections=<count>"),
            Scrubbers.Pattern(@"Gen1Collections=\d+", "Gen1Collections=<count>"),
            Scrubbers.Pattern(@"Gen2Collections=\d+", "Gen2Collections=<count>"),
            Scrubbers.Pattern(@"ThreadPoolBusy=\d+", "ThreadPoolBusy=<count>"));
        var named = Scrubbers.Combine(
            Scrubbers.NamedNumbers(["uptime", "UptimeSeconds"], "seconds"),
            Scrubbers.NamedNumbers(["ws", "heap", "WorkingSetBytes", "HeapBytes"], "bytes"),
            Scrubbers.NamedNumbers(["gc0", "gc1", "gc2", "tp_busy", "Gen0Collections", "Gen1Collections", "Gen2Collections", "ThreadPoolBusy"], "count"));

        var expected = patterns.Apply(text, new SnapshotScrubberState());
        await Assert.That(named.Apply(text, new SnapshotScrubberState())).IsEqualTo(expected);
        await Assert.That(expected).DoesNotContain("12");
    }

    /// <summary>A null argument, a null name and a null input or state are refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task NullArguments_Throw(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Assert.That(() => Scrubbers.NamedNumbers(null!, "n")).Throws<ArgumentNullException>();
        await Assert.That(() => Scrubbers.NamedNumbers(["a"], null!)).Throws<ArgumentNullException>();
        var nullName = await Assert.That(() => Scrubbers.NamedNumbers(["a", null!], "n")).Throws<ArgumentNullException>();
        await Assert.That(nullName!.ParamName).IsEqualTo("names");
        await Assert.That(() => Sample.Apply(null!, new SnapshotScrubberState())).Throws<ArgumentNullException>();
        await Assert.That(() => Sample.Apply("x=1", null!)).Throws<ArgumentNullException>();
    }

    /// <summary>An empty list, an empty name, a name with <c>=</c> or a line break, and a kind that is empty or holds
    /// an angle bracket or a line break are refused.</summary>
    /// <param name="names">The names.</param>
    /// <param name="kind">The kind.</param>
    /// <param name="parameter">The parameter the exception names.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(new string[0], "n", "names")]
    [Arguments(new[] { "" }, "n", "names")]
    [Arguments(new[] { "a=b" }, "n", "names")]
    [Arguments(new[] { "a\nb" }, "n", "names")]
    [Arguments(new[] { "a\rb" }, "n", "names")]
    [Arguments(new[] { "a" }, "", "kind")]
    [Arguments(new[] { "a" }, "<n", "kind")]
    [Arguments(new[] { "a" }, "n>", "kind")]
    [Arguments(new[] { "a" }, "n\n", "kind")]
    [Arguments(new[] { "a" }, "n\r", "kind")]
    public async Task InvalidArguments_Throw(string[] names, string kind, string parameter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var exception = await Assert.That(() => Scrubbers.NamedNumbers(names, kind)).Throws<ArgumentException>();
        await Assert.That(exception!.ParamName).IsEqualTo(parameter);
    }
}
