using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CoreAssertions;

namespace SnapshotAssertions;

/// <summary>
/// Finds the files of a snapshot assertion: from an explicit path or name, or from the running test, in the folders that the
/// build recorded for the test project. Every test framework uses it, with its own description of the running test.
/// </summary>
internal static class SnapshotLocator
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

    /// <summary>Resolves the snapshot files with the output directory of this process and the options that the build recorded
    /// for it.</summary>
    /// <remarks>
    /// When accept-mode is active (<see cref="SnapshotAcceptMode.IsActive()"/>), a snapshot with a name, given or of the
    /// running test, resolves against the source-tree <c>Snapshots/</c> folder rather than the runtime copy under <c>bin/</c>,
    /// so that the accepted baseline is written where it is committed and read from. An explicit path already points at a
    /// caller-chosen file and is never redirected.
    /// </remarks>
    /// <param name="explicitPath">An explicit baseline file path (from <c>.AtPath(...)</c>), or <see langword="null"/>.</param>
    /// <param name="explicitName">An explicit snapshot name (from <c>.WithName(...)</c>), or <see langword="null"/>.</param>
    /// <param name="test">The running test, or <see langword="null"/> when none is running.</param>
    /// <param name="acceptModeOverride">Optional override for accept-mode detection. When <see langword="null"/> (the
    /// default), the live environment is consulted. Tests pass an explicit value to keep their behavior independent of the
    /// host environment.</param>
    /// <returns>The files.</returns>
    /// <exception cref="InvalidOperationException">There is no explicit name or path, and no test is running or its data rows
    /// cannot be told apart.</exception>
    internal static ResolvedSnapshot ResolveInThisProcess(
        string? explicitPath,
        string? explicitName,
        RunningTest? test,
        bool? acceptModeOverride = null)
        => Resolve(explicitPath, explicitName, test, acceptModeOverride, AppContext.BaseDirectory, GetProjectDirectory(), BuildCopiesBaselines());

    /// <summary>
    /// Resolves the snapshot paths and, for a default-named or <c>.WithName(...)</c> baseline whose project
    /// folder is known, the baseline path under the project's <c>Snapshots/</c> folder and, in accept mode, the copy in
    /// the test output directory. That copy is only for a project whose build makes it: written for another, it would let
    /// this machine pass where a clean one has no baseline.
    /// </summary>
    /// <param name="explicitPath">An explicit baseline file path, or <see langword="null"/>.</param>
    /// <param name="explicitName">An explicit snapshot name, or <see langword="null"/>.</param>
    /// <param name="test">The running test, or <see langword="null"/> when none is running.</param>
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
    /// <exception cref="InvalidOperationException">There is no explicit name or path, and no test is running or its data rows
    /// cannot be told apart.</exception>
    internal static ResolvedSnapshot Resolve(
        string? explicitPath,
        string? explicitName,
        RunningTest? test,
        bool? acceptModeOverride,
        string baseDirectory,
        string? projectDirectory,
        bool buildCopiesBaselines)
    {
        if (explicitPath is not null)
            return new ResolvedSnapshot(SnapshotFileResolver.ResolveByFile(explicitPath));

        var acceptMode = acceptModeOverride ?? SnapshotAcceptMode.IsActive();
        var paths = ResolveNamed(ResolveSnapshotsDirectory(acceptMode, baseDirectory, projectDirectory), explicitName, test);

        var knownProject = ExistingDirectoryOrNull(projectDirectory);
        if (knownProject is null)
            return new ResolvedSnapshot(paths);

        var projectBaseline = ResolveNamed(ProjectSnapshotsDirectory(knownProject), explicitName, test).ExpectedFilePath;
        SnapshotPaths? outputCopy = acceptMode && buildCopiesBaselines
            ? ResolveNamed(SnapshotFileResolver.GetDefaultSnapshotsDirectory(baseDirectory), explicitName, test)
            : null;
        return new ResolvedSnapshot(paths, projectBaseline, outputCopy);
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

    /// <summary>
    /// Picks the snapshots directory for a snapshot with a name, given or of the running test. The
    /// read path uses the runtime copy under <c>bin/</c> (<see cref="AppContext.BaseDirectory"/>);
    /// accept-mode instead targets the source-tree <c>Snapshots/</c> folder so the accepted
    /// baseline lands where it is committed. That folder is the recorded project directory when known
    /// (see <see cref="GetProjectDirectory"/>), otherwise the nearest ancestor of the base directory with a
    /// <c>*.csproj</c>, <c>*.fsproj</c> or <c>*.vbproj</c>. Falls back to the runtime <c>Snapshots/</c> folder
    /// when neither can be found (e.g. a single-file publish).
    /// </summary>
    /// <param name="acceptMode">Whether accept mode is active.</param>
    /// <param name="baseDirectory">The runtime base directory to resolve from, normally
    /// <see cref="AppContext.BaseDirectory"/>. Injectable so the source-tree fallback can be
    /// exercised from a directory with no ancestor project file.</param>
    /// <param name="projectDirectory">The project directory recorded by the build, or <see langword="null"/>
    /// when unknown. Injectable like <paramref name="baseDirectory"/>.</param>
    /// <returns>The absolute snapshots directory to resolve against.</returns>
    internal static string ResolveSnapshotsDirectory(bool acceptMode, string baseDirectory, string? projectDirectory)
    {
        var runtimeDirectory = SnapshotFileResolver.GetDefaultSnapshotsDirectory(baseDirectory);
        if (!acceptMode)
            return runtimeDirectory;

        var knownProject = ExistingDirectoryOrNull(projectDirectory);
        if (knownProject is not null)
            return ProjectSnapshotsDirectory(knownProject);

        return SnapshotFileResolver.TryResolveSourceSnapshotsDirectory(baseDirectory)
            ?? runtimeDirectory;
    }

    /// <summary>
    /// Resolves the path of a document: a fully qualified path as it is, any other against the test project's directory,
    /// which the package's build targets record (on Windows, <c>\docs\x.md</c> takes that directory's drive).
    /// </summary>
    /// <param name="documentPath">The document path as passed.</param>
    /// <param name="projectDirectory">The test project's directory, normally from <see cref="GetProjectDirectory"/>, or
    /// <see langword="null"/> when unknown.</param>
    /// <returns>The full path.</returns>
    /// <exception cref="InvalidOperationException">The path is relative and the project directory is unknown.</exception>
    internal static string ResolveDocumentPath(string documentPath, string? projectDirectory)
    {
        if (Path.IsPathFullyQualified(documentPath))
            return Path.GetFullPath(documentPath);

        if (projectDirectory is null)
        {
            throw new InvalidOperationException(
                "MatchesDocumentBlock resolves the relative path '" + MessageText.EscapeLineBreaks(documentPath) + "' against the test " +
                "project's directory, which the package's build targets record as the runtime option " +
                ProjectDirectoryKey + "; this run has no such directory (the option is missing, or the " +
                "directory does not exist). Pass an absolute path.");
        }

        return Path.GetFullPath(documentPath, projectDirectory);
    }

    /// <summary>Resolves a snapshot with a name, given or of the running test, inside <paramref name="directory"/>.</summary>
    /// <param name="directory">The snapshots directory.</param>
    /// <param name="explicitName">An explicit snapshot name, or <see langword="null"/> for the one of the test.</param>
    /// <param name="test">The running test, or <see langword="null"/> when none is running.</param>
    /// <returns>The expected and actual paths.</returns>
    /// <exception cref="InvalidOperationException">There is no name, and no test is running or its data rows cannot be told
    /// apart.</exception>
    private static SnapshotPaths ResolveNamed(string directory, string? explicitName, RunningTest? test)
    {
        if (explicitName is not null)
            return SnapshotFileResolver.ResolveByName(directory, explicitName);

        if (test is null)
        {
            throw new InvalidOperationException(
                "MatchesSnapshot() without a name or a path is named after the running test, and no test is running here. " +
                "Call it from a test method, or pass a name with .WithName(\"...\") (or MatchesSnapshot(name)) or a file " +
                "path with .AtPath(\"...\") (or MatchesSnapshotFile(path)).");
        }

        if (test.MethodArguments is not { } methodArguments)
        {
            throw new InvalidOperationException(
                "MatchesSnapshot() without a name or a path tells the data rows of a test apart by their arguments, and the " +
                $"test framework does not give those of {test.ClassName}.{test.MethodName}. Pass a name for each row with " +
                ".WithName(\"...\") (or MatchesSnapshot(name)).");
        }

        return SnapshotFileResolver.ResolveByTest(
            directory,
            test.ClassName,
            Joined(test.ClassTypeArguments, test.ClassArguments),
            test.MethodName,
            AreShown(test.MethodTypeArguments, methodArguments) ? methodArguments : Joined(test.MethodTypeArguments, methodArguments));
    }

    /// <summary>Returns whether the arguments of a test method show its type arguments: there is an argument of each of those
    /// types, or of a type made of it, such as an array or a list. The framework chose them by the arguments then, and MSTest and
    /// xUnit.net, which do not give them, name the same row the same way. Type arguments that the test gives itself are not
    /// shown, unless the row has an argument of that type for another parameter: the types of the parameters are not
    /// known here.</summary>
    /// <param name="typeArguments">The type arguments; none are always shown.</param>
    /// <param name="arguments">The arguments.</param>
    /// <returns>Whether the arguments tell the rows apart without the type arguments.</returns>
    private static bool AreShown(IReadOnlyList<Type> typeArguments, IReadOnlyList<object?> arguments)
        => typeArguments.All(typeArgument => arguments.Any(argument => argument is not null && IsMadeOf(argument.GetType(), typeArgument)));

    /// <summary>Returns whether a type is another one, or an array or a generic type of it, at any depth.</summary>
    /// <param name="type">The type.</param>
    /// <param name="part">The other type.</param>
    /// <returns>Whether <paramref name="type"/> has <paramref name="part"/> in it.</returns>
    private static bool IsMadeOf(Type type, Type part)
        => type == part
            || (type.GetElementType() is { } element && IsMadeOf(element, part))
            || Array.Exists(type.GenericTypeArguments, argument => IsMadeOf(argument, part));

    /// <summary>Returns the type arguments and the arguments of a test class or method as one list: together they tell its runs
    /// apart.</summary>
    /// <param name="typeArguments">The type arguments.</param>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The list.</returns>
    private static IReadOnlyList<object?> Joined(IReadOnlyList<Type> typeArguments, IReadOnlyList<object?> arguments)
        => typeArguments.Count is 0 ? arguments : [.. typeArguments, .. arguments];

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
}
