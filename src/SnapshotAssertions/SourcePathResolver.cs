using System.IO;
using System.Text.RegularExpressions;

namespace SnapshotAssertions;

/// <summary>
/// Finds the source file of an inline snapshot from the path the compiler recorded: the path itself when the file
/// exists, or, for a path that a build mapped to <c>/_/</c> (SourceLink with <c>ContinuousIntegrationBuild</c>, or
/// <c>PathMap</c>), the rest of the path under the nearest folder above the test binary that holds it.
/// </summary>
internal static partial class SourcePathResolver
{
    /// <summary>Resolves a recorded source path.</summary>
    /// <param name="recordedPath">The path as <c>[CallerFilePath]</c> recorded it.</param>
    /// <param name="baseDirectory">The folder to search up from for a mapped path, normally the test binary's.</param>
    /// <returns>The full path of the file, or <see langword="null"/> when it is not found.</returns>
    internal static string? Resolve(string recordedPath, string baseDirectory)
    {
        if (File.Exists(recordedPath))
            return Path.GetFullPath(recordedPath);

        var root = MappedRootRegex().Match(recordedPath);
        if (!root.Success)
            return null;

        var rest = recordedPath[root.Length..];
        for (var folder = new DirectoryInfo(baseDirectory); folder is not null; folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, rest);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    /// <summary>A mapped root: <c>/_/</c>, <c>/_1/</c>, <c>/_2/</c> and so on, as a path map writes them.</summary>
    /// <returns>The expression.</returns>
    [GeneratedRegex(@"^/_[0-9]*/", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex MappedRootRegex();
}
