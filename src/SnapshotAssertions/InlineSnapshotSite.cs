namespace SnapshotAssertions;

/// <summary>
/// Where an inline snapshot is and what it holds, as the compiler's caller attributes record it: the method whose
/// argument the literal is, the source file, the line of the call's opening parenthesis, the calling member, and the
/// expected value with its source text.
/// </summary>
public sealed record InlineSnapshotSite
{
    /// <summary>The name of the method whose first argument is the expected literal, such as
    /// <c>MatchesInlineSnapshot</c>.</summary>
    public required string MethodName { get; init; }

    /// <summary>The source file, as <c>[CallerFilePath]</c> gives it.</summary>
    public required string FilePath { get; init; }

    /// <summary>The 1-based line of the call's opening parenthesis, as <c>[CallerLineNumber]</c> gives it: the method
    /// name's line, unless the call is split between the name and the parenthesis.</summary>
    public required int LineNumber { get; init; }

    /// <summary>The calling member, as <c>[CallerMemberName]</c> gives it, or <see langword="null"/>; used to tell apart
    /// calls on one line with the same expected text.</summary>
    public string? MemberName { get; init; }

    /// <summary>The expected value, or <see langword="null"/> when the call has none yet.</summary>
    public string? Expected { get; init; }

    /// <summary>The source text of the expected value, as <c>[CallerArgumentExpression]</c> gives it, or
    /// <see langword="null"/> when the call has no argument.</summary>
    public string? ExpectedExpression { get; init; }
}
