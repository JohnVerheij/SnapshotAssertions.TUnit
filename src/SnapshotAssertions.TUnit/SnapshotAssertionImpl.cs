using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;
using TUnit.Assertions.Core;
using TUnit.Core;

namespace SnapshotAssertions.TUnit;

/// <summary>
/// Shared pipeline used by both <see cref="SnapshotAssertion"/> (string source) and
/// <see cref="RenderedSnapshotAssertion{T}"/> (typed source + renderer). Pulls the
/// path-resolution and scrubber-apply-then-evaluate logic out so the renderer-based
/// assertion does not have to duplicate it.
/// </summary>
internal static class SnapshotAssertionImpl
{
    /// <summary>
    /// The runtime host configuration option the package's build targets set to the consuming project's
    /// directory. Internal on purpose: no public member exposes the key.
    /// </summary>
    internal const string ProjectDirectoryKey = "SnapshotAssertions.ProjectDirectory";

    /// <summary>
    /// The runtime host configuration option the package's build targets set to <see langword="true"/> when they make the
    /// build copy the baselines, and leave out when the project turned that off.
    /// </summary>
    internal const string CopiesBaselinesKey = "SnapshotAssertions.CopiesBaselines";

    /// <summary>
    /// The running test's token, so that a test timeout also ends a file wait (a retry on a shared file, or another
    /// process's lock in accept mode); <see cref="CancellationToken.None"/> outside a test.
    /// </summary>
    /// <returns>The token.</returns>
    internal static CancellationToken TestCancellationToken()
        => TestContext.Current?.Execution.CancellationToken ?? CancellationToken.None;

    /// <summary>
    /// Applies the supplied scrubber chain (if any), evaluates the snapshot against the
    /// resolved paths, and projects the result to a TUnit <see cref="AssertionResult"/>.
    /// IO failures from the evaluator propagate to the caller rather than being wrapped as
    /// a failed assertion; the misuse signal is more useful raw at the call site. When
    /// <see cref="ResolvedSnapshot.ProjectBaselinePath"/> is known, a failure message gets one extra line after the
    /// core description naming that project-side path. When <see cref="ResolvedSnapshot.OutputCopy"/> is set, a snapshot
    /// that passed also updates that copy.
    /// </summary>
    /// <param name="content">The actual text.</param>
    /// <param name="scrubbers">The scrubber chain to apply first, or <see langword="null"/>.</param>
    /// <param name="options">The comparison options.</param>
    /// <param name="snapshot">The resolved files.</param>
    /// <param name="cancellationToken">A token to cancel the evaluation.</param>
    /// <returns>The TUnit assertion result.</returns>
    public static async Task<AssertionResult> EvaluateAsync(
        string content,
        IReadOnlyList<SnapshotScrubber>? scrubbers,
        SnapshotOptions options,
        ResolvedSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        content = ApplyScrubbers(content, scrubbers);
        var result = await SnapshotEvaluator.EvaluateAsync(
            content, snapshot.Paths, options, acceptModeOverride: null, TestContext.Current?.Metadata.TestDetails.TestId, cancellationToken).ConfigureAwait(false);
        if (!result.IsPass)
            return AssertionResult.Failed(DescribeFailure(result, snapshot.ProjectBaselinePath));

        if (snapshot.OutputCopy is { } outputCopy)
            await OutputCopy.UpdateAsync(snapshot.Paths.ExpectedFilePath, outputCopy, cancellationToken).ConfigureAwait(false);

        return AssertionResult.Passed;
    }

    /// <summary>Applies a scrubber chain to the content, left to right with one shared
    /// <see cref="SnapshotScrubberState"/>.</summary>
    /// <param name="content">The actual text.</param>
    /// <param name="scrubbers">The scrubber chain, or <see langword="null"/>.</param>
    /// <returns>The scrubbed text.</returns>
    /// <exception cref="InvalidOperationException">A scrubber returned <see langword="null"/>.</exception>
    internal static string ApplyScrubbers(string content, IReadOnlyList<SnapshotScrubber>? scrubbers)
    {
        if (scrubbers is not { Count: > 0 })
            return content;

        var state = new SnapshotScrubberState();
        for (var i = 0; i < scrubbers.Count; i++)
        {
            var scrubber = scrubbers[i];
            content = scrubber.Apply(content, state)
                ?? throw new InvalidOperationException(
                    $"The scrubber {scrubber.GetType().Name} returned null; a scrubber must return a string.");
        }

        return content;
    }

    /// <summary>
    /// Builds the failure message: the core description, plus a <c>Project baseline:</c> line when the
    /// project-side path is known.
    /// </summary>
    /// <param name="result">The failed snapshot result.</param>
    /// <param name="projectBaselinePath">The project-side baseline path, or <see langword="null"/>.</param>
    /// <returns>The message text.</returns>
    private static string DescribeFailure(SnapshotResult result, string? projectBaselinePath)
    {
        var description = result.Describe();
        return projectBaselinePath is null
            ? description
            : description + "Project baseline: " + MessageText.EscapeLineBreaks(projectBaselinePath) + Environment.NewLine;
    }

