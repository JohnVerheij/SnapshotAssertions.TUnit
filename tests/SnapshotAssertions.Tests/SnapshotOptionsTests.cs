using System;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins the strict-default behavior of <see cref="SnapshotOptions"/> and the
/// <see cref="SnapshotOptions.NormalizedLineEndings"/> preset. Both are part of the
/// stable surface; tests fail if either drifts.
/// </summary>
[Category("Smoke")]
[Timeout(5_000)]
internal sealed class SnapshotOptionsTests
{
    /// <summary>The default options normalize line breaks to LF and compare everything else as it is, apart from a
    /// leading byte-order mark.</summary>
    [Test]
    public async Task DefaultOptions_NormalizeLineEndings_CompareTheRest(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = SnapshotOptions.Default;

        await Assert.That(options.LineEndingMode).IsEqualTo(SnapshotLineEndingMode.NormalizeToLF);
        await Assert.That(options.BomHandling).IsEqualTo(SnapshotBomHandling.StripBom);
        await Assert.That(options.TrailingWhitespace).IsEqualTo(SnapshotTrailingWhitespace.Preserve);
        await Assert.That(options.TrailingNewline).IsEqualTo(SnapshotTrailingNewline.Required);
    }

    /// <summary>Options built without setting <see cref="SnapshotOptions.LineEndingMode"/> start from the same default,
    /// while the enum's own default value stays <see cref="SnapshotLineEndingMode.Ordinal"/>.</summary>
    [Test]
    public async Task OptionsWithoutLineEndingMode_NormalizeToLf_EnumDefaultStaysOrdinal(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var built = new SnapshotOptions { TrailingNewline = SnapshotTrailingNewline.Optional };
        var copied = SnapshotOptions.Default with { TrailingWhitespace = SnapshotTrailingWhitespace.TrimTrailingPerLine };
        SnapshotLineEndingMode enumDefault = default;

        await Assert.That(built.LineEndingMode).IsEqualTo(SnapshotLineEndingMode.NormalizeToLF);
        await Assert.That(copied.LineEndingMode).IsEqualTo(SnapshotLineEndingMode.NormalizeToLF);
        await Assert.That(enumDefault).IsEqualTo(SnapshotLineEndingMode.Ordinal);
    }

    /// <summary>The <see cref="SnapshotOptions.NormalizedLineEndings"/> preset normalizes to LF and ignores the final
    /// newline; BOM and per-line trailing-whitespace handling stay strict.</summary>
    [Test]
    public async Task NormalizedLineEndingsPreset_NormalizesToLfAndMakesFinalNewlineOptional(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = SnapshotOptions.NormalizedLineEndings;

        await Assert.That(options.LineEndingMode).IsEqualTo(SnapshotLineEndingMode.NormalizeToLF);
        await Assert.That(options.TrailingNewline).IsEqualTo(SnapshotTrailingNewline.Optional);
        await Assert.That(options.BomHandling).IsEqualTo(SnapshotBomHandling.StripBom);
        await Assert.That(options.TrailingWhitespace).IsEqualTo(SnapshotTrailingWhitespace.Preserve);
    }

    /// <summary>The default options carry no custom normalizer.</summary>
    [Test]
    public async Task DefaultOptions_NormalizerIsNull(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Assert.That(SnapshotOptions.Default.Normalizer).IsNull();
    }

    /// <summary>A null normalizer is rejected.</summary>
    [Test]
    public async Task WithNormalizer_Null_Throws(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Assert.That(() => SnapshotOptions.Default.WithNormalizer(null!)).Throws<ArgumentNullException>();
    }

    /// <summary>A single normalizer is stored and applied.</summary>
    [Test]
    public async Task WithNormalizer_StoresTheTransform(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = SnapshotOptions.Default.WithNormalizer(value => value.Trim());

        await Assert.That(options.Normalizer).IsNotNull();
        await Assert.That(options.Normalizer!("  x  ")).IsEqualTo("x");
    }

    /// <summary>Chained normalizers compose in registration order: the first registered runs first.</summary>
    [Test]
    public async Task WithNormalizer_Composes_InRegistrationOrder(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = SnapshotOptions.Default
            .WithNormalizer(value => value + "1")
            .WithNormalizer(value => value + "2");

        await Assert.That(options.Normalizer!("x")).IsEqualTo("x12");
    }
}
