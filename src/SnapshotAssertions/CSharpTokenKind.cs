namespace SnapshotAssertions;

/// <summary>The kind of a <see cref="CSharpToken"/>.</summary>
internal enum CSharpTokenKind
{
    /// <summary>An identifier or keyword, such as <c>MatchesInlineSnapshot</c> or <see langword="null"/>.</summary>
    Identifier,

    /// <summary>One punctuation or operator character, such as <c>(</c> or <c>,</c>.</summary>
    Punctuation,

    /// <summary>A string literal without interpolation: regular, verbatim or raw, with or without <c>u8</c>.</summary>
    StringLiteral,

    /// <summary>An interpolated string literal of any form.</summary>
    InterpolatedString,

    /// <summary>A character literal.</summary>
    CharLiteral,

    /// <summary>A numeric literal or another character sequence that is none of the above.</summary>
    Other,
}
