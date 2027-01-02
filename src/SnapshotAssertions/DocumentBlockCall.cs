using System;

namespace SnapshotAssertions;

/// <summary>Checks the arguments of <c>MatchesDocumentBlock(...)</c> at the call, rather than when the assertion runs.</summary>
internal static class DocumentBlockCall
{
    /// <summary>Throws for an argument that no document can match.</summary>
    /// <param name="documentPath">The document.</param>
    /// <param name="beginMarker">The line that opens the block.</param>
    /// <param name="endMarker">The line that closes the block.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="documentPath"/> is empty or white space; a marker is empty or
    /// holds a line break; or the markers are equal.</exception>
    internal static void ThrowIfInvalid(string documentPath, string beginMarker, string endMarker)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentPath);
        ArgumentException.ThrowIfNullOrEmpty(beginMarker);
        ArgumentException.ThrowIfNullOrEmpty(endMarker);
        ThrowIfLineBreak(beginMarker, nameof(beginMarker));
        ThrowIfLineBreak(endMarker, nameof(endMarker));
        if (string.Equals(beginMarker, endMarker, StringComparison.Ordinal))
            throw new ArgumentException("The end marker must differ from the begin marker.", nameof(endMarker));
    }

    /// <summary>Throws when a marker holds a line break.</summary>
    /// <param name="marker">The marker.</param>
    /// <param name="parameterName">The parameter it was passed as.</param>
    /// <exception cref="ArgumentException"><paramref name="marker"/> holds a line break.</exception>
    private static void ThrowIfLineBreak(string marker, string parameterName)
    {
        if (marker.AsSpan().IndexOfAny('\r', '\n') >= 0)
            throw new ArgumentException("A marker is one line: it must not hold a carriage return or line feed.", parameterName);
    }
}
