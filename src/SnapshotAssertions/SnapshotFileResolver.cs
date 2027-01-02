using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SnapshotAssertions;

/// <summary>
/// Path resolution for snapshot files. Computes the expected file path given a directory and
/// either an explicit name or a (test class, test method) pair, plus the matching
/// sibling path of the actual file (<c>.actual.txt</c>; <see cref="ResolveByFile(string)"/> names it for a custom path).
/// </summary>
/// <remarks>
/// All paths returned are absolute. Only <see cref="TryResolveSourceSnapshotsDirectory"/> reads the filesystem
/// (it looks for a project file); the caller is responsible for ensuring the directory exists when writing the
/// actual file.
/// </remarks>
public static class SnapshotFileResolver
{
    /// <summary>The file extension used for committed expected baselines.</summary>
    public const string ExpectedExtension = ".expected.txt";

    /// <summary>The file extension used for transient actual content written on mismatch or
    /// no-baseline.</summary>
    public const string ActualExtension = ".actual.txt";

    /// <summary>The default subdirectory, relative to the test binary's directory, where baselines are read
    /// from and actual files are written. The accept mode of the assertions writes baselines to the source-tree folder
    /// of the same name instead (<see cref="TryResolveSourceSnapshotsDirectory"/>).</summary>
    public const string DefaultSnapshotsFolder = "Snapshots";

    /// <summary>
    /// Resolves the expected and actual file paths for a snapshot identified by an explicit
    /// name, located under <paramref name="snapshotsDirectory"/>.
    /// </summary>
    /// <param name="snapshotsDirectory">The absolute path to the directory containing snapshot
    /// files.</param>
    /// <param name="snapshotName">The base name (without extension). Must be a valid file-name
    /// component on the host platform; path separators are rejected.</param>
    /// <returns>The expected and actual paths.</returns>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="snapshotsDirectory"/> is empty or whitespace, or
    /// <paramref name="snapshotName"/> is empty / whitespace or contains a path separator or a character that is
    /// not valid in a file name.
    /// </exception>
    public static SnapshotPaths ResolveByName(string snapshotsDirectory, string snapshotName)
    {
        ArgumentNullException.ThrowIfNull(snapshotsDirectory);
        ArgumentNullException.ThrowIfNull(snapshotName);

        // Reject empty/whitespace directory explicitly. Without this, Path.Combine("", name)
        // returns just `name`, and Path.GetFullPath then resolves it against the process
        // working directory: which is almost never what the caller intended and produces
        // mysterious file-not-found behavior far from the call site.
        if (string.IsNullOrWhiteSpace(snapshotsDirectory))
            throw new ArgumentException("Snapshots directory must be non-empty.", nameof(snapshotsDirectory));

        if (string.IsNullOrWhiteSpace(snapshotName))
            throw new ArgumentException("Snapshot name must be non-empty.", nameof(snapshotName));

        if (snapshotName.IndexOfAny(['/', '\\']) >= 0
            || snapshotName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException(
                "Snapshot name must not contain path separators or invalid file-name characters.",
                nameof(snapshotName));
        }

        var expected = Path.GetFullPath(Path.Combine(snapshotsDirectory, snapshotName + ExpectedExtension));
        var actual = Path.GetFullPath(Path.Combine(snapshotsDirectory, snapshotName + ActualExtension));
        return new SnapshotPaths(expected, actual);
    }

