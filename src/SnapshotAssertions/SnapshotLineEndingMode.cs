namespace SnapshotAssertions;

/// <summary>How line-ending differences between actual and expected content are handled
/// during snapshot comparison.</summary>
public enum SnapshotLineEndingMode
{
    /// <summary>No line-ending normalization: each line's ending is compared as it is, so CRLF and LF differ. For output
    /// whose line endings are the contract; the content is written with its own endings. Under
    /// <see cref="SnapshotTrailingNewline.Optional"/> the final line's ending, whichever it is, is not
    /// compared.</summary>
    Ordinal,

    /// <summary>The default of <see cref="SnapshotOptions.LineEndingMode"/>: both sides are normalized to LF before
    /// comparison, and written content has LF line breaks. Cross-platform-safe.</summary>
    NormalizeToLF,

    /// <summary>Both sides are normalized to CRLF before comparison. Windows-leaning.</summary>
    NormalizeToCRLF,
}
