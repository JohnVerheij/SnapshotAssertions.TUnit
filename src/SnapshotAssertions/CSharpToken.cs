using System.Runtime.InteropServices;

namespace SnapshotAssertions;

/// <summary>A token of C# source: its kind, where it starts, its length, and the 1-based line it starts on, counted as
/// the compiler counts lines (a carriage return and line feed, a carriage return, a line feed, U+0085, U+2028 and U+2029
/// each end a line).</summary>
/// <param name="Kind">The kind.</param>
/// <param name="Start">The index of the first character.</param>
/// <param name="Length">The number of characters.</param>
/// <param name="Line">The 1-based line of the first character.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct CSharpToken(CSharpTokenKind Kind, int Start, int Length, int Line)
{
    /// <summary>The index after the last character.</summary>
    internal int End => Start + Length;
}
