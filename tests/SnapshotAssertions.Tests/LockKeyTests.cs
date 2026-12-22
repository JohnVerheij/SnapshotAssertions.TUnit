using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins <see cref="ExclusiveFileGate.LockKey"/>: one file reached through a linked folder (a symbolic link on Linux and
/// macOS, a junction on Windows) and through its own folder has one key, so one lock file and one journal; a folder that
/// does not exist keeps its path.
/// </summary>
[Timeout(15_000)]
internal sealed class LockKeyTests
{
    /// <summary>A file in a linked folder has the key of the file in the folder the link points to, and so the same lock
    /// file; the key of a file in the folder itself is its full path as the system resolves it.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task LockKey_LinkedFolder_SameKey(CancellationToken ct)
    {
        var root = CreateFolder();
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(root, "checkout")).FullName;
            var link = Path.Combine(root, "linked");
            await LinkFolderAsync(link, target, ct);

            var throughLink = ExclusiveFileGate.LockKey(Path.Combine(link, "Tests.cs"));
            var direct = ExclusiveFileGate.LockKey(Path.Combine(target, "Tests.cs"));

            await Assert.That(throughLink).IsEqualTo(direct);
            await Assert.That(ExclusiveFileGate.LockFilePath("locks", throughLink)).IsEqualTo(ExclusiveFileGate.LockFilePath("locks", direct));
            await Assert.That(await DocumentBlockEvaluator.LockFilePathAsync(Path.Combine(link, "README.md"), ct))
                .IsEqualTo(await DocumentBlockEvaluator.LockFilePathAsync(Path.Combine(target, "README.md"), ct));
            await Assert.That(Path.GetFileName(direct)).IsEqualTo("Tests.cs");
            await Assert.That(Path.GetFileName(Path.GetDirectoryName(direct))).IsEqualTo("checkout");
        }
        finally
        {
            // The link alone: deleting it with what it points to would empty the folder first.
            if (Directory.Exists(Path.Combine(root, "linked")))
                Directory.Delete(Path.Combine(root, "linked"));
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A linked folder that leads elsewhere by the time an evaluation has the lock: the document the lock is for is
    /// written, and the one the link leads to now is left alone. The result names the document as it was given.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_LinkRedirectedMeanwhile_WritesTheLockedFile(CancellationToken ct)
    {
        const string Before = "<!-- a -->\nold\n<!-- /a -->\n";
        var root = CreateFolder();
        var link = Path.Combine(root, "linked");
        try
        {
            var locked = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "checkout")).FullName, "README.md");
            var other = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "other")).FullName, "README.md");
            await File.WriteAllTextAsync(locked, Before, ct);
            await File.WriteAllTextAsync(other, Before, ct);
            await LinkFolderAsync(link, Path.GetDirectoryName(locked)!, ct);
            var path = Path.Combine(link, "README.md");
            using var hold = new SemaphoreSlim(0);
            var holder = ExclusiveFileGate.RunAsync(locked, async _ => { await hold.WaitAsync(ct); return 0; }, ct);
            var accept = DocumentBlockEvaluator.EvaluateAsync("new", path, "<!-- a -->", "<!-- /a -->", acceptMode: true, ct);

            Directory.Delete(link);
            await LinkFolderAsync(link, Path.GetDirectoryName(other)!, ct);
            hold.Release();
            await holder;
            var result = await accept;

            await Assert.That(result.Outcome).IsEqualTo(DocumentBlockOutcome.Accepted);
            await Assert.That(result.DocumentPath).IsEqualTo(path);
            await Assert.That(await File.ReadAllTextAsync(locked, ct)).IsEqualTo("<!-- a -->\nnew\n<!-- /a -->\n");
            await Assert.That(await File.ReadAllTextAsync(other, ct)).IsEqualTo(Before);
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A file whose folder does not exist keeps its path as the key, with the part that exists resolved on Linux
    /// and macOS; a path without a folder is its own key.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task LockKey_MissingFolder_KeepsItsPath(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var root = CreateFolder();
        try
        {
            var missing = Path.Combine(root, "absent", "deeper", "Tests.cs");
            var expected = OperatingSystem.IsWindows() ? missing : Path.Join(ExclusiveFileGate.PhysicalPath(root), "absent", "deeper", "Tests.cs");

            await Assert.That(ExclusiveFileGate.LockKey(missing)).IsEqualTo(expected);
            await Assert.That(ExclusiveFileGate.LockKey("Tests.cs")).IsEqualTo("Tests.cs");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The final path of a folder on Windows loses its <c>\\?\</c> prefix, also for a share.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task WindowsFinalPath_WithoutPrefix(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Final paths of Windows.");
            return;
        }

        ct.ThrowIfCancellationRequested();
        var plain = Path.Combine(Path.GetTempPath(), "work");
        await Assert.That(WindowsFinalPath.WithoutPrefix(@"\\?\" + plain)).IsEqualTo(plain);
        await Assert.That(WindowsFinalPath.WithoutPrefix(@"\\?\UNC\server\share\repo")).IsEqualTo(@"\\server\share\repo");
        await Assert.That(WindowsFinalPath.WithoutPrefix(plain)).IsEqualTo(plain);
        await Assert.That(WindowsFinalPath.WithoutPrefix(@"\\?\ContainerMappedDirectories\0A1B")).IsNull();
        await Assert.That(WindowsFinalPath.Of(Path.Combine(Path.GetTempPath(), "absent-" + Guid.NewGuid().ToString("N")))).IsNull();
        await Assert.That(WindowsFinalPath.Of(Path.GetTempPath().TrimEnd('\\'))).IsEqualTo(WindowsFinalPath.Of(Path.GetTempPath()));
        await Assert.That(WindowsFinalPath.Read(WindowsNativeMethods.InvalidHandle)).IsNull();
        await Assert.That(WindowsFinalPath.ExtendedPath(plain)).IsEqualTo(@"\\?\" + plain);
        await Assert.That(WindowsFinalPath.ExtendedPath(@"\\server\share\repo")).IsEqualTo(@"\\?\UNC\server\share\repo");
        await Assert.That(WindowsFinalPath.ExtendedPath(@"\\?\" + plain)).IsEqualTo(@"\\?\" + plain);
    }

    /// <summary>A folder whose path is longer than 260 characters still has a final path on Windows, so that a file deep
    /// under a junction has the key of the file reached directly.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task LockKey_LongFolderPath(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("The path limit of Windows.");
            return;
        }

        var root = CreateFolder();
        try
        {
            var checkout = Directory.CreateDirectory(Path.Combine(root, "checkout")).FullName;
            var link = Path.Combine(root, "linked");
            await LinkFolderAsync(link, checkout, ct);
            var deep = "";
            for (var level = 0; level < 10; level++)
                deep = Path.Combine(deep, "level-" + level.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + new string('x', 30));
            var target = Directory.CreateDirectory(Path.Combine(checkout, deep)).FullName;
            await Assert.That(target.Length).IsGreaterThan(300);

            await Assert.That(WindowsFinalPath.Of(target)).IsNotNull();
            await Assert.That(ExclusiveFileGate.LockKey(Path.Combine(link, deep, "Tests.cs"))).IsEqualTo(ExclusiveFileGate.LockKey(Path.Combine(target, "Tests.cs")));
        }
        finally
        {
            if (Directory.Exists(Path.Combine(root, "linked")))
                Directory.Delete(Path.Combine(root, "linked"));
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Links a folder: a junction on Windows (no administrator rights needed), a symbolic link elsewhere.</summary>
    /// <param name="link">The link.</param>
    /// <param name="target">The folder it points to.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>A task that completes when the link is made.</returns>
    internal static async Task LinkFolderAsync(string link, string target, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target })
            start.ArgumentList.Add(argument);
        using var mklink = Process.Start(start) ?? throw new InvalidOperationException("mklink did not start.");
        await mklink.WaitForExitAsync(ct);
        if (mklink.ExitCode is not 0)
            throw new InvalidOperationException($"mklink failed with exit code {mklink.ExitCode}.");
    }

    /// <summary>Creates a folder for one test in the temporary folder.</summary>
    /// <returns>Its path.</returns>
    private static string CreateFolder()
        => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "lock-key-" + Guid.NewGuid().ToString("N"))).FullName;
}
