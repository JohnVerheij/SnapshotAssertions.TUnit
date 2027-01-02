using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAssertions;

namespace SnapshotAssertions;

/// <summary>
/// The assertion that a text is that of a snapshot file, or that the text of a value is. Created by
/// <c>MatchesSnapshot(...)</c> and <c>MatchesSnapshotFile(...)</c> on <c>Assert.That(value)</c>. The file is named after the
/// running test, unless <see cref="WithName"/> or <see cref="AtPath"/> says otherwise.
/// </summary>
/// <remarks>
/// <para>
/// When the text differs or there is no snapshot yet, the actual text is written to a file next to the copy of the snapshot in
/// the test output directory (<c>.actual.txt</c>), or for a custom path next to that file
/// (<see cref="SnapshotFileResolver.ResolveByFile(string)"/> names it), and the failure message shows both paths and the
/// difference. With the environment variable <c>SNAPSHOT_ACCEPT=1</c> the assertion writes the
/// text to the snapshot file instead and passes (see <see cref="SnapshotAcceptMode"/>, also for CI).
/// </para>
/// <para>
/// A misuse or a file problem is not a failed assertion. It comes as its own exception when the assertion is awaited: an
/// <see cref="InvalidOperationException"/> when a scrubber returns <see langword="null"/>, and without a name or a path when no
/// test is running or the framework does not give the arguments of the data row (xUnit.net with Native AOT), an
/// <see cref="ArgumentException"/> for a name that cannot be the name of a file, and an <see cref="System.IO.IOException"/> or
/// <see cref="UnauthorizedAccessException"/> when a file cannot be read or written (see
/// <see cref="SnapshotEvaluator.EvaluateAsync(string, SnapshotPaths, SnapshotOptions, CancellationToken)"/>). An exception of a
/// renderer or a scrubber comes as it is.
/// </para>
/// </remarks>
/// <typeparam name="T">The type of the value.</typeparam>
public sealed class SnapshotCheck<T> : Assertion<T>
{
    /// <summary>Gives the text of the value.</summary>
    private readonly Func<T, string> _render;

    /// <summary>The name given with <see cref="WithName"/>, or <see langword="null"/>.</summary>
    private string? _name;

    /// <summary>The path given with <see cref="AtPath"/>, or <see langword="null"/>.</summary>
    private string? _path;

    /// <summary>The comparison options.</summary>
    private SnapshotOptions _options = SnapshotOptions.Default;

    /// <summary>The scrubbers in the order they were added, or <see langword="null"/> for none.</summary>
    private List<SnapshotScrubber>? _scrubbers;

    /// <summary>Initializes a new instance of the <see cref="SnapshotCheck{T}"/> class.</summary>
    /// <param name="subject">The subject.</param>
    /// <param name="call">The source text of the call, for the failure message.</param>
    /// <param name="render">Gives the text of the value.</param>
    internal SnapshotCheck(Subject<T> subject, string call, Func<T, string> render)
        : base(subject, call)
        => _render = render;

    /// <inheritdoc/>
    protected override string Expectation => "to match the snapshot baseline";

    /// <inheritdoc/>
    public override SnapshotCheck<T> Because(string reason)
    {
        SetReason(reason);
        return this;
    }

    /// <summary>Names the snapshot, instead of the running test: for a test with more than one, for example.</summary>
    /// <param name="snapshotName">The name of the file in the project's <c>Snapshots/</c> folder, without
    /// <c>.expected.txt</c>.</param>
    /// <returns>This assertion.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshotName"/> is <see langword="null"/>.</exception>
    public SnapshotCheck<T> WithName(string snapshotName)
    {
        ArgumentNullException.ThrowIfNull(snapshotName);
        AddCall($".WithName(\"{snapshotName}\")");
        return Named(snapshotName);
    }

    /// <summary>Compares with the file at a path, instead of one in the project's <c>Snapshots/</c> folder.</summary>
    /// <param name="filePath">The path of the snapshot file. A relative one starts at the current directory of the test
    /// process.</param>
    /// <returns>This assertion.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filePath"/> is <see langword="null"/>.</exception>
    public SnapshotCheck<T> AtPath(string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        AddCall($".AtPath(\"{filePath}\")");
        return InFile(filePath);
    }

    /// <summary>Sets the comparison options: line endings, byte order mark, trailing white space and the last line
    /// break.</summary>
    /// <param name="options">The options.</param>
    /// <returns>This assertion.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public SnapshotCheck<T> WithOptions(SnapshotOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        AddCall(".WithOptions(...)");
        return Comparing(options);
    }

    /// <summary>
    /// Adds a scrubber, which replaces what differs in every run, such as an ID or a time. Several scrubbers run in the order
    /// they were added, each on the text of the one before it. They share one <see cref="SnapshotScrubberState"/>, so a value
    /// that comes back keeps its number.
    /// </summary>
    /// <param name="scrubber">The scrubber: <see cref="Scrubbers.Default"/>, for example, or one of the others in
    /// <see cref="Scrubbers"/>.</param>
    /// <returns>This assertion.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scrubber"/> is <see langword="null"/>.</exception>
    public SnapshotCheck<T> WithScrubber(SnapshotScrubber scrubber)
    {
        ArgumentNullException.ThrowIfNull(scrubber);
        AddCall(".WithScrubber(...)");
        (_scrubbers ??= []).Add(scrubber);
        return this;
    }

    /// <summary>Sets the name, without adding a call to the failure message.</summary>
    /// <param name="snapshotName">The name.</param>
    /// <returns>This assertion.</returns>
    internal SnapshotCheck<T> Named(string snapshotName)
    {
        _name = snapshotName;
        return this;
    }

    /// <summary>Sets the path, without adding a call to the failure message.</summary>
    /// <param name="filePath">The path.</param>
    /// <returns>This assertion.</returns>
    internal SnapshotCheck<T> InFile(string filePath)
    {
        _path = filePath;
        return this;
    }

    /// <summary>Sets the options, without adding a call to the failure message.</summary>
    /// <param name="options">The options.</param>
    /// <returns>This assertion.</returns>
    internal SnapshotCheck<T> Comparing(SnapshotOptions options)
    {
        _options = options;
        return this;
    }

    /// <inheritdoc/>
    protected override async ValueTask<AssertionResult> CheckAsync(T value, CancellationToken cancellationToken)
    {
        if (_render(value) is not { } content)
            return AssertionResult.Failed("the renderer returned null");

        var test = Subject.Framework.CurrentTest;
        var snapshot = SnapshotLocator.ResolveInThisProcess(_path, _name, test);
        var failure = await SnapshotRun.FindFailureAsync(content, _scrubbers, _options, snapshot, test?.Id, cancellationToken).ConfigureAwait(false);
        return failure is null ? AssertionResult.Passed : AssertionResult.Failed(MessageText.AfterBut(failure));
    }
}
