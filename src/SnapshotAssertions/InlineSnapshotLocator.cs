using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SnapshotAssertions;

/// <summary>
/// Finds the calls of an inline snapshot method in scanned C# source, with their expected argument, and the bodies of a
/// named member, so that a call can be found again when the lines above it moved.
/// </summary>
internal static class InlineSnapshotLocator
{
    /// <summary>The name of the expected parameter, for a named argument.</summary>
    private const string ExpectedParameterName = "expected";

    /// <summary>Finds the calls of a method in a range of tokens: its name followed by an opening parenthesis.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="methodName">The method name.</param>
    /// <param name="first">The index of the first token to search.</param>
    /// <param name="last">The index of the last token to search.</param>
    /// <returns>The calls, in source order.</returns>
    internal static List<InlineCall> FindCalls(string text, IReadOnlyList<CSharpToken> tokens, string methodName, int first, int last)
    {
        var calls = new List<InlineCall>();
        for (var i = first; i <= last && i + 1 < tokens.Count; i++)
        {
            if (IsWord(text, tokens[i], methodName) && IsPunctuation(text, tokens[i + 1], '('))
                calls.Add(ReadCall(text, tokens, i));
        }

        return calls;
    }

    /// <summary>Returns the source text of a call's argument, or <see langword="null"/> when it has none.</summary>
    /// <param name="text">The source.</param>
    /// <param name="call">The call.</param>
    /// <returns>The argument's text.</returns>
    internal static string? ArgumentText(string text, InlineCall call)
        => call.Kind is InlineArgumentKind.Absent ? null : text.Substring(call.ArgumentStart, call.ArgumentLength);

    /// <summary>
    /// Finds the bodies of the methods and local functions with a name: the name, an optional type parameter list, a
    /// parameter list, optional constraints, then a block or an expression body. A call of a method with that name is
    /// not a declaration, as no block or <c>=&gt;</c> follows its argument list.
    /// </summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="memberName">The member name.</param>
    /// <returns>The token ranges of the bodies.</returns>
    internal static List<(int First, int Last)> FindMemberBodies(string text, IReadOnlyList<CSharpToken> tokens, string memberName)
    {
        var bodies = new List<(int First, int Last)>();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (ParameterListAfter(text, tokens, i, memberName) is { } open
                && BodyAfter(text, tokens, Matching(text, tokens, open, '(', ')') + 1) is { } range)
            {
                bodies.Add(range);
            }
        }

