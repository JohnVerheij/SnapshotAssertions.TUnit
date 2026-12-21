using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins <see cref="InlineSnapshotLocator"/> (calls and their argument, member bodies, the rewritable check) and
/// <see cref="SourcePathResolver"/>.
/// </summary>
[Category("Smoke")]
[Timeout(10_000)]
internal sealed class InlineSnapshotLocatorTests
{
    /// <summary>The first argument of a call is classified, and its text found; a method or parameter name written with
    /// the escaping <c>@</c> or a Unicode escape is the same name, and neither <c>@null</c> nor <c>\u006Eull</c> is the
    /// keyword.</summary>
    /// <param name="call">The call's source text.</param>
    /// <param name="kind">The argument's kind.</param>
    /// <param name="argument">The argument's text, or <see langword="null"/> for none.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("M()", InlineArgumentKind.Absent, null)]
    [Arguments("M( )", InlineArgumentKind.Absent, null)]
    [Arguments("M(null)", InlineArgumentKind.Null, "null")]
    [Arguments("M(\"a\")", InlineArgumentKind.Literal, "\"a\"")]
    [Arguments("M( @\"a\" , x)", InlineArgumentKind.Literal, "@\"a\"")]
    [Arguments("M(expected: \"a\")", InlineArgumentKind.Literal, "\"a\"")]
    [Arguments("@M(\"a\")", InlineArgumentKind.Literal, "\"a\"")]
    [Arguments("M(@expected: \"a\")", InlineArgumentKind.Literal, "\"a\"")]
    [Arguments("M(@null)", InlineArgumentKind.Other, "@null")]
    [Arguments("\\u004D(\"a\")", InlineArgumentKind.Literal, "\"a\"")]
    [Arguments("@\\U0000004D(\"a\")", InlineArgumentKind.Literal, "\"a\"")]
    [Arguments("M(\\u0065xpected: \"a\")", InlineArgumentKind.Literal, "\"a\"")]
    [Arguments("M(\\u006Eull)", InlineArgumentKind.Other, "\\u006Eull")]
    [Arguments("M\\u00AD(\"a\")", InlineArgumentKind.Literal, "\"a\"")]
    [Arguments("M\u200B(\"a\")", InlineArgumentKind.Literal, "\"a\"")]
    [Arguments("M(\n    \"\"\"\n    a\n    \"\"\")", InlineArgumentKind.Literal, "\"\"\"\n    a\n    \"\"\"")]
    [Arguments("M(Text)", InlineArgumentKind.Other, "Text")]
    [Arguments("M(\"a\" + \"b\")", InlineArgumentKind.Other, "\"a\" + \"b\"")]
    [Arguments("M($\"a{b}\")", InlineArgumentKind.Other, "$\"a{b}\"")]
    [Arguments("M(F(1, 2), 3)", InlineArgumentKind.Other, "F(1, 2)")]
    [Arguments("M(callerLineNumber: 3)", InlineArgumentKind.Other, "")]
    [Arguments("M(", InlineArgumentKind.Absent, null)]
    [Arguments("M(\"a\"", InlineArgumentKind.Literal, "\"a\"")]
    public async Task FindCalls_ClassifiesTheArgument(string call, InlineArgumentKind kind, string? argument, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var text = "x." + call;
        var tokens = Scan(text);

        var calls = InlineSnapshotLocator.FindCalls(text, tokens, "M", 0, tokens.Count - 1);

        await Assert.That(calls).Count().IsEqualTo(1);
        await Assert.That(calls[0].Kind).IsEqualTo(kind);
        await Assert.That(calls[0].Line).IsEqualTo(1);
        await Assert.That(InlineSnapshotLocator.ArgumentText(text, calls[0])).IsEqualTo(argument);
    }

    /// <summary>An absent argument's span is the insertion point right after the opening parenthesis.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task AbsentArgument_InsertsAfterTheParenthesis(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string text = "a.M ( );";
        var tokens = Scan(text);

        var call = InlineSnapshotLocator.FindCalls(text, tokens, "M", 0, tokens.Count - 1).Single();

