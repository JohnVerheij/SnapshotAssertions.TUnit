namespace SnapshotAssertions;

/// <summary>What the expected argument of an inline snapshot call is in the source.</summary>
internal enum InlineArgumentKind
{
    /// <summary>The call has no argument: <c>MatchesInlineSnapshot()</c>.</summary>
    Absent,

    /// <summary>The argument is <see langword="null"/>.</summary>
    Null,

    /// <summary>The argument is one string literal without interpolation.</summary>
    Literal,

    /// <summary>The argument is another expression, such as a constant or a concatenation.</summary>
    Other,
}
