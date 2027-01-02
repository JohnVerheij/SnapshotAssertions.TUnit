using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAssertions;

namespace SnapshotAssertions;

/// <summary>
/// The assertion that a text is the block of lines between two marker lines of a document, such as a generated table in a
/// Markdown file. Created by <c>MatchesDocumentBlock(...)</c> on <c>Assert.That(value)</c>. In accept mode it writes a block that
/// differs into the document.
/// </summary>
/// <remarks>
/// A misuse or a file problem is not a failed assertion. It comes as its own exception when the assertion is awaited: an
/// <see cref="InvalidOperationException"/> for a path that is not fully qualified when the build recorded no existing project
/// directory, an <see cref="ArgumentException"/> for a line of the text that is a marker line, ends with a carriage return, or
/// holds a lone surrogate, an <see cref="System.IO.InvalidDataException"/> for a document that is not valid text in its encoding,
/// and an <see cref="System.IO.IOException"/> or <see cref="UnauthorizedAccessException"/> when the document cannot be read or
/// written, or, in accept mode, is a symbolic link (see <see cref="DocumentBlockEvaluator"/>). A document without the block fails
/// the assertion.
/// </remarks>
public sealed class DocumentBlockCheck : Assertion<string>
{
    /// <summary>The document, as given in the call.</summary>
    private readonly string _documentPath;

    /// <summary>The line that opens the block.</summary>
    private readonly string _beginMarker;

    /// <summary>The line that closes the block.</summary>
    private readonly string _endMarker;

    /// <summary>Initializes a new instance of the <see cref="DocumentBlockCheck"/> class.</summary>
    /// <param name="subject">The subject.</param>
    /// <param name="documentPath">The document, fully qualified or relative to the test project's directory.</param>
    /// <param name="beginMarker">The line that opens the block.</param>
    /// <param name="endMarker">The line that closes the block.</param>
    internal DocumentBlockCheck(Subject<string> subject, string documentPath, string beginMarker, string endMarker)
        : base(subject, $".MatchesDocumentBlock(\"{documentPath}\", ...)")
    {
        _documentPath = documentPath;
        _beginMarker = beginMarker;
        _endMarker = endMarker;
    }

    /// <inheritdoc/>
    protected override string Expectation => "to match the block between the document's markers";

    /// <inheritdoc/>
    protected override async ValueTask<AssertionResult> CheckAsync(string value, CancellationToken cancellationToken)
    {
        var path = SnapshotLocator.ResolveDocumentPath(_documentPath, SnapshotLocator.GetProjectDirectory());
        var result = await DocumentBlockEvaluator.EvaluateAsync(value, path, _beginMarker, _endMarker, cancellationToken).ConfigureAwait(false);
        return result.IsPass ? AssertionResult.Passed : AssertionResult.Failed(MessageText.AfterBut(result.Describe()));
    }
}
