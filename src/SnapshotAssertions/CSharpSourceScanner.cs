using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;

namespace SnapshotAssertions;

/// <summary>
/// Splits C# source into the tokens an inline snapshot rewrite needs: identifiers, punctuation, and string and character
/// literals as single tokens, skipping white space, comments and preprocessor lines. It does not parse: it only has to
/// tell a call in code from text inside a literal or a comment, and to find a literal's exact span.
/// </summary>
internal sealed class CSharpSourceScanner
{
    /// <summary>The hexadecimal digits of a Unicode escape.</summary>
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    /// <summary>The categories of the characters that continue an identifier besides those that start one: digits,
    /// connecting characters, combining marks and format characters.</summary>
    private static readonly FrozenSet<UnicodeCategory> IdentifierPartCategories = new[]
    {
        UnicodeCategory.DecimalDigitNumber,
        UnicodeCategory.ConnectorPunctuation,
        UnicodeCategory.NonSpacingMark,
        UnicodeCategory.SpacingCombiningMark,
        UnicodeCategory.Format,
    }.ToFrozenSet();

    private readonly string _text;
    private readonly List<CSharpToken> _tokens = [];
    private readonly List<int> _lineStarts = [0];
    private int _position;
    private bool _renumbersLines;

    /// <summary>Initializes a scanner over a text.</summary>
    /// <param name="text">The C# source.</param>
    private CSharpSourceScanner(string text)
    {
        _text = text;
        for (var i = 0; i < text.Length; i++)
        {
            if (EndsLine(text, i))
                _lineStarts.Add(i + 1);
        }
    }

    /// <summary>Splits a C# source text into tokens.</summary>
    /// <param name="text">The C# source.</param>
    /// <param name="tokens">The tokens, in source order.</param>
    /// <param name="error">When the text cannot be read (an unterminated literal or comment), the 1-based line where the
    /// construct starts and what is wrong; otherwise the default.</param>
    /// <returns><see langword="true"/> when the whole text was read.</returns>
    internal static bool TryScan(string text, out IReadOnlyList<CSharpToken> tokens, out (int Line, string Reason) error)
        => TryScan(text, out tokens, out error, out _);

    /// <summary>Splits a C# source text into tokens, and tells whether it has a <c>#line</c> directive that renumbers its
    /// lines.</summary>
    /// <param name="text">The C# source.</param>
    /// <param name="tokens">The tokens, in source order.</param>
    /// <param name="error">When the text cannot be read, the 1-based line where the construct starts and what is wrong;
    /// otherwise the default.</param>
    /// <param name="renumbersLines">Whether a preprocessor line (outside literals and comments) is a <c>#line</c>
    /// directive with a line number or a span (<see cref="RenumbersLines"/>).</param>
    /// <returns><see langword="true"/> when the whole text was read.</returns>
    internal static bool TryScan(string text, out IReadOnlyList<CSharpToken> tokens, out (int Line, string Reason) error, out bool renumbersLines)
    {
        var scanner = new CSharpSourceScanner(text);
        error = scanner.ScanAll();
        tokens = scanner._tokens;
        renumbersLines = scanner._renumbersLines;
        return error.Reason is null;
    }

    /// <summary>Returns whether a preprocessor line is a <c>#line</c> directive with a line number or a span, which
    /// renumbers the lines after it; <c>#line default</c> and <c>#line hidden</c> renumber nothing. Any C# white space
    /// may come after the <c>#</c> and after <c>line</c> (<see cref="IsWhiteSpace"/>); a character that can continue a
    /// name right after <c>line</c>, also a format character such as U+FEFF, makes it another name, as the compiler reads
    /// it.</summary>
    /// <param name="directive">The line, from its <c>#</c>.</param>
    /// <returns><see langword="true"/> for such a directive.</returns>
    internal static bool RenumbersLines(ReadOnlySpan<char> directive)
    {
        var name = SkipWhiteSpace(directive[1..]);
        if (!name.StartsWith("line", StringComparison.Ordinal))
            return false;

        if (name.Length > 4 && IsIdentifierPart(name[4]))
            return false;

        var argument = SkipWhiteSpace(name[4..]);
        return argument.Length < name.Length - 4 && argument.Length > 0 && (char.IsAsciiDigit(argument[0]) || argument[0] is '(');
    }

    /// <summary>Returns a text without its leading C# white space (<see cref="IsWhiteSpace"/>).</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text from its first character that is not white space.</returns>
    private static ReadOnlySpan<char> SkipWhiteSpace(ReadOnlySpan<char> text)
    {
        var start = 0;
        while (start < text.Length && IsWhiteSpace(text[start]))
            start++;
        return text[start..];
    }

