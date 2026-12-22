using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins <see cref="CSharpSourceScanner"/>: every string form is one token, text inside literals and comments is never a
/// token of its own, lines are counted as the compiler counts them, and an unclosed construct is reported with its line.
/// </summary>
[Category("Smoke")]
[Timeout(30_000)]
internal sealed class CSharpSourceScannerTests
{
    /// <summary>Each literal form is one token of the expected kind, and the call after it is still found.</summary>
    /// <param name="literal">The literal's source text.</param>
    /// <param name="kind">Its token kind.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("\"a\\\"b\"", CSharpTokenKind.StringLiteral)]
    [Arguments("@\"a\"\"b\"", CSharpTokenKind.StringLiteral)]
    [Arguments("@\"\"\"\"", CSharpTokenKind.StringLiteral)]
    [Arguments("@\"\"\"\"\"\"\"x\"", CSharpTokenKind.StringLiteral)]
    [Arguments("@\"\"", CSharpTokenKind.StringLiteral)]
    [Arguments("\"\"", CSharpTokenKind.StringLiteral)]
    [Arguments("\"\"\"a \"\" b\"\"\"", CSharpTokenKind.StringLiteral)]
    [Arguments("\"\"\"\"a\"\"\"b\"\"\"\"", CSharpTokenKind.StringLiteral)]
    [Arguments("\"\"\"\n    a\n    \"\"\"", CSharpTokenKind.StringLiteral)]
    [Arguments("\"abc\"u8", CSharpTokenKind.StringLiteral)]
    [Arguments("$\"a{b}c\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$\"{{a}} {(x ? \"y\" : \"z\")} {d[\"k\"]:N2}\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$@\"a{b}\"\"c\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("@$\"a{b}\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$@\"\"\"{a}\"\"\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$@\"\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$\"\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$\"{$\"{x}\"}\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$\"{x switch { 1 => \"a\", _ => \"}\" }}\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$\"{x /* } */}\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$\"{'}'}\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$\"\"\"a {b} \"\" c\"\"\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$$\"\"\"{a} {{b}} {{{c}}}\"\"\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("$$\"\"\"{{x:F2}}\"\"\"", CSharpTokenKind.InterpolatedString)]
    [Arguments("'a'", CSharpTokenKind.CharLiteral)]
    [Arguments("'\\''", CSharpTokenKind.CharLiteral)]
    [Arguments("'\"'", CSharpTokenKind.CharLiteral)]
    public async Task Literal_IsOneToken(string literal, CSharpTokenKind kind, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var text = "x = " + literal + "; M(";

        var tokens = Scan(text);

        var token = tokens.Single(t => t.Start == 4);
        await Assert.That(token.Kind).IsEqualTo(kind);
        await Assert.That(text.Substring(token.Start, token.Length)).IsEqualTo(literal);
        await Assert.That(Texts(text, tokens).TakeLast(3)).IsEquivalentTo([";", "M", "("]);
    }

    /// <summary>Comments, preprocessor lines and literals hide calls; code around them is read.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CommentsAndPreprocessorLines_AreSkipped(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string text = "// M(\"\n/* M( \" */ a\n  #if DEBUG \" '\nb #c\n";

        var tokens = Scan(text);