    /// <summary>
    /// Resolves the expected / actual file paths for a snapshot. Honors an explicit file
    /// path or explicit name; otherwise derives the name from the active TUnit test context.
    /// </summary>
    /// <remarks>
    /// When accept-mode is active (<see cref="SnapshotAcceptMode.IsActive()"/>), name- and
    /// test-context-derived snapshots resolve against the source-tree <c>Snapshots/</c> folder
    /// rather than the runtime copy under <c>bin/</c>, so that the accepted baseline is written
    /// where it is committed and read from. An explicit <c>.AtPath(...)</c> already points at a
    /// caller-chosen file and is never redirected.
    /// </remarks>
    /// <param name="explicitPath">An explicit baseline file path (from <c>.AtPath(...)</c>), or
    /// <see langword="null"/>.</param>
    /// <param name="explicitName">An explicit snapshot name (from <c>.WithName(...)</c>), or
    /// <see langword="null"/>.</param>
    /// <param name="acceptModeOverride">Optional override for accept-mode detection. When
    /// <see langword="null"/> (the default), the live environment is consulted. Tests pass an
    /// explicit value to keep their behavior independent of the host environment.</param>
    /// <returns>The expected and actual paths.</returns>
    /// <exception cref="InvalidOperationException">No explicit name or path was supplied and
    /// no active TUnit test context is available.</exception>
    public static SnapshotPaths ResolvePaths(string? explicitPath, string? explicitName, bool? acceptModeOverride = null)
        => ResolveInThisProcess(explicitPath, explicitName, acceptModeOverride).Paths;

    /// <summary>Resolves the snapshot files with the output directory of this process and the options that the build recorded
    /// for it.</summary>
    /// <param name="explicitPath">An explicit baseline file path, or <see langword="null"/>.</param>
    /// <param name="explicitName">An explicit snapshot name, or <see langword="null"/>.</param>
    /// <param name="acceptModeOverride">Optional accept-mode override; <see langword="null"/> consults the
    /// live environment.</param>
    /// <returns>The files.</returns>
    /// <exception cref="InvalidOperationException">No explicit name or path was supplied and
    /// no active TUnit test context is available.</exception>
    internal static ResolvedSnapshot ResolveInThisProcess(string? explicitPath, string? explicitName, bool? acceptModeOverride = null)
        => Resolve(explicitPath, explicitName, acceptModeOverride, AppContext.BaseDirectory, GetProjectDirectory(), BuildCopiesBaselines());

    /// <summary>
    /// Resolves the snapshot paths and, for a default-named or <c>.WithName(...)</c> baseline whose project
    /// folder is known, the baseline path under the project's <c>Snapshots/</c> folder and, in accept mode, the copy in
    /// the test output directory. That copy is only for a project whose build makes it: written for another, it would let
    /// this machine pass where a clean one has no baseline.
    /// </summary>
    /// <param name="explicitPath">An explicit baseline file path, or <see langword="null"/>.</param>
    /// <param name="explicitName">An explicit snapshot name, or <see langword="null"/>.</param>
    /// <param name="acceptModeOverride">Optional accept-mode override; <see langword="null"/> consults the
    /// live environment.</param>
    /// <param name="baseDirectory">The runtime base directory, normally <see cref="AppContext.BaseDirectory"/>.</param>
    /// <param name="projectDirectory">The project directory recorded by the build, normally from
    /// <see cref="GetProjectDirectory"/>; <see langword="null"/> or a missing directory means unknown.</param>
    /// <param name="buildCopiesBaselines">Whether the package's build targets copy the baselines, normally from
    /// <see cref="BuildCopiesBaselines"/>.</param>
    /// <returns>The paths, plus the project-side baseline path and the output copy (both <see langword="null"/> for an
    /// explicit path or an unknown project folder, the copy also outside accept mode and when the build does not make
    /// it).</returns>
    /// <exception cref="InvalidOperationException">No explicit name or path was supplied and
    /// no active TUnit test context is available.</exception>
    internal static ResolvedSnapshot Resolve(
        string? explicitPath,
        string? explicitName,
        bool? acceptModeOverride,
        string baseDirectory,
        string? projectDirectory,
        bool buildCopiesBaselines)
    {
        if (explicitPath is not null)
            return new ResolvedSnapshot(SnapshotFileResolver.ResolveByFile(explicitPath));

        var acceptMode = acceptModeOverride ?? SnapshotAcceptMode.IsActive();
        var paths = ResolveNamed(ResolveSnapshotsDirectory(acceptMode, baseDirectory, projectDirectory), explicitName);

        var knownProject = ExistingDirectoryOrNull(projectDirectory);
        if (knownProject is null)
            return new ResolvedSnapshot(paths);

        var projectBaseline = ResolveNamed(ProjectSnapshotsDirectory(knownProject), explicitName).ExpectedFilePath;
        SnapshotPaths? outputCopy = acceptMode && buildCopiesBaselines
            ? ResolveNamed(SnapshotFileResolver.GetDefaultSnapshotsDirectory(baseDirectory), explicitName)
            : null;
        return new ResolvedSnapshot(paths, projectBaseline, outputCopy);
    }

