using System;

namespace SnapshotAssertions;

/// <summary>
/// Configuration for snapshot comparison: line-ending handling, BOM behavior, trailing
/// whitespace, and trailing-newline policy. Set the properties, or start from a preset.
/// </summary>
/// <remarks>
/// By default line breaks are normalized to LF (<see cref="LineEndingMode"/> is
/// <see cref="SnapshotLineEndingMode.NormalizeToLF"/>), so CRLF, LF and a lone CR compare equal and accept mode
/// writes LF; a checkout with other line endings does not fail. Per-line trailing whitespace and the end-of-file
/// trailing-newline state are compared, and a leading byte-order mark is ignored
/// (<see cref="BomHandling"/> defaults to <see cref="SnapshotBomHandling.StripBom"/>). Where the line endings are
/// part of the contract, set <see cref="LineEndingMode"/> to <see cref="SnapshotLineEndingMode.Ordinal"/>:
/// <c>SnapshotOptions.Default with { LineEndingMode = SnapshotLineEndingMode.Ordinal }</c>. Before 0.12.0 the
/// default was <see cref="SnapshotLineEndingMode.Ordinal"/>.
/// </remarks>
public sealed record SnapshotOptions
{
    /// <summary>
    /// The defaults: line breaks normalized to LF (CRLF, LF and CR compare equal, and accept mode writes LF),
    /// per-line trailing whitespace and the trailing-newline state compared, a leading byte-order mark ignored. Used
    /// when no options are passed to the snapshot assertion entry points.
    /// </summary>
    public static SnapshotOptions Default { get; } = new();

    /// <summary>
    /// The defaults with the final newline ignored (<see cref="TrailingNewline"/> is
    /// <see cref="SnapshotTrailingNewline.Optional"/>); line breaks are normalized to LF
    /// (<see cref="LineEndingMode"/> is <see cref="SnapshotLineEndingMode.NormalizeToLF"/>), as by default. Every line
    /// break still counts, so blank lines and where lines break are compared. BOM and per-line trailing-whitespace
    /// handling stay at their defaults. Before 0.9.0 the preset removed line breaks altogether.
    /// </summary>
    public static SnapshotOptions NormalizedLineEndings { get; } = new()
    {
        LineEndingMode = SnapshotLineEndingMode.NormalizeToLF,
        TrailingNewline = SnapshotTrailingNewline.Optional,
    };

    /// <summary>How line-ending differences between the actual content and the expected
    /// baseline are handled. Defaults to <see cref="SnapshotLineEndingMode.NormalizeToLF"/>: CRLF, LF and a lone CR
    /// compare equal, and accept mode writes LF. Set <see cref="SnapshotLineEndingMode.Ordinal"/> to compare line
    /// endings. (Before 0.12.0 the default was <see cref="SnapshotLineEndingMode.Ordinal"/>; the enum's own default
    /// value, <c>default(SnapshotLineEndingMode)</c>, still is.)</summary>
    public SnapshotLineEndingMode LineEndingMode { get; init; } = SnapshotLineEndingMode.NormalizeToLF;

    /// <summary>How a leading byte-order mark (U+FEFF) in the content is handled. Defaults to
    /// <see cref="SnapshotBomHandling.StripBom"/>: it is removed from both sides before comparison. Under
    /// <see cref="SnapshotBomHandling.PreserveBom"/> the byte-order mark at the start of the baseline file counts
    /// as a leading U+FEFF; under <see cref="SnapshotBomHandling.StripBom"/> it is not compared.</summary>
    public SnapshotBomHandling BomHandling { get; init; } = SnapshotBomHandling.StripBom;

    /// <summary>How per-line trailing whitespace is treated. Defaults to
    /// <see cref="SnapshotTrailingWhitespace.Preserve"/>: whitespace differences fail the
    /// match.</summary>
    public SnapshotTrailingWhitespace TrailingWhitespace { get; init; } = SnapshotTrailingWhitespace.Preserve;

    /// <summary>How the trailing newline at end-of-file is treated. Defaults to
    /// <see cref="SnapshotTrailingNewline.Required"/>: the trailing-newline state of both sides
    /// is preserved and compared, so a difference in it fails the comparison.</summary>
    public SnapshotTrailingNewline TrailingNewline { get; init; } = SnapshotTrailingNewline.Required;

    /// <summary>
    /// An optional caller-supplied transform applied to both the actual content and the expected
    /// baseline <em>before</em> any built-in normalization (BOM, line endings, trailing whitespace,
    /// trailing newline). Defaults to <see langword="null"/> (no transform). Use it to canonicalize
    /// content whose textual form is noisy but semantically irrelevant: JSON or XML reformatting,
    /// nondeterministic-collection sorting, masking volatile fields, decimal formatting. Prefer
    /// <see cref="WithNormalizer(Func{string, string})"/> to set it, which composes with any
    /// normalizer already configured.
    /// </summary>
    public Func<string, string>? Normalizer { get; init; }

    /// <summary>
    /// Returns a copy of these options with <paramref name="normalizer"/> applied before
    /// comparison. If a normalizer is already configured, the two compose: the existing one runs
    /// first, then <paramref name="normalizer"/>. The transform runs ahead of all built-in
    /// normalization, so the supplied delegate sees the raw rendered text.
    /// </summary>
    /// <param name="normalizer">A pure <see cref="string"/>-to-<see cref="string"/> transform.</param>
    /// <returns>A new <see cref="SnapshotOptions"/> with the composed normalizer.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="normalizer"/> is <see langword="null"/>.</exception>
    public SnapshotOptions WithNormalizer(Func<string, string> normalizer)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        var existing = Normalizer;
        Func<string, string> composed = existing is null
            ? normalizer
            : value => normalizer(existing(value));
        return this with { Normalizer = composed };
    }
}
