using System.Runtime.InteropServices;

namespace SnapshotAssertions;

/// <summary>The checksum the PDBs next to the test assembly record for a source file.</summary>
/// <param name="State">What they record.</param>
/// <param name="Value">The SHA-256 as hexadecimal digits, for <see cref="RecordedChecksumState.Sha256"/>; otherwise
/// empty.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct RecordedChecksum(RecordedChecksumState State, string Value);