    /// <summary>Resolves a name- or test-context-derived snapshot inside <paramref name="directory"/>.</summary>
    /// <param name="directory">The snapshots directory.</param>
    /// <param name="explicitName">An explicit snapshot name, or <see langword="null"/> to derive it from the
    /// active TUnit test.</param>
    /// <returns>The expected and actual paths.</returns>
    /// <exception cref="InvalidOperationException">No name was supplied and no TUnit test context is active.</exception>
    private static SnapshotPaths ResolveNamed(string directory, string? explicitName)
    {
        if (explicitName is not null)
            return SnapshotFileResolver.ResolveByName(directory, explicitName);

        var testContext = TestContext.Current
            ?? throw new InvalidOperationException(
                "MatchesSnapshot() with no name or explicit path requires an active TUnit test context " +
                "(TestContext.Current was null). Call from inside a [Test] method, pass a snapshot name " +
                "via .WithName(\"...\") (or the MatchesSnapshot(name) shorthand), or pass an explicit file " +
                "path via .AtPath(\"...\") (or MatchesSnapshotFile(path)).");

        var details = testContext.Metadata.TestDetails;
        var className = details.ClassType.Name;
        var methodName = details.MethodName;
        return SnapshotFileResolver.ResolveByTest(
            directory, className, details.TestClassArguments, methodName, details.TestMethodArguments);
    }

    /// <summary>
    /// Reads the project directory the package's build targets record as the runtime host configuration
    /// option <see cref="ProjectDirectoryKey"/> (no reflection).
    /// </summary>
    /// <returns>The directory when the option is set to an existing directory, otherwise <see langword="null"/>.</returns>
    internal static string? GetProjectDirectory()
        => ExistingDirectoryOrNull(AppContext.GetData(ProjectDirectoryKey) as string);

    /// <summary>Returns whether the package's build targets copy the baselines to the test output directory, from the runtime
    /// host configuration option <see cref="CopiesBaselinesKey"/>.</summary>
    /// <returns><see langword="false"/> when the project turned that off or does not import the targets.</returns>
    internal static bool BuildCopiesBaselines() => AppContext.TryGetSwitch(CopiesBaselinesKey, out var copies) && copies;

    /// <summary>Returns <paramref name="path"/> when it names an existing directory, otherwise <see langword="null"/>.</summary>
    /// <param name="path">A candidate directory path, or <see langword="null"/>.</param>
    /// <returns>The path, or <see langword="null"/>.</returns>
    private static string? ExistingDirectoryOrNull(string? path)
        => !string.IsNullOrEmpty(path) && Directory.Exists(path) ? path : null;

    /// <summary>Returns the <c>Snapshots/</c> folder under a project directory.</summary>
    /// <param name="projectDirectory">The project directory.</param>
    /// <returns>The absolute snapshots folder path.</returns>
    private static string ProjectSnapshotsDirectory(string projectDirectory)
        => Path.GetFullPath(Path.Combine(projectDirectory, SnapshotFileResolver.DefaultSnapshotsFolder));

    /// <summary>
    /// Picks the snapshots directory used for name- and test-context-derived resolution. The
    /// read path uses the runtime copy under <c>bin/</c> (<see cref="AppContext.BaseDirectory"/>);
    /// accept-mode instead targets the source-tree <c>Snapshots/</c> folder so the accepted
    /// baseline lands where it is committed. That folder is the recorded project directory when known
    /// (see <see cref="GetProjectDirectory"/>), otherwise the nearest ancestor of the base directory with a
    /// <c>*.csproj</c>, <c>*.fsproj</c> or <c>*.vbproj</c>. Falls back to the runtime <c>Snapshots/</c> folder
    /// when neither can be found (e.g. a single-file publish).
    /// </summary>
    /// <param name="acceptModeOverride">Optional accept-mode override; <see langword="null"/>
    /// consults the live environment.</param>
    /// <param name="baseDirectory">The runtime base directory to resolve from, normally
    /// <see cref="AppContext.BaseDirectory"/>. Injectable so the source-tree fallback can be
    /// exercised from a directory with no ancestor project file.</param>
    /// <param name="projectDirectory">The project directory recorded by the build, or <see langword="null"/>
    /// when unknown. Injectable like <paramref name="baseDirectory"/>.</param>
    /// <returns>The absolute snapshots directory to resolve against.</returns>
    internal static string ResolveSnapshotsDirectory(bool? acceptModeOverride, string baseDirectory, string? projectDirectory)
    {
        var runtimeDirectory = SnapshotFileResolver.GetDefaultSnapshotsDirectory(baseDirectory);

        var acceptMode = acceptModeOverride ?? SnapshotAcceptMode.IsActive();
        if (!acceptMode)
            return runtimeDirectory;

        var knownProject = ExistingDirectoryOrNull(projectDirectory);
        if (knownProject is not null)
            return ProjectSnapshotsDirectory(knownProject);

        return SnapshotFileResolver.TryResolveSourceSnapshotsDirectory(baseDirectory)
            ?? runtimeDirectory;
    }
}