    /// <summary>
    /// Resolves the expected and actual file paths for a snapshot identified by a (test class,
    /// test method) pair, optionally augmented with a hash of the test method's arguments
    /// for parameterized tests. The base name is constructed as
    /// <c>{testClassName}.{testMethodName}</c> when <paramref name="testMethodArguments"/> is
    /// <see langword="null"/> or empty, or <c>{testClassName}.{testMethodName}.{argsHash}</c>
    /// otherwise. Behaves exactly as it did before 0.9.0 and ignores class-level arguments.
    /// </summary>
    /// <param name="snapshotsDirectory">The absolute path to the directory containing snapshot
    /// files.</param>
    /// <param name="testClassName">The simple test class name (no namespace).</param>
    /// <param name="testMethodName">The test method name.</param>
    /// <param name="testMethodArguments">The arguments passed to the parameterized test
    /// invocation, or <see langword="null"/> for non-parameterized tests. Each argument is
    /// stringified, the results joined with <c>"|"</c>, and hashed with SHA-256; the first 8 hex
    /// characters of the hash are appended to the base name. Stringification routes by type so the
    /// key stays stable and culture-independent: a <see langword="string"/> is taken verbatim, an
    /// <see cref="IFormattable"/> (numbers, <see cref="DateTime"/>, <see cref="TimeSpan"/>, etc.) is
    /// formatted with <see cref="CultureInfo.InvariantCulture"/>, an <see cref="IEnumerable"/> is
    /// expanded element-by-element as <c>[item1,item2,...]</c> (recursively, so nested collections
    /// expand too), and any other type falls back to
    /// <see cref="Convert.ToString(object?, IFormatProvider?)"/>. The hash is stable across runs and
    /// machines for the same argument values, so parameterized variants with different argument texts get
    /// distinct snapshot files; changing a collection argument's elements changes the hash, and therefore the
    /// snapshot file.</param>
    /// <returns>The expected and actual paths.</returns>
    /// <remarks>
    /// This overload hashes only the method arguments; to include class-level (constructor) arguments, use the
    /// overload that takes <c>testClassArguments</c>, which <c>MatchesSnapshot()</c> uses.
    /// The argument texts are joined without escaping, so two rows whose texts are equal share one name, for
    /// example <see langword="null"/> and the string <c>"null"</c>, or the rows <c>("a|b", "c")</c> and
    /// <c>("a", "b|c")</c>; resolve such rows with <see cref="ResolveByName"/> and a name of your own.
    /// </remarks>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="snapshotsDirectory"/> is empty or whitespace, or <paramref name="testClassName"/> or
    /// <paramref name="testMethodName"/> is empty or contains invalid file-name characters.
    /// </exception>
    public static SnapshotPaths ResolveByTest(
        string snapshotsDirectory,
        string testClassName,
        string testMethodName,
        IReadOnlyList<object?>? testMethodArguments = null)
        => ResolveByTest(snapshotsDirectory, testClassName, testClassArguments: null, testMethodName, testMethodArguments);

    /// <summary>
    /// Resolves the expected and actual file paths for a snapshot identified by a (test class,
    /// test method) pair, augmented with a hash of the value-like class-level (constructor) arguments and a hash
    /// of the test method's arguments. The base name is <c>{testClassName}.{classArgsHash}.{testMethodName}</c>
    /// when at least one class argument is value-like, otherwise <c>{testClassName}.{testMethodName}</c>; in both
    /// cases <c>.{methodArgsHash}</c> is appended when <paramref name="testMethodArguments"/> is not empty. With no
    /// value-like class argument the name equals the name the four-parameter overload returns.
    /// </summary>
    /// <param name="snapshotsDirectory">The absolute path to the directory containing snapshot
    /// files.</param>
    /// <param name="testClassName">The simple test class name (no namespace).</param>
    /// <param name="testClassArguments">The arguments passed to the test class constructor (for example by a
    /// class-level <c>[Arguments]</c>), or <see langword="null"/>. Only value-like arguments are hashed: a
    /// <see langword="string"/>, a <see langword="bool"/>, a <see langword="char"/>, a <see cref="Type"/> (by its
    /// string form, the full type name), an <see cref="IFormattable"/> (all numeric types, enums,
    /// <see cref="Guid"/>, <see cref="DateTime"/>, etc.), <see langword="null"/>, and an array or other collection
    /// that implements the non-generic <see cref="ICollection"/> (such as a <see cref="List{T}"/>) whose elements are
    /// all value-like, recursively. Every other argument, such as a fixture object injected by
    /// <c>[ClassDataSource]</c>, a sequence that only implements <see cref="IEnumerable"/>, or a
    /// <see cref="HashSet{T}"/> (it implements only the generic <see cref="ICollection{T}"/>), is skipped without
    /// being enumerated, because its <c>ToString</c> is not a stable key. A collection that contains one
    /// non-value-like element, such as a dictionary with entries, is skipped as a whole, so the result never
    /// depends on how much of a collection happens to be hashable. The hashed arguments are stringified like method
    /// arguments (see <paramref name="testMethodArguments"/>), joined with <c>"|"</c>, hashed with SHA-256, and
    /// the first 8 hex characters are used.</param>
    /// <param name="testMethodName">The test method name.</param>
    /// <param name="testMethodArguments">The arguments passed to the parameterized test
    /// invocation, or <see langword="null"/> for non-parameterized tests. Each argument is
    /// stringified, the results joined with <c>"|"</c>, and hashed with SHA-256; the first 8 hex
    /// characters of the hash are appended to the base name. Stringification routes by type so the
    /// key stays stable and culture-independent: a <see langword="string"/> is taken verbatim, an
    /// <see cref="IFormattable"/> is formatted with <see cref="CultureInfo.InvariantCulture"/>, an
    /// <see cref="IEnumerable"/> is expanded element-by-element as <c>[item1,item2,...]</c> (recursively), and
    /// any other type falls back to <see cref="Convert.ToString(object?, IFormatProvider?)"/>.</param>
    /// <returns>The expected and actual paths.</returns>
    /// <remarks>
    /// The argument texts are joined without escaping, so two rows whose texts are equal share one name, for
    /// example <see langword="null"/> and the string <c>"null"</c>, or the rows <c>("a|b", "c")</c> and
    /// <c>("a", "b|c")</c>; resolve such rows with <see cref="ResolveByName"/> and a name of your own.
    /// </remarks>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="snapshotsDirectory"/> is empty or whitespace, or <paramref name="testClassName"/> or
    /// <paramref name="testMethodName"/> is empty or contains invalid file-name characters.
    /// </exception>
    public static SnapshotPaths ResolveByTest(
        string snapshotsDirectory,
        string testClassName,
        IReadOnlyList<object?>? testClassArguments,
        string testMethodName,
        IReadOnlyList<object?>? testMethodArguments)
    {
        ArgumentNullException.ThrowIfNull(testClassName);
        ArgumentNullException.ThrowIfNull(testMethodName);

        if (string.IsNullOrWhiteSpace(testClassName))
            throw new ArgumentException("Test class name must be non-empty.", nameof(testClassName));
        if (string.IsNullOrWhiteSpace(testMethodName))
            throw new ArgumentException("Test method name must be non-empty.", nameof(testMethodName));

        var name = testClassName;

        var valueLikeClassArguments = SelectValueLike(testClassArguments);
        if (valueLikeClassArguments.Count > 0)
            name = string.Format(CultureInfo.InvariantCulture, "{0}.{1}", name, HashArguments(valueLikeClassArguments));

        name = string.Format(CultureInfo.InvariantCulture, "{0}.{1}", name, testMethodName);

        if (testMethodArguments is { Count: > 0 })
            name = string.Format(CultureInfo.InvariantCulture, "{0}.{1}", name, HashArguments(testMethodArguments));

        return ResolveByName(snapshotsDirectory, name);
    }