    /// <summary>Returns whether a character ends a line in C# source.</summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for a carriage return, line feed, U+0085, U+2028 or U+2029.</returns>
    internal static bool IsLineTerminator(char c) => c is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029';

    /// <summary>Returns whether a line ends at a character: a line terminator, except a carriage return that a line feed
    /// follows (the pair ends one line, at the line feed).</summary>
    /// <param name="text">The text.</param>
    /// <param name="index">The character's index.</param>
    /// <returns><see langword="true"/> when the line ends there.</returns>
    internal static bool EndsLine(ReadOnlySpan<char> text, int index)
        => IsLineTerminator(text[index]) && !(text[index] is '\r' && index + 1 < text.Length && text[index + 1] is '\n');

    /// <summary>Reads the whole text.</summary>
    /// <returns>The error, or the default when there is none.</returns>
    private (int Line, string Reason) ScanAll()
    {
        while (_position < _text.Length)
        {
            var start = _position;
            var problem = ScanNext();
            if (problem is not null)
                return (LineAt(start), problem);
        }

        return default;
    }

    /// <summary>Reads the next token or piece of trivia at the current position.</summary>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? ScanNext()
    {
        var c = _text[_position];
        if (IsWhiteSpace(c))
        {
            _position++;
            return null;
        }

        if (TrySkipTrivia(c, out var triviaProblem))
            return triviaProblem;

        var start = _position;
        if (c is '\'')
            return Add(CSharpTokenKind.CharLiteral, start, SkipCharLiteral());

        if (TryStringStart(out var interpolated))
        {
            var problem = SkipStringLiteral();
            if (problem is null)
                Add(interpolated ? CSharpTokenKind.InterpolatedString : CSharpTokenKind.StringLiteral, start, closed: null);
            return problem;
        }

        ScanWordOrPunctuation(c, start);
        return null;
    }

    /// <summary>Skips a comment or a preprocessor line at the current position.</summary>
    /// <param name="c">The current character.</param>
    /// <param name="problem">What is wrong, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when trivia was found (and skipped or reported).</returns>
    private bool TrySkipTrivia(char c, out string? problem)
    {
        problem = null;
        if (c is '/' && Peek(1) is '/')
        {
            SkipToLineEnd();
            return true;
        }

        if (c is '/' && Peek(1) is '*')
        {
            var end = _text.IndexOf("*/", _position + 2, StringComparison.Ordinal);
            if (end < 0)
            {
                problem = "a comment that starts with /* has no */";
                _position = _text.Length;
                return true;
            }

            _position = end + 2;
            return true;
        }

        if (c is '#' && OnlyWhiteSpaceBeforeOnLine())
        {
            var start = _position;
            SkipToLineEnd();
            _renumbersLines |= RenumbersLines(_text.AsSpan(start, _position - start));
            return true;
        }

        return false;
    }

    /// <summary>Reads an identifier, a number, or one punctuation character.</summary>
    /// <param name="c">The current character.</param>
    /// <param name="start">The current position.</param>
    private void ScanWordOrPunctuation(char c, int start)
    {
        var kind = CSharpTokenKind.Punctuation;
        if (StartsIdentifier(c))
            kind = CSharpTokenKind.Identifier;
        else if (StartsNumber(c))
            kind = CSharpTokenKind.Other;

        _position += kind is CSharpTokenKind.Identifier ? Math.Max(UnicodeEscapeLength(_text, _position), 1) : 1;
        while (kind is not CSharpTokenKind.Punctuation && _position < _text.Length && ContinuesWord(kind, out var length))
            _position += length;
        Add(kind, start, closed: null);
    }

    /// <summary>Returns whether an identifier starts at the current position: a letter, an underscore or a Unicode
    /// escape (<c>\u0041</c>), or <c>@</c> before one.</summary>
    /// <param name="c">The current character.</param>
    /// <returns><see langword="true"/> when an identifier starts here.</returns>
    private bool StartsIdentifier(char c)
        => IsIdentifierStart(c) || UnicodeEscapeLength(_text, _position) > 0
            || (c is '@' && (IsIdentifierStart(Peek(1)) || UnicodeEscapeLength(_text, _position + 1) > 0));

