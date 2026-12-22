using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins <see cref="AtomicFile"/>: a replaced file keeps who can read it (its mode on Linux and macOS, its own access
/// rules on Windows), the temporary file is created private on Linux and macOS, a new file gets the defaults of a new
/// file, a replacement in another group gives no one access that the replaced file did not, and a failed replacement
/// leaves nothing behind.
/// </summary>
[Timeout(15_000)]
internal sealed class AtomicFileTests
{
    /// <summary>Every mode, against its meaning digit by digit: in another group, the group and other users both get
    /// what the old group and other users had in common; the owner keeps its permissions.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task NarrowedMode_EveryMode(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        for (var mode = 0; mode < 512; mode++)
        {
            var shared = (mode >> 3) & mode & 7;
            var expected = (mode & 0b111_000_000) | (shared << 3) | shared;
            await Assert.That(AtomicFile.NarrowedMode((UnixFileMode)mode)).IsEqualTo((UnixFileMode)expected);
        }
    }

    /// <summary>A replaced file keeps its mode, without the set-user-ID, set-group-ID and sticky bits, and has the new
    /// bytes; nothing else is left in the folder.</summary>
    /// <param name="mode">The replaced file's mode, in octal.</param>
    /// <param name="expected">The new file's mode, in octal.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("600", "600")]
    [Arguments("640", "640")]
    [Arguments("644", "644")]
    [Arguments("664", "664")]
    [Arguments("400", "400")]
    [Arguments("755", "755")]
    [Arguments("4755", "755")]
    [Arguments("2750", "750")]
    public async Task Write_KeepsTheMode(string mode, string expected, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            File.SetUnixFileMode(path, Octal(mode));

            await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);

            await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(Octal(expected));
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file that does not exist yet gets the mode of any new file of the process.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_NewFile_GetsTheDefaultMode(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var control = Path.Combine(folder, "control.txt");
            await File.WriteAllTextAsync(control, "control", ct);
            var path = Path.Combine(folder, "new.txt");

            await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);

            await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(File.GetUnixFileMode(control));
            await Assert.That(AtomicFile.ModeOf(Path.Combine(folder, "absent.txt"))).IsNull();
            await Assert.That(AtomicFile.ModeOf(Path.Combine(folder, "absent", "file.txt"))).IsNull();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A replacement in a group other than the replaced file's: a mode whose group and other users differ is
    /// narrowed, one whose group and other users have the same permissions is kept. The replaced file is given to another
    /// group of the user (any group for the root user); a user in one group only cannot.</summary>
    /// <param name="mode">The replaced file's mode, in octal.</param>
    /// <param name="expected">The new file's mode, in octal.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("640", "600")]
    [Arguments("664", "644")]
    [Arguments("644", "644")]
    public async Task Write_AnotherGroup(string mode, string expected, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            File.SetUnixFileMode(path, Octal(mode));
            var current = (await ExclusiveFileGate.ReadEntriesAsync([path], ct))[0].Gid;
            if (await OtherGroupAsync(current, ct) is not { } other)
            {
                Skip.Test("A user in one group only.");
                return;
            }

            await ChangeGroupAsync(path, other, ct);

            await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);

            await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(Octal(expected));
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows a replaced file keeps its own access rules: a private, protected list, and a list that adds a
    /// rule to the folder's inherited ones; a new file gets the folder's, as any new file.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_KeepsTheAccessRules(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var owner = new FileSecurity();
            owner.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            owner.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
            var guests = new FileSecurity();
            guests.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null), FileSystemRights.Read, AccessControlType.Deny));

            foreach (var security in new[] { owner, guests })
            {
                var path = Path.Combine(folder, "Tests.cs");
                await File.WriteAllTextAsync(path, "old", ct);
                new FileInfo(path).SetAccessControl(security);
                var before = Access(path);

                await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);

                await Assert.That(Access(path)).IsEqualTo(before);
                await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
                File.Delete(path);
            }

            var control = Path.Combine(folder, "control.txt");
            await File.WriteAllTextAsync(control, "control", ct);
            var created = Path.Combine(folder, "new.txt");
            await AtomicFile.WriteAsync(created, "new"u8.ToArray(), ct);
            await Assert.That(Access(created)).IsEqualTo(Access(control));
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([control, created]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows, a file whose access rules cannot be read gets a replacement that only its user can open; a
    /// file that does not exist, one with only the folder's rules and one on a file system without rules (where the read
    /// fails with an <see cref="InvalidOperationException"/> or a <see cref="NotSupportedException"/>) get the folder's
    /// rules.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task AccessOf_UnreadableOrMissing(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            using var identity = WindowsIdentity.GetCurrent();

            var access = AtomicFile.AccessOf(path, static _ => throw new UnauthorizedAccessException("denied"));

            await Assert.That(access).IsNotNull();
            await Assert.That(access!.AreAccessRulesProtected).IsTrue();
            var rule = access.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Single();
            await Assert.That(rule.IdentityReference).IsEqualTo(identity.User!);
            await Assert.That(rule.FileSystemRights).IsEqualTo(FileSystemRights.FullControl);
            await Assert.That(rule.AccessControlType).IsEqualTo(AccessControlType.Allow);
            await Assert.That(AtomicFile.AccessOf(Path.Combine(folder, "absent.cs"), static _ => throw new InvalidOperationException("read"))).IsNull();
            await Assert.That(AtomicFile.AccessOf(path, static _ => throw new InvalidOperationException("Method failed with unexpected error code 1."))).IsNull();
            await Assert.That(AtomicFile.AccessOf(path, static _ => throw new NotSupportedException("no rules"))).IsNull();
            await Assert.That(AtomicFile.AccessOf(path, ReadRules)).IsNull();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A replacement that keeps failing (the target is a folder, on every platform) throws after the bounded
    /// retries, and the temporary file is removed, so the folder holds nothing new.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_ReplacementFails_RemovesTheTemporaryFile(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(folder, "document.md")).FullName;

            var exception = await Assert.That(async () => await AtomicFile.WriteAsync(target, new byte[] { 1, 2, 3 }, ct))
                .Throws<Exception>();

            await Assert.That(exception is IOException or UnauthorizedAccessException).IsTrue();
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([target]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>While its content is written, the temporary file is never more open than the file it replaces: on Linux and
    /// macOS its user's only, on Windows with the replaced file's rules; the replacement then has the replaced file's
    /// access.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_TemporaryFileClosedWhileWritten(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            var before = OperatingSystem.IsWindows() ? PrivateRules(path) : Mode(path, "644");
            string? whileWritten = null;

            await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, created: temp =>
            {
                whileWritten = OperatingSystem.IsWindows() ? Access(temp) : OctalText(File.GetUnixFileMode(temp));
                return Task.CompletedTask;
            }, ct);

            await Assert.That(whileWritten).IsEqualTo(OperatingSystem.IsWindows() ? before : "600");
            await Assert.That(OperatingSystem.IsWindows() ? Access(path) : OctalText(File.GetUnixFileMode(path))).IsEqualTo(before);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file of the lock folder is written with the access of a new file in its folder, whatever the file it
    /// replaces had: private rules or a private mode are not kept.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task WriteNew_GetsTheAccessOfANewFile(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var control = Path.Combine(folder, "control.txt");
            await File.WriteAllTextAsync(control, "control", ct);
            var path = Path.Combine(folder, "journal.txt");
            await File.WriteAllTextAsync(path, "old", ct);
            _ = OperatingSystem.IsWindows() ? PrivateRules(path) : Mode(path, "600");

            await AtomicFile.WriteNewAsync(path, "new"u8.ToArray(), ct);

            await Assert.That(OperatingSystem.IsWindows() ? Access(path) : OctalText(File.GetUnixFileMode(path)))
                .IsEqualTo(OperatingSystem.IsWindows() ? Access(control) : OctalText(File.GetUnixFileMode(control)));
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Gives a file protected rules for this process's user only (Windows).</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its rules in the security descriptor language.</returns>
    private static string PrivateRules(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        using var identity = WindowsIdentity.GetCurrent();
        var owner = new FileSecurity();
        owner.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        owner.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(owner);
        return Access(path);
    }

    /// <summary>Gives a file a mode (Linux, macOS).</summary>
    /// <param name="path">The file.</param>
    /// <param name="mode">The mode, in octal.</param>
    /// <returns>The mode, in octal.</returns>
    private static string Mode(string path, string mode)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        File.SetUnixFileMode(path, Octal(mode));
        return mode;
    }

    /// <summary>Writes a mode in octal.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The mode, such as <c>640</c>.</returns>
    private static string OctalText(UnixFileMode mode) => Convert.ToString((int)mode, 8);

    /// <summary>Reads a file's access rules.</summary>
    /// <param name="file">The file.</param>
    /// <returns>Its rules.</returns>
    [SupportedOSPlatform("windows")]
    private static FileSecurity ReadRules(string file) => new FileInfo(file).GetAccessControl(AccessControlSections.Access);

    /// <summary>Returns a file's access rules in the security descriptor language.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The rules.</returns>
    [SupportedOSPlatform("windows")]
    private static string Access(string path)
        => new FileInfo(path).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    /// <summary>Returns a group other than a file's that this process may give the file to: another group of the user
    /// (<c>id -G</c>), or any group for the root user.</summary>
    /// <param name="current">The file's group ID.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>The group ID, or <see langword="null"/> for a user in one group only.</returns>
    private static async Task<string?> OtherGroupAsync(int current, CancellationToken ct)
    {
        if (Environment.IsPrivilegedProcess)
            return current is 54321 ? "54322" : "54321";

        var start = new ProcessStartInfo("/usr/bin/id") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("-G");
        using var id = Process.Start(start) ?? throw new InvalidOperationException("id did not start.");
        var groups = await id.StandardOutput.ReadToEndAsync(ct);
        await id.WaitForExitAsync(ct);
        var currentText = current.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return groups.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(group => !string.Equals(group, currentText, StringComparison.Ordinal));
    }

    /// <summary>Gives a file to a group (<c>chgrp</c>).</summary>
    /// <param name="path">The file.</param>
    /// <param name="group">The group ID.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>A task that completes when the group is changed.</returns>
    private static async Task ChangeGroupAsync(string path, string group, CancellationToken ct)
    {
        var start = new ProcessStartInfo(File.Exists("/bin/chgrp") ? "/bin/chgrp" : "/usr/bin/chgrp");
        start.ArgumentList.Add(group);
        start.ArgumentList.Add(path);
        using var chgrp = Process.Start(start) ?? throw new InvalidOperationException("chgrp did not start.");
        await chgrp.WaitForExitAsync(ct);
        if (chgrp.ExitCode is not 0)
            throw new InvalidOperationException($"chgrp {group} failed with exit code {chgrp.ExitCode}.");
    }

    /// <summary>Creates a folder for one test in the temporary folder.</summary>
    /// <returns>Its path.</returns>
    private static string CreateFolder()
        => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "atomic-file-" + Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>Reads a mode written in octal.</summary>
    /// <param name="mode">The mode, such as <c>640</c>.</param>
    /// <returns>The mode.</returns>
    private static UnixFileMode Octal(string mode) => (UnixFileMode)Convert.ToInt32(mode, 8);
}
