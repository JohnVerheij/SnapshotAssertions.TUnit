using System;
using System.Globalization;
using System.Text;

namespace SnapshotAssertions;

/// <summary>
/// Writes the C# string literal that holds an inline snapshot's value: a regular literal for one plain line, a
/// single-line raw literal for one line with quotes or backslashes, a multi-line raw literal for several lines, and one
/// escaped regular literal for a value that an editor could change or hide inside a raw literal.
/// </summary>
internal static class InlineLiteralWriter
{
    /// <summary>The fewest quotes that delimit a raw string literal.</summary>
    private const int MinimumRawQuotes = 3;

    /// <summary>Writes the literal for a value.</summary>
    /// <param name="value">The value, in the form written for the options (line breaks normalized).</param>
    /// <param name="lineBreak">The line break of the call's line, used between the lines of a multi-line literal.</param>
    /// <param name="contentIndent">The indentation of the content lines and the closing delimiter of a multi-line raw
    /// literal.</param>
    /// <returns>The literal's source text.</returns>
    internal static string Write(string value, string lineBreak, string contentIndent)
    {
        var lines = value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (NeedsEscapes(value, lines))
            return Escaped(value);

        if (lines.Length is 1 && !(value.Length > 0 && (value[0] is '"' || value[^1] is '"')))
        {
            if (value.AsSpan().IndexOfAny('"', '\\') < 0)
                return "\"" + value + "\"";

            var delimiter = new string('"', QuoteCount(value));
            return delimiter + value + delimiter;
        }

        return MultiLineRaw(lines, lineBreak, contentIndent, QuoteCount(value));
    }

    /// <summary>
    /// Returns whether a value must be written as an escaped regular literal: a line with trailing white space (editors
    /// strip it inside a raw literal), a control character other than a tab, a C# line terminator other than a line
    /// feed, a format character, a lone surrogate, or a value of line breaks only.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="lines">Its lines.</param>
    /// <returns><see langword="true"/> when the value needs escapes.</returns>
    internal static bool NeedsEscapes(string value, string[] lines)
        => (lines.Length > 1 && Array.TrueForAll(lines, static line => line.Length is 0))
            || Array.Exists(lines, static line => line.Length > 0 && char.IsWhiteSpace(line[^1]))
            || HasInvisibleCharacter(value);