    /// <summary>Returns the length of a Unicode escape at a position, as C# allows in identifiers: <c>\u</c> and four
    /// hexadecimal digits, or <c>\U</c> and eight.</summary>
    /// <param name="text">The text.</param>
    /// <param name="index">The position.</param>
    /// <returns>6 or 10, or 0 when no escape starts there.</returns>
    internal static int UnicodeEscapeLength(ReadOnlySpan<char> text, int index)
    {
        if (index + 1 >= text.Length || text[index] is not '\\')
            return 0;

        var digits = text[index + 1] switch { 'u' => 4, 'U' => 8, _ => 0 };
        return digits > 0 && index + 2 + digits <= text.Length && !text.Slice(index + 2, digits).ContainsAnyExcept(HexDigits)
            ? digits + 2
            : 0;
    }

    /// <summary>Returns the character a Unicode escape stands for, as a code point.</summary>
    /// <param name="escape">The escape, from its backslash.</param>
    /// <returns>The code point.</returns>
    internal static int UnicodeEscapeValue(ReadOnlySpan<char> escape)
        => int.Parse(escape[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

    /// <summary>Returns whether a number starts at the current position: a digit, or a dot before one.</summary>
    /// <param name="c">The current character.</param>
    /// <returns><see langword="true"/> when a number starts here.</returns>
    private bool StartsNumber(char c) => char.IsAsciiDigit(c) || (c is '.' && char.IsAsciiDigit(Peek(1)));

    /// <summary>Returns whether the character at the current position continues an identifier (which also takes a
    /// Unicode escape) or a number (which also takes a dot before a digit).</summary>
    /// <param name="kind">The kind of the word.</param>
    /// <param name="length">The characters it goes on with: an escape's length, otherwise 1.</param>
    /// <returns><see langword="true"/> when the word goes on.</returns>
    private bool ContinuesWord(CSharpTokenKind kind, out int length)
    {
        var escape = kind is CSharpTokenKind.Identifier ? UnicodeEscapeLength(_text, _position) : 0;
        length = Math.Max(escape, 1);
        var c = _text[_position];
        return escape > 0 || IsIdentifierPart(c) || (kind is CSharpTokenKind.Other && c is '.' && char.IsAsciiDigit(Peek(1)));
    }

    /// <summary>Returns whether a string literal starts at the current position: <c>"</c>, <c>@"</c>, or one or more
    /// <c>$</c> with or without <c>@</c> before a <c>"</c>.</summary>
    /// <param name="interpolated">Whether the literal is interpolated.</param>
    /// <returns><see langword="true"/> when a string literal starts here.</returns>
    private bool TryStringStart(out bool interpolated)
    {
        var i = _position;
        var dollars = 0;
        var verbatim = false;
        while (i < _text.Length && (_text[i] is '$' || (_text[i] is '@' && !verbatim)))
        {
            if (_text[i] is '$')
                dollars++;
            else
                verbatim = true;
            i++;
        }

        interpolated = dollars > 0;
        return i < _text.Length && _text[i] is '"';
    }

    /// <summary>Skips a string literal of any form, from its prefix to after its closing quotes and an optional
    /// <c>u8</c>.</summary>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? SkipStringLiteral()
    {
        var (dollars, verbatim) = ReadPrefix();
        var problem = SkipBody(CountRun('"', _position), dollars, verbatim);
        if (problem is null && Peek(0) is 'u' or 'U' && Peek(1) is '8')
            _position += 2;
        return problem;
    }

    /// <summary>Reads a string literal's prefix up to its first quote.</summary>
    /// <returns>The number of <c>$</c>, and whether an <c>@</c> was among them.</returns>
    private (int Dollars, bool Verbatim) ReadPrefix()
    {
        var dollars = 0;
        var verbatim = false;
        for (; _text[_position] is not '"'; _position++)
        {
            if (_text[_position] is '$')
                dollars++;
            else
                verbatim = true;
        }

        return (dollars, verbatim);
    }

    /// <summary>Skips a string literal from its opening quotes, by its form. A verbatim literal is never raw: quotes
    /// after its opening quote are doubled quotes in its text.</summary>
    /// <param name="quotes">The run of quotes that opens it.</param>
    /// <param name="dollars">The number of <c>$</c> before it.</param>
    /// <param name="verbatim">Whether an <c>@</c> was before it.</param>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? SkipBody(int quotes, int dollars, bool verbatim)
    {
        if (dollars > 0 && (verbatim || quotes < 2))
            return SkipInterpolated(verbatim);
        if (verbatim)
            return SkipVerbatim();
        if (quotes >= 3)
            return SkipRaw(quotes, dollars);
        if (quotes is 2)
        {
            _position += 2;
            return null;
        }

        return SkipRegular();
    }

    /// <summary>Skips a regular string literal from its opening quote.</summary>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? SkipRegular()
    {
        _position++;
        while (_position < _text.Length)
        {
            var c = _text[_position];
            if (c is '\\')
                _position += 2;
            else if (c is '"')
            {
                _position++;
                return null;
            }
            else if (IsLineTerminator(c))
                return "a string literal is not closed on its line";
            else
                _position++;
        }

        return "a string literal is not closed";
    }

    /// <summary>Skips a verbatim string literal from its opening quote.</summary>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? SkipVerbatim()
    {
        _position++;
        while (_position < _text.Length)
        {
            if (_text[_position] is '"')
            {
                if (Peek(1) is not '"')
                {
                    _position++;
                    return null;
                }

                _position++;
            }

            _position++;
        }

        return "a verbatim string literal is not closed";
    }

    /// <summary>Skips a raw string literal, interpolated or not, from its opening quotes.</summary>
    /// <param name="quotes">The number of quotes that open (and close) it.</param>
    /// <param name="dollars">The number of <c>$</c> before it; 0 when it is not interpolated.</param>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? SkipRaw(int quotes, int dollars)
    {
        _position += quotes;
        while (_position < _text.Length)
        {
            var c = _text[_position];
            if (c is '"')
            {
                var run = CountRun('"', _position);
                _position += run;
                if (run >= quotes)
                    return null;
            }
            else if (c is '{' && dollars > 0)
            {
                var run = CountRun('{', _position);
                _position += run;
                if (run >= dollars && SkipHole(closingBraces: dollars) is { } problem)
                    return problem;
            }
            else
                _position++;
        }

        return "a raw string literal is not closed";
    }

    /// <summary>Skips a regular or verbatim interpolated string literal from its opening quote.</summary>
    /// <param name="verbatim">Whether it is verbatim (<c>$@"</c>).</param>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? SkipInterpolated(bool verbatim)
    {
        _position++;
        while (_position < _text.Length)
        {
            var c = _text[_position];
            if (IsInterpolatedEscape(c, verbatim))
            {
                _position += 2;
                continue;
            }

            _position++;
            if (c is '"')
                return null;
            if (c is '{' && SkipHole(closingBraces: 1) is { } problem)
                return problem;
            if (!verbatim && IsLineTerminator(c))
                return "an interpolated string literal is not closed on its line";
        }

        return "an interpolated string literal is not closed";
    }

    /// <summary>Returns whether a two-character escape of an interpolated literal starts at the current position:
    /// doubled braces, a backslash escape in a regular one, or a doubled quote in a verbatim one.</summary>
    /// <param name="c">The current character.</param>
    /// <param name="verbatim">Whether the literal is verbatim.</param>
    /// <returns><see langword="true"/> for an escape.</returns>
    private bool IsInterpolatedEscape(char c, bool verbatim)
    {
        if (c is '{' or '}')
            return Peek(1) == c;
        return verbatim ? c is '"' && Peek(1) is '"' : c is '\\';
    }

    /// <summary>
    /// Skips an interpolation hole from after its opening braces to after its closing braces: the expression, with
    /// nested brackets, literals and comments, and a format clause after a <c>:</c> outside brackets.
    /// </summary>
    /// <param name="closingBraces">The number of <c>}</c> that close the hole.</param>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? SkipHole(int closingBraces)
    {
        var depth = 0;
        while (_position < _text.Length)
        {
            var c = _text[_position];
            if (c is '}' && depth is 0)
            {
                _position += Math.Min(CountRun('}', _position), closingBraces);
                return null;
            }

            if (c is ':' && depth is 0)
                return SkipFormatClause(closingBraces);

            var problem = SkipHoleElement(c, ref depth);
            if (problem is not null)
                return problem;
        }

        return "an interpolation hole is not closed";
    }

    /// <summary>Skips one element of a hole's expression: a bracket, a literal, a comment, or one character.</summary>
    /// <param name="c">The current character.</param>
    /// <param name="depth">The bracket depth, updated.</param>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? SkipHoleElement(char c, ref int depth)
    {
        var change = DepthChange(c);
        if (change is not 0)
            depth += change;
        else if (c is '\'')
            return SkipCharLiteral() ? null : "a character literal is not closed";
        else if (TryStringStart(out _))
            return SkipStringLiteral();
        else if (TrySkipTrivia(c, out var problem))
            return problem;

        _position++;
        return null;
    }

    /// <summary>Skips a format clause from its <c>:</c> to after the hole's closing braces.</summary>
    /// <param name="closingBraces">The number of <c>}</c> that close the hole.</param>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? SkipFormatClause(int closingBraces)
    {
        var offset = _text.AsSpan(_position).IndexOf('}');
        if (offset < 0)
            return "an interpolation hole is not closed";
        var end = _position + offset;
        _position = end + Math.Min(CountRun('}', end), closingBraces);
        return null;
    }

    /// <summary>Skips a character literal from its opening quote.</summary>
    /// <returns><see langword="true"/> when it was closed on its line.</returns>
    private bool SkipCharLiteral()
    {
        _position++;
        while (_position < _text.Length && !IsLineTerminator(_text[_position]))
        {
            var c = _text[_position];
            _position += c is '\\' ? 2 : 1;
            if (c is '\'')
                return true;
        }

        return false;
    }

    /// <summary>Adds a token from <paramref name="start"/> to the current position, or reports a problem.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="start">The start.</param>
    /// <param name="closed"><see langword="false"/> for a literal that was not closed; <see langword="null"/> when the
    /// token cannot be unclosed.</param>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private string? Add(CSharpTokenKind kind, int start, bool? closed)
    {
        if (closed is false)
            return "a character literal is not closed on its line";
        _tokens.Add(new CSharpToken(kind, start, _position - start, LineAt(start)));
        return null;
    }

    /// <summary>Skips to the next line terminator.</summary>
    private void SkipToLineEnd()
    {
        while (_position < _text.Length && !IsLineTerminator(_text[_position]))
            _position++;
    }

    /// <summary>Returns whether only white space precedes the current position on its line.</summary>
    /// <returns><see langword="true"/> when the position starts the line's content.</returns>
    private bool OnlyWhiteSpaceBeforeOnLine()
    {
        for (var i = _position - 1; i >= 0 && !IsLineTerminator(_text[i]); i--)
        {
            if (!IsWhiteSpace(_text[i]))
                return false;
        }

        return true;
    }

    /// <summary>Counts the run of a character starting at a position.</summary>
    /// <param name="c">The character.</param>
    /// <param name="start">The position.</param>
    /// <returns>The length of the run.</returns>
    private int CountRun(char c, int start)
    {
        var i = start;
        while (i < _text.Length && _text[i] == c)
            i++;
        return i - start;
    }

    /// <summary>Returns the character at an offset from the current position, or <c>'\0'</c> past the end.</summary>
    /// <param name="offset">The offset.</param>
    /// <returns>The character.</returns>
    private char Peek(int offset)
        => _position + offset < _text.Length ? _text[_position + offset] : '\0';

    /// <summary>Returns the 1-based line of a position.</summary>
    /// <param name="position">The position.</param>
    /// <returns>The line.</returns>
    private int LineAt(int position)
    {
        var index = _lineStarts.BinarySearch(position);
        return index >= 0 ? index + 1 : ~index;
    }

    /// <summary>Returns how a character changes the bracket depth: one more for an opening parenthesis, bracket or brace,
    /// one less for a closing one, otherwise none.</summary>
    /// <param name="c">The character.</param>
    /// <returns>1, -1 or 0.</returns>
    internal static int DepthChange(char c) => c switch
    {
        '(' or '[' or '{' => 1,
        ')' or ']' or '}' => -1,
        _ => 0,
    };

    /// <summary>Returns whether a character is white space to C#: what <see cref="char.IsWhiteSpace(char)"/> says, and
    /// also a byte order mark (U+FEFF) and the end-of-file character (U+001A) between tokens.</summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for white space.</returns>
    internal static bool IsWhiteSpace(char c) => char.IsWhiteSpace(c) || c is '\uFEFF' or '\u001A';

    /// <summary>Returns whether a character can start an identifier, as C# says: a letter (also a letter number) or an
    /// underscore.</summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for such a character.</returns>
    private static bool IsIdentifierStart(char c)
        => char.IsLetter(c) || c is '_' || char.GetUnicodeCategory(c) is UnicodeCategory.LetterNumber;

    /// <summary>Returns whether a character can continue an identifier, as C# says: a letter, a digit, a connecting
    /// character, a combining mark, or a format character (which the compiler drops from the name).</summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for such a character.</returns>
    private static bool IsIdentifierPart(char c)
        => IsIdentifierStart(c) || IdentifierPartCategories.Contains(char.GetUnicodeCategory(c));
}