        await Assert.That(call.ArgumentStart).IsEqualTo(text.IndexOf('(', StringComparison.Ordinal) + 1);
        await Assert.That(call.ArgumentLength).IsEqualTo(0);
    }

    /// <summary>A name in a string or comment, a name without a parenthesis, and another name are not calls; calls are
    /// only found in the range given.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task FindCalls_OnlyCallsInTheRange(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string text = "\"M()\"; // M()\nM; N(); M(1);\nM(2);";
        var tokens = Scan(text);

        var all = InlineSnapshotLocator.FindCalls(text, tokens, "M", 0, tokens.Count - 1);
        var firstLine = InlineSnapshotLocator.FindCalls(text, tokens, "M", 0, 8);

        await Assert.That(all.Select(c => c.Line)).IsEquivalentTo([2, 3]);
        await Assert.That(firstLine.Select(c => c.Line)).IsEquivalentTo([2]);
    }

    /// <summary>The bodies of methods and local functions with a name are found, block or expression bodied, generic
    /// or with constraints, or with the name written as <c>@T</c>; a call of the name, an object creation and a name
    /// without a body are not.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task FindMemberBodies_FindsDeclarations(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string text = """
            class C
            {
                void T() { A(); }
                int T(int x) => B(x);
                void T<U>(U u) where U : class { D(); }
                string T(long l) => F(() => { var q = "e"; return q; }).G();
                void Other() { T(); var c = new T(1) { }; if (T(2)) { E(); } }
                abstract void T(string s);
                void @T(char c) { H(); }
            }
            """;
        var tokens = Scan(text);

        var bodies = InlineSnapshotLocator.FindMemberBodies(text, tokens, "T");

        var bodyTexts = bodies.Select(b => text[tokens[b.First].Start..tokens[b.Last].End]).ToList();
        await Assert.That(bodyTexts).IsEquivalentTo(["{ A(); }", "=> B(x);", "{ D(); }", "=> F(() => { var q = \"e\"; return q; }).G();", "{ H(); }"]);
    }

    /// <summary>A body that is not closed ends at the last token.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task FindMemberBodies_UnclosedBodyEndsAtTheLastToken(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string text = "void T() { A(); void U<V(int x) => y";
        var tokens = Scan(text);

        var bodies = InlineSnapshotLocator.FindMemberBodies(text, tokens, "T");
        var unclosedGeneric = InlineSnapshotLocator.FindMemberBodies(text, tokens, "U");

        await Assert.That(bodies.Single().Last).IsEqualTo(tokens.Count - 1);
        await Assert.That(unclosedGeneric).IsEmpty();
        await Assert.That(InlineSnapshotLocator.FindMemberBodies("void T() =>", Scan("void T() =>"), "T").Single().Last).IsEqualTo(5);
        await Assert.That(InlineSnapshotLocator.FindMemberBodies("void T() where", Scan("void T() where"), "T")).IsEmpty();
        await Assert.That(InlineSnapshotLocator.FindMemberBodies("T", Scan("T"), "T")).IsEmpty();
    }

    /// <summary>Only no argument, <see langword="null"/> (exactly: with <c>@</c>, a Unicode escape or a format
    /// character it is an identifier) and a string literal without interpolation can be rewritten.</summary>
    /// <param name="expression">The expression.</param>
    /// <param name="rewritable">Whether it can be rewritten.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(null, true)]
    [Arguments("null", true)]
    [Arguments("\"a\"", true)]
    [Arguments("@\"a\"", true)]
    [Arguments("\"\"\"\n    a\n    \"\"\"", true)]
    [Arguments("$\"a\"", false)]
    [Arguments("\"a\" + \"b\"", false)]
    [Arguments("Text", false)]
    [Arguments("default", false)]
    [Arguments("@null", false)]
    [Arguments("nu\u00ADll", false)]
    [Arguments("\\u006Eull", false)]
    [Arguments("\"a", false)]
    [Arguments("", false)]
    public async Task IsRewritable(string? expression, bool rewritable, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Assert.That(InlineSnapshotLocator.IsRewritable(expression)).IsEqualTo(rewritable);
    }

    /// <summary>An existing path resolves to itself; a mapped path resolves under the nearest folder above the base
    /// folder that holds it; anything else does not resolve.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task SourcePathResolver_ResolvesExistingAndMappedPaths(CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), "inline-resolver-" + Guid.NewGuid().ToString("N"));
        var binary = Directory.CreateDirectory(Path.Combine(root, "tests", "App.Tests", "bin", "Debug", "net10.0")).FullName;
        try
        {
            var source = Path.Combine(root, "tests", "App.Tests", "CallTests.cs");
            await File.WriteAllTextAsync(source, "class C { }", ct);

            await Assert.That(SourcePathResolver.Resolve(source, binary)).IsEqualTo(Path.GetFullPath(source));
            await Assert.That(SourcePathResolver.Resolve("/_/tests/App.Tests/CallTests.cs", binary)).IsEqualTo(Path.GetFullPath(source));
            await Assert.That(SourcePathResolver.Resolve("/_2/tests/App.Tests/CallTests.cs", binary)).IsEqualTo(Path.GetFullPath(source));
            await Assert.That(SourcePathResolver.Resolve("/_/tests/App.Tests/Missing.cs", binary)).IsNull();
            await Assert.That(SourcePathResolver.Resolve(Path.Combine(root, "Missing.cs"), binary)).IsNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Line breaks of any form become line feeds.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task WithLineFeeds(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Assert.That(InlineSnapshotLocator.WithLineFeeds("a\r\nb\rc\nd")).IsEqualTo("a\nb\nc\nd");
    }

    /// <summary>Scans a text that must be read without a problem.</summary>
    /// <param name="text">The source.</param>
    /// <returns>The tokens.</returns>
    private static IReadOnlyList<CSharpToken> Scan(string text)
    {
        if (!CSharpSourceScanner.TryScan(text, out var tokens, out var error))
            throw new InvalidOperationException($"line {error.Line}: {error.Reason}");
        return tokens;
    }

    /// <summary>A name matches at the start of a text with any of its characters written as a Unicode escape and with
    /// format characters anywhere in it or after it, and its written length is returned; a text that ends inside the
    /// name, or differs, does not match.</summary>
    /// <param name="text">The text.</param>
    /// <param name="matches">Whether the text starts with the name.</param>
    /// <param name="length">The written length when it matches.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("Name(", true, 4)]
    [Arguments("N\\u0061me(", true, 9)]
    [Arguments("\\U0000004Eame", true, 13)]
    [Arguments("Na", false, 0)]
    [Arguments("Nome", false, 0)]
    [Arguments("N\\u0062me", false, 0)]
    [Arguments("\\UFFFFFFFFame", false, 0)]
    [Arguments("Na\\u00ADme(", true, 10)]
    [Arguments("Na\u200Bme(", true, 5)]
    [Arguments("Name\\u00AD\u200B(", true, 11)]
    public async Task StartsWithName(string text, bool matches, int length, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var result = InlineSnapshotLocator.StartsWithName(text, "Name", out var written);

        await Assert.That(result).IsEqualTo(matches);
        if (matches)
            await Assert.That(written).IsEqualTo(length);
    }
}
