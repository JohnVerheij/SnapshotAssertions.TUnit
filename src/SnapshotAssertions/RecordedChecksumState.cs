namespace SnapshotAssertions;

/// <summary>What the PDBs next to the test assembly record for a source file.</summary>
internal enum RecordedChecksumState
{
    /// <summary>A SHA-256 checksum, the compiler's default.</summary>
    Sha256,

    /// <summary>A checksum of another algorithm, such as SHA-1 (<c>ChecksumAlgorithm</c>).</summary>
    OtherAlgorithm,

    /// <summary>Different checksums in different PDBs: two libraries that compile one linked file from different
    /// texts.</summary>
    Conflicting,
}