        return bodies;
    }

    /// <summary>Returns the opening parenthesis of the parameter list that follows a declared name: the name (not after
    /// <see langword="new"/>), an optional type parameter list, then <c>(</c>.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="index">The index of a token.</param>
    /// <param name="name">The name.</param>
    /// <returns>The index of the parenthesis, or <see langword="null"/> when the token is not such a name.</returns>
    private static int? ParameterListAfter(string text, IReadOnlyList<CSharpToken> tokens, int index, string name)
    {
        if (!IsWord(text, tokens[index], name) || (index > 0 && IsKeyword(text, tokens[index - 1], "new")))
            return null;

        var open = index + 1;
        if (open < tokens.Count && IsPunctuation(text, tokens[open], '<'))
            open = Matching(text, tokens, open, '<', '>') + 1;
        return open < tokens.Count && IsPunctuation(text, tokens[open], '(') ? open : null;
    }

    /// <summary>Returns whether an expected expression can be rewritten: no argument, <see langword="null"/>, or one
    /// string literal without interpolation.</summary>
    /// <param name="expression">The expression's source text, or <see langword="null"/> for no argument.</param>
    /// <returns><see langword="true"/> when accept mode can rewrite it.</returns>
    internal static bool IsRewritable(string? expression)
    {
        if (expression is null)
            return true;
        if (!CSharpSourceScanner.TryScan(expression, out var tokens, out _) || tokens.Count is not 1)
            return false;

        return tokens[0].Kind is CSharpTokenKind.StringLiteral || IsKeyword(expression, tokens[0], "null");
    }

    /// <summary>Returns a text with every line break (a carriage return and line feed, or a carriage return) as a line
    /// feed, so that a literal compares the same in a file of either line ending.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text with line feeds.</returns>
    internal static string WithLineFeeds(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>Reads a call from its name token: the first argument, positional or named <c>expected:</c>, up to the
    /// comma or closing parenthesis outside brackets. The call's line is the line of its opening parenthesis, which the
    /// compiler records as the caller's line.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="name">The index of the method name.</param>
    /// <returns>The call.</returns>
    private static InlineCall ReadCall(string text, IReadOnlyList<CSharpToken> tokens, int name)
    {
        var nameToken = tokens[name];
        var open = tokens[name + 1];
        var start = name + 2;
        if (start >= tokens.Count || IsPunctuation(text, tokens[start], ')'))
            return new InlineCall(open.Line, nameToken.Start, InlineArgumentKind.Absent, open.End, 0);

        if (start + 1 < tokens.Count && tokens[start].Kind is CSharpTokenKind.Identifier && IsPunctuation(text, tokens[start + 1], ':'))
        {
            if (!IsWord(text, tokens[start], ExpectedParameterName))
                return new InlineCall(open.Line, nameToken.Start, InlineArgumentKind.Other, tokens[start].Start, 0);
            start += 2;
        }

        var end = ArgumentEnd(text, tokens, start);
        var kind = end == start ? KindOf(text, tokens[start]) : InlineArgumentKind.Other;
        return new InlineCall(open.Line, nameToken.Start, kind, tokens[start].Start, tokens[end].End - tokens[start].Start);
    }

    /// <summary>Classifies an argument of one token.</summary>
    /// <param name="text">The source.</param>
    /// <param name="token">The token.</param>
    /// <returns>A literal, <see langword="null"/>, or another expression.</returns>
    private static InlineArgumentKind KindOf(string text, CSharpToken token)
    {
        if (token.Kind is CSharpTokenKind.StringLiteral)
            return InlineArgumentKind.Literal;
        return IsKeyword(text, token, "null") ? InlineArgumentKind.Null : InlineArgumentKind.Other;
    }

    /// <summary>Returns the index of the last token of an argument: before the comma or closing parenthesis outside
    /// brackets, or the last token.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="start">The index of the argument's first token.</param>
    /// <returns>The index of its last token.</returns>
    private static int ArgumentEnd(string text, IReadOnlyList<CSharpToken> tokens, int start)
    {
        var depth = 0;
        for (var i = start; i < tokens.Count; i++)
        {
            if (tokens[i].Kind is not CSharpTokenKind.Punctuation)
                continue;

            var c = text[tokens[i].Start];
            if (depth is 0 && c is ')' or ',')
                return Math.Max(start, i - 1);
            depth += CSharpSourceScanner.DepthChange(c);
        }

        return tokens.Count - 1;
    }

    /// <summary>Returns the body that follows a declaration's parameter list, after optional constraints: a block to its
    /// closing brace, or an expression body to its semicolon.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="index">The index of the token after the parameter list.</param>
    /// <returns>The body's token range, or <see langword="null"/> when no body follows.</returns>
    private static (int First, int Last)? BodyAfter(string text, IReadOnlyList<CSharpToken> tokens, int index)
    {
        var i = SkipConstraints(text, tokens, index);
        if (i >= tokens.Count)
            return null;
        if (IsPunctuation(text, tokens[i], '{'))
            return (i, Matching(text, tokens, i, '{', '}'));
        if (!IsArrow(text, tokens, i))
            return null;

        return (i, ExpressionEnd(text, tokens, i + 2));
    }

    /// <summary>Returns the index of the semicolon that ends an expression body: the first one outside brackets, so that a
    /// lambda with a block body inside the expression does not end it.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="start">The index of the expression's first token.</param>
    /// <returns>The index of the semicolon, or the last token when there is none.</returns>
    private static int ExpressionEnd(string text, IReadOnlyList<CSharpToken> tokens, int start)
    {
        var depth = 0;
        for (var i = start; i < tokens.Count; i++)
        {
            if (tokens[i].Kind is not CSharpTokenKind.Punctuation)
                continue;

            var c = text[tokens[i].Start];
            if (c is ';' && depth <= 0)
                return i;
            depth += CSharpSourceScanner.DepthChange(c);
        }

        return tokens.Count - 1;
    }

    /// <summary>Skips a declaration's constraints (<c>where ...</c>) to the token that starts its body or ends it.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="index">The index of the token after the parameter list.</param>
    /// <returns>The index of the first token after the constraints, or <paramref name="index"/> when there are none.</returns>
    private static int SkipConstraints(string text, IReadOnlyList<CSharpToken> tokens, int index)
    {
        if (index >= tokens.Count || !IsKeyword(text, tokens[index], "where"))
            return index;

        var i = index;
        while (i < tokens.Count && !IsPunctuation(text, tokens[i], '{') && !IsPunctuation(text, tokens[i], ';') && !IsArrow(text, tokens, i))
            i++;
        return i;
    }

    /// <summary>Returns the index of the token that closes a bracket, or the last token when it is not closed.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="open">The index of the opening bracket.</param>
    /// <param name="opening">The opening character.</param>
    /// <param name="closing">The closing character.</param>
    /// <returns>The index of the closing bracket.</returns>
    private static int Matching(string text, IReadOnlyList<CSharpToken> tokens, int open, char opening, char closing)
    {
        var depth = 0;
        for (var i = open; i < tokens.Count; i++)
        {
            if (IsPunctuation(text, tokens[i], opening))
                depth++;
            else if (IsPunctuation(text, tokens[i], closing) && --depth is 0)
                return i;
        }

        return tokens.Count - 1;
    }

    /// <summary>Returns whether the tokens at an index are <c>=&gt;</c>.</summary>
    /// <param name="text">The source.</param>
    /// <param name="tokens">The source's tokens.</param>
    /// <param name="index">The index.</param>
    /// <returns><see langword="true"/> for an arrow.</returns>
    private static bool IsArrow(string text, IReadOnlyList<CSharpToken> tokens, int index)
        => index + 1 < tokens.Count
            && IsPunctuation(text, tokens[index], '=')
            && IsPunctuation(text, tokens[index + 1], '>')
            && tokens[index + 1].Start == tokens[index].End;

    /// <summary>Returns whether a token is one punctuation character.</summary>
    /// <param name="text">The source.</param>
    /// <param name="token">The token.</param>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> on a match.</returns>
    private static bool IsPunctuation(string text, CSharpToken token, char c)
        => token.Kind is CSharpTokenKind.Punctuation && text[token.Start] == c;

    /// <summary>Returns whether a token is an identifier with a given name, written with or without the escaping
    /// <c>@</c> and with any of its characters as a Unicode escape (<c>@MatchesInlineSnapshot</c> and
    /// <c>MatchesInline\u0053napshot</c> call the same method).</summary>
    /// <param name="text">The source.</param>
    /// <param name="token">The token.</param>
    /// <param name="word">The name.</param>
    /// <returns><see langword="true"/> on a match.</returns>
    private static bool IsWord(string text, CSharpToken token, string word)
    {
        if (token.Kind is not CSharpTokenKind.Identifier)
            return false;

        var span = text.AsSpan(token.Start, token.Length);
        if (span[0] is '@')
            span = span[1..];
        return StartsWithName(span, word, out var length) && length == span.Length;
    }

    /// <summary>Returns whether a text starts with a name as the compiler reads one: any of its characters may be written
    /// as a Unicode escape, and format characters (such as a soft hyphen or a zero-width space, written or escaped),
    /// which the compiler drops from a name, may stand anywhere in it, also after it.</summary>
    /// <param name="text">The text.</param>
    /// <param name="name">The name.</param>
    /// <param name="length">The length of the name as written, when it matches.</param>
    /// <returns><see langword="true"/> when the text starts with the name.</returns>
    internal static bool StartsWithName(ReadOnlySpan<char> text, string name, out int length)
    {
        length = 0;
        foreach (var expected in name)
        {
            int actual;
            do
            {
                if (length >= text.Length)
                    return false;
                actual = NextCharacter(text, ref length);
            }
            while (IsFormat(actual));

            if (actual != expected)
                return false;
        }

        for (var next = length; next < text.Length && IsFormat(NextCharacter(text, ref next));)
            length = next;
        return true;
    }

    /// <summary>Reads the character at a position, written or as a Unicode escape, and moves past it.</summary>
    /// <param name="text">The text.</param>
    /// <param name="position">The position, moved past the character.</param>
    /// <returns>The character as a code point.</returns>
    private static int NextCharacter(ReadOnlySpan<char> text, ref int position)
    {
        var escape = CSharpSourceScanner.UnicodeEscapeLength(text, position);
        var character = escape > 0 ? CSharpSourceScanner.UnicodeEscapeValue(text.Slice(position, escape)) : text[position];
        position += Math.Max(escape, 1);
        return character;
    }

    /// <summary>Returns whether a code point is a format character, which the compiler drops from a name.</summary>
    /// <param name="character">The code point.</param>
    /// <returns><see langword="true"/> for a format character.</returns>
    private static bool IsFormat(int character)
        => Rune.TryCreate(character, out var rune) && Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format;

    /// <summary>Returns whether a token is a keyword: its text exactly, as the compiler looks keywords up. Written with
    /// <c>@</c>, a Unicode escape or a format character it is an identifier (<c>@null</c> is not the
    /// <see langword="null"/> keyword).</summary>
    /// <param name="text">The source.</param>
    /// <param name="token">The token.</param>
    /// <param name="keyword">The keyword.</param>
    /// <returns><see langword="true"/> on a match.</returns>
    private static bool IsKeyword(string text, CSharpToken token, string keyword)
        => token.Kind is CSharpTokenKind.Identifier && text.AsSpan(token.Start, token.Length).SequenceEqual(keyword);
}
