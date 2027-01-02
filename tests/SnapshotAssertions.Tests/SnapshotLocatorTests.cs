using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CoreAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>Checks which files <see cref="SnapshotLocator"/> finds for a path, a name and a running test.</summary>
[Timeout(15_000)]
internal sealed class SnapshotLocatorTests
{
    private static readonly int[] Numbers = [7];

    /// <summary>
    /// Read path: with accept-mode off, a name-derived snapshot resolves against the runtime
    /// copy under <c>bin/</c> (<see cref="AppContext.BaseDirectory"/>).
    /// </summary>
    [Test]
    public async Task ResolvePaths_AcceptModeOff_ResolvesAgainstRuntimeBinDirectory(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var paths = SnapshotLocator.ResolveInThisProcess(explicitPath: null, explicitName: "ReadPath", test: null, acceptModeOverride: false).Paths;

        var expectedRuntimeDir = Path.Combine(AppContext.BaseDirectory, "Snapshots");
        await Assert.That(Path.GetDirectoryName(paths.ExpectedFilePath))
            .IsEqualTo(Path.GetFullPath(expectedRuntimeDir));
    }

    /// <summary>
    /// Accept path: with accept-mode on, the same name-derived snapshot resolves against the
    /// <em>source-tree</em> <c>Snapshots/</c> folder beside the test project file, not the
    /// <c>bin/</c> copy. This is the fix that makes an accepted baseline land where it is
    /// committed and read back, instead of being discarded with the build output.
    /// </summary>
    [Test]
    public async Task ResolvePaths_AcceptModeOn_ResolvesAgainstSourceSnapshotsDirectory(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var paths = SnapshotLocator.ResolveInThisProcess(explicitPath: null, explicitName: "AcceptPath", test: null, acceptModeOverride: true).Paths;

        var resolvedDir = Path.GetDirectoryName(paths.ExpectedFilePath)!;

        // The resolved accept target is the source project's Snapshots folder: it ends in
        // "Snapshots" and, crucially, is NOT under the build-output bin directory.
        await Assert.That(Path.GetFileName(resolvedDir)).IsEqualTo("Snapshots");
        await Assert.That(resolvedDir).DoesNotContain($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}");

        // It also differs from the read-path (bin) directory the same call produces with
        // accept-mode off, proving the redirect actually changed the target.
        var readPathDir = Path.GetDirectoryName(
            SnapshotLocator.ResolveInThisProcess(null, "AcceptPath", test: null, acceptModeOverride: false).Paths.ExpectedFilePath)!;
        await Assert.That(resolvedDir).IsNotEqualTo(readPathDir);
    }

