using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins <see cref="InlineLiteralWriter"/>: which literal form a value gets, the indentation and line breaks of a
/// multi-line raw literal, and the escapes.
/// </summary>
[Category("Smoke")]
[Timeout(5_000)]
internal sealed class InlineLiteralWriterTests
{
    /// <summary>The literal written for a value, with a four-space content indentation and LF line breaks.</summary>
    /// <param name="value">The value.</param>
    /// <param name="literal">The literal.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("", "\"\"")]
    [Arguments("abc", "\"abc\"")]
    [Arguments("a{b}c", "\"a{b}c\"")]
    [Arguments("a \"b\" c", "\"\"\"a \"b\" c\"\"\"")]
    [Arguments("a\\b", "\"\"\"a\\b\"\"\"")]
    [Arguments("a \"\"\" b", "\"\"\"\"a \"\"\" b\"\"\"\"")]
    [Arguments("\"quoted\"", "\"\"\"\n    \"quoted\"\n    \"\"\"")]
    [Arguments("ends \"", "\"\"\"\n    ends \"\n    \"\"\"")]
    [Arguments("a\nb", "\"\"\"\n    a\n    b\n    \"\"\"")]
    [Arguments("a\nb\n", "\"\"\"\n    a\n    b\n\n    \"\"\"")]
    [Arguments("a\n\nb", "\"\"\"\n    a\n\n    b\n    \"\"\"")]
    [Arguments("a\tb\n  c", "\"\"\"\n    a\tb\n      c\n    \"\"\"")]
    [Arguments("a \nb", "\"a \\nb\"")]
    [Arguments("a\t", "\"a\\t\"")]
    [Arguments("a\n  \nb", "\"a\\n  \\nb\"")]
    [Arguments("\n", "\"\\n\"")]
    [Arguments("\n\n", "\"\\n\\n\"")]
    [Arguments("\u001b[31mred", "\"\\u001B[31mred\"")]
    [Arguments("a\u2028b", "\"a\\u2028b\"")]
    [Arguments("a\u0085b", "\"a\\u0085b\"")]
    [Arguments("a\u007fb", "\"a\\u007Fb\"")]
    [Arguments("\ufeffa", "\"\\uFEFFa\"")]
    [Arguments("a\u200bb", "\"a\\u200Bb\"")]
    [Arguments("a\0b\a\b\f\vc\\\"", "\"a\\0b\\a\\b\\f\\vc\\\\\\\"\"")]
    [Arguments("x\ud800", "\"x\\uD800\"")]
    [Arguments("\udc00x", "\"\\uDC00x\"")]
    [Arguments("\ud83d\ude00", "\"\ud83d\ude00\"")]
    [Arguments("a\U000E0001b", "\"a\\U000E0001b\"")]
    [Arguments("\U000E0041\n", "\"\\U000E0041\\n\"")]
    [Arguments("é ü", "\"é ü\"")]
    [Arguments("1\u202F234", "\"1\\u202F234\"")]
    [Arguments("a\u00A0b", "\"a\\u00A0b\"")]
    [Arguments("a\u3000b\nc", "\"a\\u3000b\\nc\"")]
    public async Task Write_ChoosesTheForm(string value, string literal, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Assert.That(InlineLiteralWriter.Write(value, "\n", "    ")).IsEqualTo(literal);
    }

    /// <summary>A multi-line literal uses the given line break and indentation; a CRLF value is split at its line
    /// breaks.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task MultiLine_UsesLineBreakAndIndent(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Assert.That(InlineLiteralWriter.Write("a\r\nb\r\n", "\r\n", "\t\t")).IsEqualTo("\"\"\"\r\n\t\ta\r\n\t\tb\r\n\r\n\t\t\"\"\"");
    }

    /// <summary>A CRLF value that needs escapes keeps its line breaks as escapes.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Escaped_KeepsCrlf(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Assert.That(InlineLiteralWriter.Write("a \r\nb", "\r\n", "    ")).IsEqualTo("\"a \\r\\nb\"");
    }
}
