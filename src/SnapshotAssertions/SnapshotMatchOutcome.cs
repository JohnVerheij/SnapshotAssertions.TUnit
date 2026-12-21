namespace SnapshotAssertions;

/// <summary>The classification of a snapshot comparison outcome.</summary>
public enum SnapshotMatchOutcome
{
    /// <summary>Actual content matched the expected baseline, or the inline snapshot's expected value, byte-for-byte
    /// (after applicable option-driven normalization).</summary>
    Matched,

    /// <summary>Actual content did not match the expected baseline, or the inline snapshot's expected value. The diff
    /// is available on the result's description.</summary>
    Mismatched,

    /// <summary>The expected baseline file does not exist. The first run after introducing a
    /// snapshot test produces this outcome; the actual content is written next to where the
    /// expected file would be so the user can inspect and accept it. For an inline snapshot: the call has no expected
    /// value yet, and the description shows the value.</summary>
    NoBaseline,

    /// <summary>The actual content did not match or no baseline existed, but accept-mode was active
    /// (<c>SNAPSHOT_ACCEPT=1</c> in a non-CI environment, or with <c>SNAPSHOT_ACCEPT_IN_CI=1</c>), so the normalized actual content was written
    /// as the expected baseline, or into the inline snapshot's literal (or found written there by another test process),
    /// and the comparison treats this as a pass.</summary>
    Accepted,
}