    /// <summary>
    /// Accept-mode fallback: when no ancestor project file exists above the base directory (for
    /// example a single-file publish), the source-tree lookup returns null and resolution falls
    /// back to the runtime <c>Snapshots/</c> directory beside the base directory rather than
    /// fabricating a bogus source path.
    /// </summary>
    [Test]
    public async Task ResolveSnapshotsDirectory_AcceptModeOn_NoSourceTree_FallsBackToRuntimeDirectory(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // A deep temp directory with no *.csproj anywhere above it (system temp dirs never carry
        // one), so the source-tree lookup finds no ancestor project and returns null.
        var root = Path.Combine(Path.GetTempPath(), "snapshot-impl-fallback-" + Guid.NewGuid().ToString("N"));
        var baseDirectory = Path.Combine(root, "a", "b", "c");
        Directory.CreateDirectory(baseDirectory);
        try
        {
            var resolved = SnapshotLocator.ResolveSnapshotsDirectory(acceptMode: true, baseDirectory, projectDirectory: null);

            var expectedRuntimeDir = Path.GetFullPath(Path.Combine(baseDirectory, "Snapshots"));
            await Assert.That(resolved).IsEqualTo(expectedRuntimeDir);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Accept mode with a known project directory writes into that project's <c>Snapshots/</c> folder even
    /// when the base directory (the build output) is outside it and has no project file above it, as with
    /// <c>UseArtifactsOutput</c> or <c>dotnet test -o</c>.
    /// </summary>
    [Test]
    public async Task ResolveSnapshotsDirectory_AcceptModeOn_KnownProjectDirectory_UsesProjectSnapshots(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var root = CreateTempDirectory();
        try
        {
            var project = Path.Combine(root, "proj");
            var output = Path.Combine(root, "out", "bin");
            Directory.CreateDirectory(project);
            Directory.CreateDirectory(output);

            var resolved = SnapshotLocator.ResolveSnapshotsDirectory(true, output, project);

            await Assert.That(resolved).IsEqualTo(Path.GetFullPath(Path.Combine(project, "Snapshots")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Without accept mode the project directory is ignored: the read path stays the runtime copy.
    /// </summary>
    [Test]
    public async Task ResolveSnapshotsDirectory_AcceptModeOff_KnownProjectDirectory_UsesRuntimeDirectory(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var root = CreateTempDirectory();
        try
        {
            var project = Path.Combine(root, "proj");
            var output = Path.Combine(root, "out");
            Directory.CreateDirectory(project);
            Directory.CreateDirectory(output);

            var resolved = SnapshotLocator.ResolveSnapshotsDirectory(false, output, project);

            await Assert.That(resolved).IsEqualTo(Path.GetFullPath(Path.Combine(output, "Snapshots")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A recorded project directory that does not exist (a build from another machine, a moved checkout)
    /// is treated as unknown: accept mode falls back to the walk-up, which finds an F# project file.
    /// </summary>
    [Test]
    public async Task ResolveSnapshotsDirectory_AcceptModeOn_MissingProjectDirectory_FallsBackToWalkUp(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var root = CreateTempDirectory();
        try
        {
            var project = Path.Combine(root, "fsproj-dir");
            var output = Path.Combine(project, "bin", "Debug");
            Directory.CreateDirectory(output);
            await File.WriteAllTextAsync(Path.Combine(project, "Tests.fsproj"), "<Project/>", ct).ConfigureAwait(false);
            var missing = Path.Combine(root, "does-not-exist");

            var resolved = SnapshotLocator.ResolveSnapshotsDirectory(true, output, missing);

            await Assert.That(resolved).IsEqualTo(Path.GetFullPath(Path.Combine(project, "Snapshots")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A default-named baseline with a known project folder reports the project-side path, derived the same
    /// way as the build-output path (class, method and argument hash).
    /// </summary>
    [Test]
    public async Task Resolve_DefaultName_KnownProject_ReportsProjectBaseline(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var root = CreateTempDirectory();
        try
        {
            var resolved = SnapshotLocator.Resolve(null, null, Test(), false, root, root, true);

            var expectedFileName = Path.GetFileName(resolved.Paths.ExpectedFilePath);
            await Assert.That(resolved.ProjectBaselinePath)
                .IsEqualTo(Path.GetFullPath(Path.Combine(root, "Snapshots", expectedFileName)));
            await Assert.That(expectedFileName).IsEqualTo("OrderTests.IsShipped.expected.txt");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A <c>.WithName(...)</c> baseline with a known project folder reports the project-side path.</summary>
    [Test]
    public async Task Resolve_ExplicitName_KnownProject_ReportsProjectBaseline(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var root = CreateTempDirectory();
        try
        {
            var output = Path.Combine(root, "out");
            Directory.CreateDirectory(output);
            var project = Path.Combine(root, "proj");
            Directory.CreateDirectory(project);

            var resolved = SnapshotLocator.Resolve(null, "named", test: null, false, output, project, true);

            await Assert.That(resolved.ProjectBaselinePath)
                .IsEqualTo(Path.GetFullPath(Path.Combine(project, "Snapshots", "named.expected.txt")));
            await Assert.That(resolved.Paths.ExpectedFilePath)
                .IsEqualTo(Path.GetFullPath(Path.Combine(output, "Snapshots", "named.expected.txt")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>An explicit file path (<c>AtPath</c> / <c>MatchesSnapshotFile</c>) has no project baseline line.</summary>
    [Test]
    public async Task Resolve_ExplicitPath_KnownProject_HasNoProjectBaseline(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var root = CreateTempDirectory();
        try
        {
            var explicitPath = Path.Combine(root, "golden.expected.txt");

            var resolved = SnapshotLocator.Resolve(explicitPath, null, test: null, false, root, root, true);

            await Assert.That(resolved.ProjectBaselinePath).IsNull();
            await Assert.That(resolved.Paths.ExpectedFilePath).IsEqualTo(Path.GetFullPath(explicitPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>With an unknown (null) or non-existent project folder there is no project baseline line.</summary>
    [Test]
    [Arguments(null)]
    [Arguments("does-not-exist-project-dir")]
    public async Task Resolve_UnknownProject_HasNoProjectBaseline(string? projectDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var root = CreateTempDirectory();
        try
        {
            var project = projectDirectory is null ? null : Path.Combine(root, projectDirectory);

            var resolved = SnapshotLocator.Resolve(null, "named", test: null, false, root, project, true);

            await Assert.That(resolved.ProjectBaselinePath).IsNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Accept mode with a known project folder also names the copy in the test output directory, for a default name
    /// and a <c>.WithName(...)</c> one.</summary>
    [Test]
    [Arguments(null)]
    [Arguments("named")]
    public async Task Resolve_AcceptModeOn_KnownProject_ReportsOutputCopy(string? name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var root = CreateTempDirectory();
        try
        {
            var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;

            var resolved = SnapshotLocator.Resolve(null, name, Test(), true, output, project, true);

            await Assert.That(resolved.Paths.ExpectedFilePath).IsEqualTo(resolved.ProjectBaselinePath);
            await Assert.That(resolved.OutputCopy).IsEqualTo(SnapshotLocator.Resolve(null, name, Test(), false, output, project, true).Paths);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>No output copy outside accept mode, for an explicit path, when the build recorded no project folder, and when the
    /// project turned off that the build copies the baselines: a clean build then has no baseline either.</summary>
    [Test]
    [Arguments(false, false, true, true)]
    [Arguments(true, true, true, true)]
    [Arguments(true, false, false, true)]
    [Arguments(true, false, true, false)]
    public async Task Resolve_NothingToUpdate_HasNoOutputCopy(bool acceptMode, bool explicitPath, bool knownProject, bool buildCopies, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var root = CreateTempDirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "p.csproj"), "<Project />", ct);
            var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;

            var resolved = SnapshotLocator.Resolve(
                explicitPath ? Path.Combine(root, "golden.txt") : null, "named", test: null, acceptMode, output, knownProject ? root : null, buildCopies);

            await Assert.That(resolved.OutputCopy).IsNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The option of the build targets decides whether a build copies the baselines; without it none does.</summary>
    [Test]
    public async Task BuildCopiesBaselines_IsTheOptionOfTheTargets(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var before = SnapshotLocator.BuildCopiesBaselines();
        try
        {
            AppContext.SetSwitch(SnapshotLocator.CopiesBaselinesKey, true);
            var on = SnapshotLocator.BuildCopiesBaselines();
            AppContext.SetSwitch(SnapshotLocator.CopiesBaselinesKey, false);
            var off = SnapshotLocator.BuildCopiesBaselines();

            await Assert.That(on).IsTrue();
            await Assert.That(off).IsFalse();
        }
        finally
        {
            AppContext.SetSwitch(SnapshotLocator.CopiesBaselinesKey, before);
        }
    }

    /// <summary>Each kind of test gets a name of its own: the type arguments and the arguments of the class come before the
    /// method, those of the method after it. A method whose arguments show its type arguments is not named after those.</summary>
    [Test]
    [Arguments(false, false, false, false, "Page`1.Loads")]
    [Arguments(true, false, false, false, "Page`1.1A4C5B3F.Loads")]
    [Arguments(false, true, false, false, "Page`1.7902699B.Loads")]
    [Arguments(true, true, false, false, "Page`1.218E445D.Loads")]
    [Arguments(false, false, true, false, "Page`1.Loads.1A4C5B3F")]
    [Arguments(false, false, false, true, "Page`1.Loads.7902699B")]
    [Arguments(false, false, true, true, "Page`1.Loads.7902699B")]
    public async Task ResolveInThisProcess_Test_IsNamedAfterItsArguments(
        bool classType, bool classArgument, bool methodType, bool methodArgument, string expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var test = new RunningTest
        {
            FullClassName = "Shop.Tests.Page`1[[System.Int32, System.Private.CoreLib]]",
            ClassTypeArguments = classType ? [typeof(int)] : [],
            ClassArguments = classArgument ? [7] : [],
            MethodName = "Loads",
            MethodTypeArguments = methodType ? [typeof(int)] : [],
            MethodArguments = methodArgument ? [7] : [],
        };

        var paths = SnapshotLocator.ResolveInThisProcess(null, null, test, acceptModeOverride: false).Paths;

        await Assert.That(Path.GetFileName(paths.ExpectedFilePath)).IsEqualTo(expected + SnapshotFileResolver.ExpectedExtension);
    }

    /// <summary>Rows that have equal arguments and other type arguments have files of their own. When the arguments show the type
    /// arguments, the name has only the arguments: MSTest and xUnit.net give no more, and the same row has one name
    /// everywhere.</summary>
    [Test]
    [MethodDataSource(nameof(GenericRows))]
    public async Task ResolveInThisProcess_GenericMethod_HasTheTypeArgumentsThatTheArgumentsDoNotShow(GenericRow row, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var test = new RunningTest
        {
            FullClassName = "Shop.Tests.PageTests",
            MethodName = "Reads",
            MethodTypeArguments = row.TypeArguments,
            MethodArguments = row.Arguments,
        };

        var paths = SnapshotLocator.ResolveInThisProcess(null, null, test, acceptModeOverride: false).Paths;

        object?[] hashed = row.Shown ? row.Arguments : [.. row.TypeArguments, .. row.Arguments];
        await Assert.That(paths.ExpectedFilePath).IsEqualTo(
            SnapshotFileResolver.ResolveByTest(Path.GetDirectoryName(paths.ExpectedFilePath)!, "PageTests", "Reads", hashed).ExpectedFilePath);
    }

    /// <summary>Two rows with the same arguments and other type arguments have files of their own, unless each has an argument of
    /// its own types: then their names show no difference, as the README says.</summary>
    /// <param name="first">The type argument of the first row.</param>
    /// <param name="second">The type argument of the second row.</param>
    /// <param name="same">Whether the two rows share a file.</param>
    /// <param name="ct">The token of the test.</param>
    [Test]
    [Arguments(typeof(int), typeof(long), true)]
    [Arguments(typeof(long), typeof(short), false)]
    [Arguments(typeof(short), typeof(byte), false)]
    public async Task ResolveInThisProcess_RowsOfAGenericMethod_ShareAFileOnlyWhenTheirArgumentsShowTheTypes(Type first, Type second, bool same, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // NUnit converts a number to the type that TypeArgs gives.
        static object?[] ArgumentsFor(Type type) => type == typeof(int) ? [1, "x"] : [1L, "x"];
        static string FileFor(Type type) => SnapshotLocator.ResolveInThisProcess(
            null,
            null,
            new RunningTest { FullClassName = "Shop.Tests.PageTests", MethodName = "Reads", MethodTypeArguments = [type], MethodArguments = ArgumentsFor(type) },
            acceptModeOverride: false).Paths.ExpectedFilePath;

        await Assert.That(string.Equals(FileFor(first), FileFor(second), StringComparison.Ordinal)).IsEqualTo(same);
    }

    /// <summary>The rows of a generic test method.</summary>
    /// <returns>The rows.</returns>
    public static IEnumerable<Func<GenericRow>> GenericRows()
    {
        yield return static () => new GenericRow([typeof(int)], [7], Shown: true);
        yield return static () => new GenericRow([typeof(int)], [Numbers], Shown: true);
        yield return static () => new GenericRow([typeof(int)], [new List<int[]> { Numbers }], Shown: true);
        yield return static () => new GenericRow([typeof(int), typeof(string)], ["a", 7], Shown: true);
        yield return static () => new GenericRow([typeof(int)], ["json"], Shown: false);
        yield return static () => new GenericRow([typeof(int)], [null], Shown: false);
        yield return static () => new GenericRow([typeof(object)], ["a"], Shown: false);
        yield return static () => new GenericRow([typeof(int), typeof(string)], [7], Shown: false);
    }

    /// <summary>A row of a generic test method.</summary>
    /// <param name="TypeArguments">The type arguments.</param>
    /// <param name="Arguments">The arguments.</param>
    /// <param name="Shown">Whether the arguments show the type arguments.</param>
    internal sealed record GenericRow(Type[] TypeArguments, object?[] Arguments, bool Shown);

    /// <summary>Without a name, a path and a running test there is no file; the message says what to do.</summary>
    [Test]
    public async Task ResolveInThisProcess_NoTest_Throws(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var exception = await Assert.That(() => SnapshotLocator.ResolveInThisProcess(null, null, test: null)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).IsEqualTo(
            "MatchesSnapshot() without a name or a path is named after the running test, and no test is running here. Call it from " +
            "a test method, or pass a name with .WithName(\"...\") (or MatchesSnapshot(name)) or a file path with .AtPath(\"...\") " +
            "(or MatchesSnapshotFile(path)).");
    }

    /// <summary>A test with arguments that the framework does not give: every data row would get the same file. A name, which can
    /// differ per row, works.</summary>
    [Test]
    public async Task ResolveInThisProcess_UnknownArguments_NeedAName(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var test = new RunningTest { FullClassName = "Shop.Tests.OrderTests", MethodName = "IsShipped", MethodArguments = null };

        var exception = await Assert.That(() => SnapshotLocator.ResolveInThisProcess(null, null, test)).Throws<InvalidOperationException>();
        var named = SnapshotLocator.ResolveInThisProcess(null, "row-nl", test, acceptModeOverride: false).Paths;

        await Assert.That(exception!.Message).IsEqualTo(
            "MatchesSnapshot() without a name or a path tells the data rows of a test apart by their arguments, and the test " +
            "framework does not give those of OrderTests.IsShipped. Pass a name for each row with .WithName(\"...\") (or " +
            "MatchesSnapshot(name)).");
        await Assert.That(Path.GetFileName(named.ExpectedFilePath)).IsEqualTo("row-nl.expected.txt");
    }

    /// <summary>A relative path resolves against the project directory; a rooted path is used as it is.</summary>
    [Test]
    public async Task ResolveDocumentPath_RelativeAndRooted(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var project = Path.Combine(Path.GetTempPath(), "project", "tests");
        var rooted = Path.Combine(Path.GetTempPath(), "elsewhere", "doc.md");

        var relative = SnapshotLocator.ResolveDocumentPath(Path.Combine("..", "docs", "manual.md"), project);
        var asIs = SnapshotLocator.ResolveDocumentPath(rooted, projectDirectory: null);

        await Assert.That(relative).IsEqualTo(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "project", "docs", "manual.md")));
        await Assert.That(asIs).IsEqualTo(Path.GetFullPath(rooted));
        if (OperatingSystem.IsWindows())
        {
            // Rooted but not fully qualified: the project directory's drive, not the current directory's.
            // A drive that is not the working directory's, so that resolving against the working directory shows.
            var driveRooted = SnapshotLocator.ResolveDocumentPath(@"\docs\x.md", @"Y:\project\tests");
            await Assert.That(driveRooted).IsEqualTo(@"Y:\docs\x.md");
        }
    }

    /// <summary>A relative path cannot be resolved when the build did not record the project directory.</summary>
    [Test]
    public async Task ResolveDocumentPath_RelativeWithoutAProject_Throws(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var misuse = Assert.Throws<InvalidOperationException>(static () => SnapshotLocator.ResolveDocumentPath("docs/manual.md", projectDirectory: null));

        await Assert.That(misuse.Message).StartsWith(
            "MatchesDocumentBlock resolves the relative path 'docs/manual.md' against the test project's directory, which the package's build targets record");
        await Assert.That(misuse.Message).EndsWith("Pass an absolute path.");
    }

    /// <summary>The test that runs: <c>OrderTests.IsShipped</c>, without arguments.</summary>
    /// <returns>The test.</returns>
    private static RunningTest Test() => new() { FullClassName = "Shop.Tests.OrderTests", MethodName = "IsShipped" };

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "snapshot-impl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