    /// <summary>Returns the value-like arguments of <paramref name="arguments"/>, in order.</summary>
    /// <param name="arguments">The class arguments, or <see langword="null"/>.</param>
    /// <returns>The arguments for which <see cref="IsValueLike"/> holds; empty when there are none.</returns>
    private static List<object?> SelectValueLike(IReadOnlyList<object?>? arguments)
    {
        var result = new List<object?>();
        if (arguments is null)
            return result;

        for (var i = 0; i < arguments.Count; i++)
        {
            if (IsValueLike(arguments[i]))
                result.Add(arguments[i]);
        }

        return result;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="arg"/> has a stable, value-based string form:
    /// <see langword="null"/>, a <see langword="string"/>, a <see langword="bool"/>, a <see langword="char"/>, a
    /// <see cref="Type"/>, an <see cref="IFormattable"/>, or an array or other collection that implements the
    /// non-generic <see cref="ICollection"/> whose elements are all value-like: every kind of value an attribute
    /// argument can hold. Uses type tests and, for a collection, one pass over its elements (no reflection); a
    /// sequence that only implements <see cref="IEnumerable"/> is not enumerated.
    /// </summary>
    /// <param name="arg">The argument to test.</param>
    /// <returns><see langword="true"/> if the argument may be hashed.</returns>
    private static bool IsValueLike(object? arg)
        => IsScalar(arg) || (arg is ICollection collection && AllValueLike(collection));

    /// <summary>Whether <paramref name="arg"/> is a single value with a stable string form: <see langword="null"/>, a
    /// <see langword="string"/>, a <see langword="bool"/>, a <see langword="char"/>, a <see cref="Type"/> or an
    /// <see cref="IFormattable"/>.</summary>
    /// <param name="arg">The argument to test.</param>
    /// <returns><see langword="true"/> for a scalar value.</returns>
    private static bool IsScalar(object? arg)
        => arg is null or string or bool or char or Type or IFormattable;

    /// <summary>Whether every element of <paramref name="collection"/> is value-like, recursively.</summary>
    /// <param name="collection">The collection to enumerate once.</param>
    /// <returns><see langword="true"/> when no element is rejected.</returns>
    private static bool AllValueLike(ICollection collection)
    {
        foreach (var item in collection)
        {
            if (!IsValueLike(item))
                return false;
        }

        return true;
    }

    private static string HashArguments(IReadOnlyList<object?> args)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < args.Count; i++)
        {
            if (i > 0)
                sb.Append('|');
            sb.Append(StringifyArg(args[i]));
        }

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        var hash = SHA256.HashData(bytes);
        // First 4 bytes = 8 hex characters. SHA-256 first-bytes is well-distributed and the
        // 32-bit-equivalent space (~4 billion) is more than enough for typical parameterized
        // test argument sets.
        return Convert.ToHexString(hash, 0, 4);
    }

    private static string StringifyArg(object? arg)
    {
        if (arg is null)
            return "null";

        // A string is enumerable but must stringify verbatim, not as a bracketed char list.
        if (arg is string text)
            return text;

        // Format with InvariantCulture for IFormattable types (DateTime, decimal, double,
        // numeric types, TimeSpan, etc.). Without this, the same arguments produce different
        // hashes on machines with different current cultures (e.g., decimal "1.5" on en-US
        // vs "1,5" on nl-NL), breaking baseline portability across developer machines and CI.
        if (arg is IFormattable formattable)
            return formattable.ToString(format: null, formatProvider: CultureInfo.InvariantCulture);

        // Expand a collection element-by-element. An array or list has no value-based ToString
        // (it returns the type name, e.g. "System.Int32[]"), so without this every collection
        // argument of a given type hashes identically and distinct parameterized variants collide
        // onto one snapshot file. Bracketing makes the expansion unambiguous and recursing handles
        // nested collections.
        if (arg is IEnumerable enumerable)
            return StringifyEnumerable(enumerable);

        // Fall back to the type's own ToString for non-IFormattable, non-enumerable references. The
        // hash contract documents that callers using custom types are responsible for providing a
        // stable ToString, so calling object.ToString here is intentional (not a culture-leak risk).
        // Meziantou MA0107 warns generically against object.ToString; this is the one case in the
        // resolver where it is the correct call.
        return Convert.ToString(arg, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static string StringifyEnumerable(IEnumerable enumerable)
    {
        var sb = new StringBuilder();
        sb.Append('[');
        var first = true;
        foreach (var item in enumerable)
        {
            if (!first)
                sb.Append(',');
            sb.Append(StringifyArg(item));
            first = false;
        }

        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>
    /// Resolves the expected and actual file paths from an explicit absolute or relative file
    /// path to the expected file. The path is normalized to absolute form against the current
    /// working directory if relative.
    /// </summary>
    /// <param name="expectedFilePath">The path to the expected file (absolute or relative).</param>
    /// <returns>The expected and actual paths. The actual path is the expected path with the
    /// <see cref="ExpectedExtension"/> suffix (matched case-sensitively) replaced by <see cref="ActualExtension"/>; if
    /// the path does not end in the expected extension, <c>.actual</c> is inserted before its
    /// final extension (<c>payload.json</c> becomes <c>payload.actual.json</c>), or appended when
    /// it has none (<c>payload</c> becomes <c>payload.actual</c>).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="expectedFilePath"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="expectedFilePath"/> is empty or contains a null
    /// character.</exception>
    public static SnapshotPaths ResolveByFile(string expectedFilePath)
    {
        ArgumentNullException.ThrowIfNull(expectedFilePath);

        var absoluteExpected = Path.GetFullPath(expectedFilePath);

        string actual;
        if (absoluteExpected.EndsWith(ExpectedExtension, StringComparison.Ordinal))
        {
            var stem = absoluteExpected[..^ExpectedExtension.Length];
            actual = stem + ActualExtension;
        }
        else
        {
            // Caller used an unconventional expected-file extension (e.g., ".verified.txt"
            // legacy from a prior tool, or ".json" for JSON-flavoured snapshots). Sibling the
            // actual file by inserting ".actual" before the extension, mirroring the expected
            // file's shape.
            var dir = Path.GetDirectoryName(absoluteExpected) ?? string.Empty;
            var name = Path.GetFileNameWithoutExtension(absoluteExpected);
            var ext = Path.GetExtension(absoluteExpected);
            actual = Path.Combine(dir, name + ".actual" + ext);
        }

        return new SnapshotPaths(absoluteExpected, actual);
    }

    /// <summary>
    /// Returns the default snapshots directory, derived as
    /// <c>{baseDirectory}/{DefaultSnapshotsFolder}</c>.
    /// </summary>
    /// <param name="baseDirectory">The directory the snapshots folder lives under (typically
    /// the test binary's <c>AppContext.BaseDirectory</c>).</param>
    /// <returns>The absolute path to the default snapshots directory.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="baseDirectory"/> is <see langword="null"/>.</exception>
    public static string GetDefaultSnapshotsDirectory(string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        return Path.GetFullPath(Path.Combine(baseDirectory, DefaultSnapshotsFolder));
    }

    /// <summary>
    /// Resolves the <em>source-tree</em> snapshots directory: the committable
    /// <c>Snapshots/</c> folder that lives next to the test project file, rather than the
    /// runtime copy under <c>bin/</c>. Used by the accept mode of the assertions so that an accepted baseline is
    /// written where it is committed and read from, not into the build output where it is
    /// discarded on the next clean.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The read path resolves baselines from <c>{AppContext.BaseDirectory}/Snapshots</c>: the
    /// build copies <c>Snapshots/**/*.expected.txt</c> from the project directory into
    /// <c>bin/</c> via the package's include glob. The accept write target is resolved by
    /// walking up from <paramref name="startDirectory"/> (typically
    /// <see cref="AppContext.BaseDirectory"/>) to the nearest ancestor that contains a
    /// <c>*.csproj</c>, <c>*.fsproj</c> or <c>*.vbproj</c> file, then appending
    /// <see cref="DefaultSnapshotsFolder"/>. With the default output
    /// layout (<c>bin/</c> under the project), that ancestor is the test project, the directory the build's
    /// include glob is relative to, so the accept write lands in the exact folder the next build copies back
    /// into <c>bin/</c>. An output directory outside the project folder (for example
    /// <c>UseArtifactsOutput</c>) finds no project or an unrelated one higher up; the assertions therefore
    /// prefer the project directory that the package's build targets record and use this walk only as the fallback.
    /// </para>
    /// <para>
    /// When no ancestor project file can be found (for example, a single-file publish where the
    /// source tree is not present), the method returns <see langword="null"/>: the assertions fall
    /// back to the <c>Snapshots/</c> folder in <see cref="AppContext.BaseDirectory"/> so accept-mode still produces
    /// a file, even if it is not in the source tree.
    /// </para>
    /// </remarks>
    /// <param name="startDirectory">The directory to start the upward search from (typically
    /// the test binary's <c>AppContext.BaseDirectory</c>).</param>
    /// <returns>The absolute path to the source-tree snapshots directory, or
    /// <see langword="null"/> if no ancestor project directory could be located.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startDirectory"/> is <see langword="null"/>.</exception>
    public static string? TryResolveSourceSnapshotsDirectory(string startDirectory)
    {
        ArgumentNullException.ThrowIfNull(startDirectory);

        var projectDirectory = FindAncestorProjectDirectory(startDirectory);
        return projectDirectory is null
            ? null
            : Path.GetFullPath(Path.Combine(projectDirectory, DefaultSnapshotsFolder));
    }

    /// <summary>
    /// Walks up from <paramref name="startDirectory"/> and returns the first ancestor directory
    /// (inclusive) that contains at least one <c>*.csproj</c>, <c>*.fsproj</c> or <c>*.vbproj</c> file, or <see langword="null"/>
    /// if the filesystem root is reached without finding one.
    /// </summary>
    /// <param name="startDirectory">The directory to begin the search from.</param>
    /// <returns>The nearest ancestor project directory, or <see langword="null"/>.</returns>
    private static string? FindAncestorProjectDirectory(string startDirectory)
    {
        var current = new DirectoryInfo(Path.GetFullPath(startDirectory));
        while (current is not null)
        {
            if (ContainsProjectFile(current))
                return current.FullName;

            current = current.Parent;
        }

        return null;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="directory"/> directly contains a C#, F# or
    /// Visual Basic project file.
    /// </summary>
    /// <param name="directory">The directory to inspect (top level only).</param>
    /// <returns><see langword="true"/> if a <c>*.csproj</c>, <c>*.fsproj</c> or <c>*.vbproj</c> file exists.</returns>
    private static bool ContainsProjectFile(DirectoryInfo directory)
    {
        foreach (var pattern in ProjectFilePatterns)
        {
            // EnumerateFiles is lazy: it stops at the first match instead of materializing the listing.
            using var matches = directory.EnumerateFiles(pattern, SearchOption.TopDirectoryOnly).GetEnumerator();
            if (matches.MoveNext())
                return true;
        }

        return false;
    }

    /// <summary>The project-file patterns that mark a project directory.</summary>
    private static readonly string[] ProjectFilePatterns = ["*.csproj", "*.fsproj", "*.vbproj"];
}
