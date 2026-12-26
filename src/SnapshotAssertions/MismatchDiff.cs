using System.Runtime.InteropServices;

namespace SnapshotAssertions;

/// <summary>The rendered diff of a mismatch, with the scrubber suggestions for it. The suggestions come from the whole texts:
/// the diff leaves out matching lines and is cut after <see cref="LineDiffRenderer.MaxDifferingLines"/>, so it does not
/// show all the values of both sides.</summary>
/// <param name="Text">The diff.</param>
/// <param name="Suggestions">The suggestions as they are shown below the diff, or an empty string.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct MismatchDiff(string Text, string Suggestions);