        await Assert.That(Texts(text, tokens)).IsEquivalentTo(["a", "b", "#", "c"]);
    }

    /// <summary>Identifiers, verbatim identifiers, numbers and punctuation.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task WordsNumbersAndPunctuation(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string text = "@class _x9 é 1.5e3 0x1F .5 a.b 1..2 =>";

        var tokens = Scan(text);

        await Assert.That(Texts(text, tokens)).IsEquivalentTo(["@class", "_x9", "é", "1.5e3", "0x1F", ".5", "a", ".", "b", "1", ".", ".2", "=", ">"]);
        await Assert.That(tokens[3].Kind).IsEqualTo(CSharpTokenKind.Other);
        await Assert.That(tokens[^1].Kind).IsEqualTo(CSharpTokenKind.Punctuation);
    }

    /// <summary>A <c>$</c> or <c>@</c> at the end of the text is punctuation, not the start of a literal.</summary>
    /// <param name="text">The source.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("a $")]
    [Arguments("a @")]
    [Arguments("a $@")]
    public async Task PrefixAtTheEnd_IsPunctuation(string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var tokens = Scan(text);

        await Assert.That(tokens.Skip(1).All(t => t.Kind is CSharpTokenKind.Punctuation)).IsTrue();
        await Assert.That(tokens.Count).IsEqualTo(text.Length - 1);
    }

    /// <summary>Lines are counted as the compiler counts them: CRLF is one line break, and CR, LF, U+0085, U+2028 and
    /// U+2029 each are one.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Lines_CountedAsTheCompilerDoes(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string text = "a\r\nb\rc\nd\u0085e\u2028f\u2029g";

        var tokens = Scan(text);

        await Assert.That(tokens.Select(t => t.Line)).IsEquivalentTo([1, 2, 3, 4, 5, 6, 7]);
    }

    /// <summary>A multi-line literal's token is on the line it starts on, and the next token on its own line.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task MultiLineLiteral_LinesOfTheTokensAfterIt(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string text = "M(\"\"\"\n    a\n    \"\"\");\nN();";

        var tokens = Scan(text);

        await Assert.That(tokens.First(t => t.Kind is CSharpTokenKind.StringLiteral).Line).IsEqualTo(1);
        await Assert.That(tokens.Single(t => text[t.Start] is 'N').Line).IsEqualTo(4);
    }

    /// <summary>An unclosed construct is reported with the line it starts on.</summary>
    /// <param name="text">The source.</param>
    /// <param name="line">The line of the construct.</param>
    /// <param name="reason">A part of the reason.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("a\n\"b", 2, "string literal is not closed")]
    [Arguments("\"b\nc\"", 1, "not closed on its line")]
    [Arguments("@\"b", 1, "verbatim string literal is not closed")]
    [Arguments("x\n\"\"\"\nb", 2, "raw string literal is not closed")]
    [Arguments("$\"a", 1, "interpolated string literal is not closed")]
    [Arguments("$\"a\nb\"", 1, "not closed on its line")]
    [Arguments("$\"{a", 1, "interpolation hole is not closed")]
    [Arguments("$\"{a:F2", 1, "interpolation hole is not closed")]
    [Arguments("$\"{\"a", 1, "string literal is not closed")]
    [Arguments("$\"{'a}\"", 1, "character literal is not closed")]
    [Arguments("$\"{/* a}\"", 1, "/* has no */")]
    [Arguments("$@\"a", 1, "interpolated string literal is not closed")]
    [Arguments("a /* b", 1, "/* has no */")]
    [Arguments("$\"\"\"{a", 1, "interpolation hole is not closed")]
    [Arguments("'a", 1, "character literal is not closed")]
    public async Task Unclosed_IsReported(string text, int line, string reason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var ok = CSharpSourceScanner.TryScan(text, out _, out var error);

        await Assert.That(ok).IsFalse();
        await Assert.That(error.Line).IsEqualTo(line);
        await Assert.That(error.Reason).Contains(reason);
    }

    /// <summary>Every C# file of this repository is read without a problem, with its braces balanced outside literals:
    /// a broad check that no form of literal or comment derails the scanner.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task RepositorySources_AreReadWithBalancedBraces(CancellationToken ct)
    {
        var root = FindRepositoryRoot();
        var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        await Assert.That(files.Count).IsGreaterThan(50);

        foreach (var file in files)
        {
            var text = await File.ReadAllTextAsync(file, ct);
            var ok = CSharpSourceScanner.TryScan(text, out var tokens, out var error);
            await Assert.That(ok).IsTrue().Because($"{file}:{error.Line}: {error.Reason}");
            var balance = tokens.Count(t => t.Kind is CSharpTokenKind.Punctuation && text[t.Start] is '{')
                - tokens.Count(t => t.Kind is CSharpTokenKind.Punctuation && text[t.Start] is '}');
            await Assert.That(balance).IsEqualTo(0).Because(file);
        }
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

    /// <summary>Returns the texts of tokens.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The tokens.</param>
    /// <returns>The texts.</returns>
    private static List<string> Texts(string text, IReadOnlyList<CSharpToken> tokens)
        => tokens.Select(t => text.Substring(t.Start, t.Length)).ToList();

    /// <summary>Finds the repository root: the nearest folder above the test binary with the solution file.</summary>
    /// <returns>The root.</returns>
    private static string FindRepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "SnapshotAssertions.TUnit.slnx")))
                return folder.FullName;
        }

        throw new InvalidOperationException("The repository root was not found above " + AppContext.BaseDirectory);
    }

    /// <summary>A <c>#line</c> directive with a line number or a span renumbers lines; <c>#line default</c>, <c>#line
    /// hidden</c>, a bare <c>#line</c> and other directives do not, and the scan reports only directives outside
    /// literals and comments (after white space, a byte order mark or an end-of-file character).</summary>
    /// <param name="directive">The preprocessor line.</param>
    /// <param name="renumbers">Whether it renumbers lines.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("#line 5", true)]
    [Arguments("# \t line\t(1, 1) - (1, 9) \"a.cs\"", true)]
    [Arguments("#\u00A0line\u00A05", true)]
    [Arguments("#\u2003line\u3000(1, 1) - (1, 9) \"a.cs\"", true)]
    [Arguments("#\u00A0line\u00A0default", false)]
    [Arguments("#line\u00A0hidden", false)]
    [Arguments("#line default", false)]
    [Arguments("#line hidden", false)]
    [Arguments("#line", false)]
    [Arguments("#lines 5", false)]
    [Arguments("#pragma warning disable CS0168", false)]
    public async Task RenumbersLines(string directive, bool renumbers, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        CSharpSourceScanner.TryScan("class C\n{\n\uFEFF\u001A" + directive + "\n}\n", out _, out _, out var asDirective);
        CSharpSourceScanner.TryScan("class C\n{\n    string s = \"\"\"\n    " + directive + "\n    \"\"\"; /*\n" + directive + "\n*/\n}\n", out _, out _, out var inLiteralOrComment);

        await Assert.That(CSharpSourceScanner.RenumbersLines(directive)).IsEqualTo(renumbers);
        await Assert.That(asDirective).IsEqualTo(renumbers);
        await Assert.That(inLiteralOrComment).IsFalse();
    }

    /// <summary>Every character is tried after the <c>#</c> and after <c>line</c>: a <c>#line</c> directive is seen
    /// exactly when it is white space to C#, a space separator (Unicode class Zs), a horizontal or vertical tab or a form
    /// feed, as the language says, or a byte order mark or end-of-file character, which the compiler also skips; except a
    /// byte order mark right after <c>line</c>, which, as a format character, continues the name, as any character that
    /// can continue a name does (the compiler reads <c>line\uFEFF</c> and <c>line\u00AD</c> as other names). Checked
    /// against the compiler for every character. Line ends are left out: a preprocessor line never holds one.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task RenumbersLines_AfterAnyWhiteSpace(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var wrong = new List<string>();
        for (var code = 0; code <= char.MaxValue; code++)
        {
            var c = (char)code;
            if (c is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029')
                continue;

            var whiteSpace = c is '\t' or '\v' or '\f' or '\uFEFF' or '\u001A'
                || char.GetUnicodeCategory(c) is UnicodeCategory.SpaceSeparator;
            if (CSharpSourceScanner.RenumbersLines($"#{c}line{c}5") != (whiteSpace && c is not '\uFEFF')
                || CSharpSourceScanner.RenumbersLines($"#{c}line 5") != whiteSpace
                || CSharpSourceScanner.RenumbersLines($"#{c}line{c}default"))
            {
                wrong.Add(code.ToString("X4", CultureInfo.InvariantCulture));
            }
        }

        await Assert.That(wrong).IsEmpty();
        await Assert.That(CSharpSourceScanner.RenumbersLines("#line\uFEFF 5")).IsFalse();
        await Assert.That(CSharpSourceScanner.RenumbersLines("#line\u00AD 5")).IsFalse();
        await Assert.That(CSharpSourceScanner.RenumbersLines("#\uFEFFline 5")).IsTrue();
        await Assert.That(CSharpSourceScanner.RenumbersLines("#line\uFEFF(1, 1) - (1, 9) \"a.cs\"")).IsFalse();
        await Assert.That(CSharpSourceScanner.RenumbersLines("#line5")).IsFalse();
    }

    /// <summary>A Unicode escape is part of an identifier, at its start, after <c>@</c> or inside it, and so are format
    /// characters, combining marks and connecting characters; a backslash that does not start a whole escape is
    /// not.</summary>
    /// <param name="text">The text.</param>
    /// <param name="identifier">The first token's text, an identifier.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("Matches\\u0049nline(", "Matches\\u0049nline")]
    [Arguments("\\u0041bc.d", "\\u0041bc")]
    [Arguments("@\\u0041b c", "@\\u0041b")]
    [Arguments("a\\U00000042c;", "a\\U00000042c")]
    [Arguments("ab\\u00G1", "ab")]
    [Arguments("ab\\u00", "ab")]
    [Arguments("ab\\x0041", "ab")]
    [Arguments("Matches\u200BInline(", "Matches\u200BInline")]
    [Arguments("a\u0301b\u203Fc d", "a\u0301b\u203Fc")]
    [Arguments("a\u0903b c", "a\u0903b")]
    [Arguments("\u2160x y", "\u2160x")]
    [Arguments("Matches\uFEFFInline(", "Matches\uFEFFInline")]
    [Arguments("\uFEFF\u001Aab c", "ab")]
    public async Task UnicodeEscapesInIdentifiers(string text, string identifier, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        CSharpSourceScanner.TryScan(text, out var tokens, out _);

        await Assert.That(tokens[0].Kind).IsEqualTo(CSharpTokenKind.Identifier);
        await Assert.That(text[tokens[0].Start..tokens[0].End]).IsEqualTo(identifier);
    }
}
