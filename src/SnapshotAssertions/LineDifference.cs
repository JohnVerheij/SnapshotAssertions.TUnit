using System.Runtime.InteropServices;

namespace SnapshotAssertions;

/// <summary>A part in which two texts differ: the lines that only the expected text has there, and those that only the actual
/// text has. The lines around it are the same.</summary>
/// <param name="ExpectedFrom">The index of the first expected line of the part.</param>
/// <param name="ExpectedCount">How many expected lines it has; 0 when lines were only added.</param>
/// <param name="ActualFrom">The index of its first actual line.</param>
/// <param name="ActualCount">How many actual lines it has; 0 when lines were only removed.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct LineDifference(int ExpectedFrom, int ExpectedCount, int ActualFrom, int ActualCount)
{
    /// <summary>Gets the index of the expected line after the part.</summary>
    internal int ExpectedTo => ExpectedFrom + ExpectedCount;

    /// <summary>Gets the index of the actual line after the part.</summary>
    internal int ActualTo => ActualFrom + ActualCount;
}