    /// <summary>Returns whether a value holds a character other than its line breaks that an editor could change or a
    /// reader could not see, or a lone surrogate.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when it holds one.</returns>
    private static bool HasInvisibleCharacter(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!IsLineBreakAt(value, i) && (IsInvisible(value[i]) || IsLoneSurrogate(value, i) || IsSupplementaryFormat(value, i)))
                return true;
        }

        return false;
    }

    /// <summary>Returns whether the character at an index is part of a line break: a line feed, or a carriage return
    /// before one.</summary>
    /// <param name="value">The text.</param>
    /// <param name="index">The index.</param>
    /// <returns><see langword="true"/> for a line break.</returns>
    private static bool IsLineBreakAt(string value, int index)
        => value[index] is '\n' || (value[index] is '\r' && index + 1 < value.Length && value[index + 1] is '\n');

    /// <summary>Writes a multi-line raw literal: the opening quotes, each line indented (an empty line stays empty), and
    /// the closing quotes indented the same.</summary>
    /// <param name="lines">The value's lines; an empty last line writes the value's final line break.</param>
    /// <param name="lineBreak">The line break between lines.</param>
    /// <param name="contentIndent">The indentation.</param>
    /// <param name="quotes">The number of quotes in each delimiter.</param>
    /// <returns>The literal.</returns>
    private static string MultiLineRaw(string[] lines, string lineBreak, string contentIndent, int quotes)
    {
        var delimiter = new string('"', quotes);
        var builder = new StringBuilder().Append(delimiter).Append(lineBreak);
        foreach (var line in lines)
        {
            if (line.Length > 0)
                builder.Append(contentIndent).Append(line);
            builder.Append(lineBreak);
        }

        return builder.Append(contentIndent).Append(delimiter).ToString();
    }

    /// <summary>Writes a regular literal with escapes for the backslash, the quote, the control characters with a short
    /// escape, <c>\UXXXXXXXX</c> for a supplementary format character, and <c>\uXXXX</c> for every other character an
    /// editor could change or hide.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The literal.</returns>
    private static string Escaped(string value)
    {
        var builder = new StringBuilder(value.Length + 2).Append('"');
        var i = 0;
        while (i < value.Length)
            i += AppendEscaped(builder, value, i);

        return builder.Append('"').ToString();
    }

    /// <summary>Appends the character (or surrogate pair) at an index, escaped where needed.</summary>
    /// <param name="builder">The destination.</param>
    /// <param name="value">The value.</param>
    /// <param name="index">The index.</param>
    /// <returns>The number of characters it took: 2 for a supplementary format character, else 1.</returns>
    private static int AppendEscaped(StringBuilder builder, string value, int index)
    {
        var c = value[index];
        var shortEscape = ShortEscape(c);
        if (shortEscape is not null)
        {
            builder.Append(shortEscape);
        }
        else if (IsSupplementaryFormat(value, index))
        {
            builder.Append("\\U").Append(char.ConvertToUtf32(value, index).ToString("X8", CultureInfo.InvariantCulture));
            return 2;
        }
        else if (IsInvisible(c) || IsLoneSurrogate(value, index))
        {
            builder.Append("\\u").Append(Convert.ToInt32(c).ToString("X4", CultureInfo.InvariantCulture));
        }
        else
        {
            builder.Append(c);
        }

        return 1;
    }

    /// <summary>Returns the short escape of a character, or <see langword="null"/> when it has none.</summary>
    /// <param name="c">The character.</param>
    /// <returns>The escape, such as <c>\n</c>.</returns>
    private static string? ShortEscape(char c)
    {
        var index = ShortEscapeCharacters.IndexOf(c, StringComparison.Ordinal);
        return index < 0 ? null : "\\" + EscapeLetters[index];
    }

    /// <summary>The characters with a short escape, in the order of <see cref="EscapeLetters"/>.</summary>
    private const string ShortEscapeCharacters = "\\\"\0\a\b\f\n\r\t\v";

    /// <summary>The letter after the backslash of each short escape.</summary>
    private const string EscapeLetters = "\\\"0abfnrtv";

    /// <summary>Returns whether a character is one an editor could change or a reader could not see: a control character
    /// other than a tab (including DEL, the C1 controls and U+0085), U+2028, U+2029, a format character such as a
    /// byte order mark or a zero-width or bidirectional control, or a space other than U+0020 (such as a no-break or a
    /// narrow no-break space, which a reader takes for a space).</summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for such a character.</returns>
    private static bool IsInvisible(char c)
        => (char.IsControl(c) && c is not '\t')
            || c is '\u2028' or '\u2029'
            || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Format
            || (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.SpaceSeparator && c is not ' ');

    /// <summary>Returns whether a surrogate pair starts at an index and encodes a format character, such as a tag
    /// character (U+E0001, U+E0020 to U+E007F).</summary>
    /// <param name="value">The text.</param>
    /// <param name="index">The index.</param>
    /// <returns><see langword="true"/> for a supplementary format character.</returns>
    private static bool IsSupplementaryFormat(string value, int index)
        => index + 1 < value.Length
            && char.IsSurrogatePair(value[index], value[index + 1])
            && CharUnicodeInfo.GetUnicodeCategory(value, index) is UnicodeCategory.Format;

    /// <summary>Returns whether the character at an index is a surrogate that is not part of a pair.</summary>
    /// <param name="value">The text.</param>
    /// <param name="index">The index.</param>
    /// <returns><see langword="true"/> for a lone surrogate.</returns>
    private static bool IsLoneSurrogate(string value, int index)
    {
        var c = value[index];
        if (char.IsHighSurrogate(c))
            return index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]);
        return char.IsLowSurrogate(c) && (index is 0 || !char.IsHighSurrogate(value[index - 1]));
    }

    /// <summary>Returns the number of quotes a raw literal of a value needs: three, or one more than the longest run of
    /// quotes in the value.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The number of quotes.</returns>
    private static int QuoteCount(string value)
    {
        var longest = 0;
        var run = 0;
        foreach (var c in value)
        {
            run = c is '"' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return Math.Max(MinimumRawQuotes, longest + 1);
    }
}
