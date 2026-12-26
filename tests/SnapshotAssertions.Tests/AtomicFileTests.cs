using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SnapshotAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Pins <see cref="AtomicFile"/> and <see cref="AtomicWrite"/>: a replaced file keeps who can read it (its mode and access
/// list on Linux and macOS, its access rules on Windows), also when that changes meanwhile, the temporary file is created
/// private, a new file gets the defaults of a new file, a replacement in another group gives no one access that the replaced
/// file did not, and a failed replacement leaves nothing behind.
/// </summary>
[Timeout(60_000)]
internal sealed class AtomicFileTests
{
    /// <summary>The right to move or delete a file on Windows (<c>DELETE</c>).</summary>
    private const uint Delete = 0x00010000;

    /// <summary>The right to read a file's access rules on Windows (<c>READ_CONTROL</c>).</summary>
    private const uint ReadPermissions = 0x00020000;

    /// <summary>The identity that stands for the owner of a file (<c>OWNER RIGHTS</c>): a rule for it replaces what the owner
    /// may do otherwise, such as set the rules.</summary>
    private const string OwnerRights = "S-1-3-4";

    /// <summary>Every mode, against its meaning digit by digit: in another group, the group and other users both get
    /// what the old group and other users had in common; the owner keeps its permissions.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task NarrowedMode_EveryMode(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes.");
            return;
        }

        for (var mode = 0; mode < 512; mode++)
        {
            var shared = (mode >> 3) & mode & 7;
            var expected = (mode & 0b111_000_000) | (shared << 3) | shared;
            await Assert.That(UnixReplacementAccess.NarrowedMode((UnixFileMode)mode)).IsEqualTo((UnixFileMode)expected);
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
            await Assert.That(await UnixReplacementAccess.OfAsync(Path.Combine(folder, "absent.txt"), ct)).IsNull();
            await Assert.That(await UnixReplacementAccess.OfAsync(Path.Combine(folder, "absent", "file.txt"), ct)).IsNull();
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
    /// file that does not exist, one that is deleted before its rules are read, and one on a file system without rules (where
    /// the read fails with an <see cref="InvalidOperationException"/> or a <see cref="NotSupportedException"/>) have no rules
    /// to keep.</summary>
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

            var access = WindowsReplacementAccess.AccessOf(path, static _ => throw new UnauthorizedAccessException("denied"), out var exists);

            await Assert.That(exists).IsTrue();
            await Assert.That(access).IsNotNull();
            await Assert.That(access!.AreAccessRulesProtected).IsTrue();
            var rule = access.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Single();
            await Assert.That(rule.IdentityReference).IsEqualTo(identity.User!);
            await Assert.That(rule.FileSystemRights).IsEqualTo(FileSystemRights.FullControl);
            await Assert.That(rule.AccessControlType).IsEqualTo(AccessControlType.Allow);
            await Assert.That(Describe(path, static _ => throw new IOException("read"))).IsEqualTo("private");
            await Assert.That(Describe(Path.Combine(folder, "absent.cs"), static _ => throw new InvalidOperationException("read"))).IsEqualTo("no file");
            await Assert.That(Describe(path, static _ => throw new InvalidOperationException("Method failed with unexpected error code 1."))).IsEqualTo("no rules");
            await Assert.That(Describe(path, static _ => throw new NotSupportedException("no rules"))).IsEqualTo("no rules");
            await Assert.That(Describe(path, ReadRules)).IsEqualTo("inherited");
            await Assert.That(Describe(path, ReadRulesOnceDeleted)).IsEqualTo("no file");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        [SupportedOSPlatform("windows")]
        static string Describe(string file, Func<string, FileSecurity> read)
        {
            var rules = WindowsReplacementAccess.AccessOf(file, read, out var found);
            return WindowsReplacementAccess.TextOf(rules, found) switch
            {
                null => "no file",
                WindowsReplacementAccess.NoRules => "no rules",
                var text => text.StartsWith("protected", StringComparison.Ordinal) ? "private" : "inherited",
            };
        }
    }

    /// <summary>A replacement that keeps failing (the target is a folder, on every platform) throws after the bounded
    /// retries, and the temporary file is removed, so the folder holds nothing new.</summary>
    /// <param name="keepAccess">Whether the replacement keeps the access of what it replaces.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Write_ReplacementFails_RemovesTheTemporaryFile(bool keepAccess, CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(folder, "document.md")).FullName;

            var exception = await Assert.That(async () => await (keepAccess ? AtomicFile.WriteAsync(target, "new"u8.ToArray(), ct) : AtomicFile.WriteNewAsync(target, "new"u8.ToArray(), ct)))
                .Throws<Exception>();

            await Assert.That(exception is IOException or UnauthorizedAccessException).IsTrue();
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([target]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>While its content is written, the temporary file is its user's only; the replacement then has the replaced
    /// file's access.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_TemporaryFileClosedWhileWritten(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            if (!OperatingSystem.IsWindows())
                Mode(path, "644");
            var before = AccessText(path);
            var itsUsersOnly = false;

            await ReplaceAsync(path, replacing: null, created: temp =>
            {
                itsUsersOnly = OperatingSystem.IsWindows() ? IsItsUsersOnly(temp) : AccessText(temp) is "600";
                return Task.CompletedTask;
            }, Move, ct);

            await Assert.That(itsUsersOnly).IsTrue();
            await Assert.That(AccessText(path)).IsEqualTo(before);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file that an editor saves while accept mode writes it is not overwritten: the replace is refused, the
    /// file keeps the editor's bytes, and no temporary file is left; a file that still holds the bytes it was read with
    /// is replaced.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_FileChangedMeanwhile_Refused(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            var read = await File.ReadAllBytesAsync(path, ct);

            var exception = await Assert.That(async () => await ReplaceAsync(path, read,
                created: _ => File.WriteAllTextAsync(path, "saved by an editor", ct), Move, ct)).Throws<IOException>();

            await Assert.That(exception!.Message).Contains("changed while accept mode was writing it");
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("saved by an editor");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);

            await AtomicFile.WriteAsync(path, "new"u8.ToArray(), await File.ReadAllBytesAsync(path, ct), ct);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file that becomes a link while accept mode writes it is refused, also when the link leads to a file with the
    /// same text: the link stays, and the file it leads to too. Skipped where the process may not create a symbolic link
    /// (Windows without developer mode); the Linux run covers it.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_FileBecomesALink_Refused(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            var target = Path.Combine(folder, "Target.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            await File.WriteAllTextAsync(target, "old", ct);
            var read = await File.ReadAllBytesAsync(path, ct);
            try
            {
                File.CreateSymbolicLink(Path.Combine(folder, "probe"), target);
                File.Delete(Path.Combine(folder, "probe"));
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Skip.Test("This process may not create a symbolic link: " + failure.Message);
            }

            await Assert.That(async () => await ReplaceAsync(path, read, created: _ =>
            {
                File.Delete(path);
                File.CreateSymbolicLink(path, target);
                return Task.CompletedTask;
            }, Move, ct)).Throws<IOException>().WithMessageContaining("changed while accept mode was writing it", StringComparison.Ordinal);

            await Assert.That(new FileInfo(path).LinkTarget).IsEqualTo(target);
            await Assert.That(await File.ReadAllTextAsync(target, ct)).IsEqualTo("old");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path, target]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A save while another process blocks the move is not overwritten by a later attempt either: the file is
    /// checked again before each one.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_FileChangedWhileTheMoveIsBlocked_Refused(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            var read = await File.ReadAllBytesAsync(path, ct);
            var attempts = 0;

            var exception = await Assert.That(async () => await ReplaceAsync(path, read, created: null, move: (_, target) =>
            {
                attempts++;
                File.WriteAllText(target, "saved by an editor");
                throw new IOException("used by another process");
            }, ct)).Throws<IOException>();

            await Assert.That(exception!.Message).Contains("changed while accept mode was writing it");
            await Assert.That(attempts).IsEqualTo(1);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("saved by an editor");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file that another program has open for writing, and shares with every other use, can still be checked:
    /// the first attempt gets to the move, which Windows allows once the program has closed the file.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_FileOpenElsewhere_Checked(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);

            await using var open = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            var attempts = 0;

            await ReplaceAsync(path, "old"u8.ToArray(), created: null, move: (source, target) =>
            {
                attempts++;
                open.Dispose();
                Move(source, target);
            }, ct);

            await Assert.That(attempts).IsEqualTo(1);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows the temporary file of a file with the access of a new one is closed when it is moved, so that the
    /// next write can replace the file at once. One that got the access of the file it replaces is still open.</summary>
    /// <param name="keepAccess">Whether the file keeps its access.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Write_TemporaryFileAtTheMove_OpenOnlyToKeepAccess(bool keepAccess, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            Skip.Test("An open file can be replaced on Linux and macOS.");

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Checkout.actual.txt");
            await File.WriteAllTextAsync(path, "old", ct);
            var open = !keepAccess;

            await new AtomicWrite(path, "new"u8.ToArray(), keepAccess, replacing: null, created: null, (source, target) =>
            {
                open = IsOpen(source);
                Move(source, target);
            }).RunAsync(ct);

            await Assert.That(open).IsEqualTo(keepAccess);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
            await Assert.That(Directory.GetFiles(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Returns whether a file is open somewhere.</summary>
    /// <param name="path">The file.</param>
    /// <returns><see langword="true"/> when it cannot be opened for this caller alone.</returns>
    private static bool IsOpen(string path)
    {
        try
        {
            using var alone = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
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

    /// <summary>On Windows a link is replaced by a file with the access rules of the file it leads to, which stays as it was.
    /// Skipped where the process may not create a link.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_Link_TheRulesOfItsTarget(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var target = Path.Combine(folder, "target.txt");
            var link = Path.Combine(folder, "link.txt");
            await File.WriteAllTextAsync(target, "old", ct);
            var rules = PrivateRules(target);
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Skip.Test("This process may not create a symbolic link: " + failure.Message);
            }

            await AtomicFile.WriteAsync(link, "new"u8.ToArray(), ct);

            await Assert.That(new FileInfo(link).LinkTarget).IsNull();
            await Assert.That(Access(link)).IsEqualTo(rules);
            await Assert.That(await File.ReadAllTextAsync(link, ct)).IsEqualTo("new");
            await Assert.That(await File.ReadAllTextAsync(target, ct)).IsEqualTo("old");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows a file whose inherited rules are not those of the folder that its replacement is created in keeps
    /// its own access: the target of a link in another folder, and a file that was moved there from another folder. The
    /// folder's rule for others does not open the replacement. The replacement of the moved file still inherits when that file
    /// did (not when its folder never got its rules from the tools of Windows: a file moved from there has its rules as its own);
    /// the one of the link does not, as the folder of the rules is not its own.</summary>
    /// <param name="link">Whether the file is replaced through a link, or was moved.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Write_RulesInheritedFromAnotherFolder(bool link, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var closed = Directory.CreateDirectory(Path.Combine(folder, "closed")).FullName;
            var open = Directory.CreateDirectory(Path.Combine(folder, "open"));
            LetEveryoneRead(open);
            var original = Path.Combine(closed, "Tests.cs");
            var path = Path.Combine(open.FullName, "Tests.cs");
            await File.WriteAllTextAsync(original, "old", ct);
            var before = Rules(original);
            try
            {
                if (link)
                    File.CreateSymbolicLink(path, original);
                else
                    File.Move(original, path);
            }
            catch (Exception failure) when (link && failure is IOException or UnauthorizedAccessException)
            {
                Skip.Test("This process may not create a symbolic link: " + failure.Message);
            }

            var cut = link || ReadRules(path).AreAccessRulesProtected;
            var openBeforeWritten = true;
            await ReplaceAsync(path, replacing: null, created: temporary =>
            {
                openBeforeWritten = OperatingSystem.IsWindows() && EveryoneReads(temporary);
                return Task.CompletedTask;
            }, Move, ct);

            await Assert.That(openBeforeWritten).IsFalse();
            var control = Path.Combine(open.FullName, "control.cs");
            await File.WriteAllTextAsync(control, "new", ct);
            await Assert.That(EveryoneReads(control)).IsTrue();
            await Assert.That(Rules(path)).IsEqualTo(before);
            await Assert.That(ReadRules(path).AreAccessRulesProtected).IsEqualTo(cut);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        [SupportedOSPlatform("windows")]
        static string Rules(string file)
        {
            var rules = new SortedSet<string>(StringComparer.Ordinal);
            foreach (FileSystemAccessRule rule in ReadRules(file).GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
                rules.Add($"{rule.IdentityReference} {rule.AccessControlType} {rule.FileSystemRights}");
            return string.Join(", ", rules);
        }
    }

    /// <summary>A file whose access is taken away while its replacement is written, or while another process blocks the move,
    /// keeps the new access: the next attempt starts with the access that the file has by then.</summary>
    /// <param name="blocked">Whether the access changes while the move is blocked, or before the content is written.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Replace_AccessChangedMeanwhile_Kept(bool blocked, CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            if (!OperatingSystem.IsWindows())
                Mode(path, "644");
            string? closed = null;
            var attempts = 0;

            await ReplaceAsync(path, replacing: "old"u8.ToArray(), created: _ =>
            {
                if (!blocked)
                    closed = Close(path);
                return Task.CompletedTask;
            }, move: (source, target) =>
            {
                attempts++;
                if (blocked && attempts is 1)
                {
                    closed = Close(path);
                    throw new IOException("used by another process");
                }

                Move(source, target);
            }, ct);

            await Assert.That(attempts).IsEqualTo(blocked ? 2 : 1);
            await Assert.That(OperatingSystem.IsWindows() ? Access(path) : OctalText(File.GetUnixFileMode(path))).IsEqualTo(closed);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The temporary file of an attempt that ends because the file's access changed lets no one in, also not with the
    /// access that was read first: a reader could keep it open (Linux, macOS; on Windows no one else can read it while it is
    /// written, and its rules are right by then).</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_AccessChangedMeanwhile_NothingOpened(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes.");
            return;
        }

        var folder = CreateFolder();
        SafeFileHandle? first = null;
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            Mode(path, "644");

            await ReplaceAsync(path, replacing: null, created: temp =>
            {
                first ??= File.OpenHandle(temp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Mode(path, "640");
                return Task.CompletedTask;
            }, Move, ct);

            await Assert.That(OctalText(File.GetUnixFileMode(first!))).IsEqualTo("600");
            await Assert.That(AccessText(path)).IsEqualTo("640");
        }
        finally
        {
            first?.Dispose();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows a folder that starts to let others in while the move is blocked does not open the replacement of a
    /// file that keeps them out: one that an editor puts in its place from another folder, with the rules it inherited there
    /// or with rules of its own only, and the target of a link in another folder.</summary>
    /// <param name="replaced">The file to replace: the target of a link, or one that is moved into the folder meanwhile, with
    /// or without inherited rules.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("link")]
    [Arguments("moved, inherited rules")]
    [Arguments("moved, own rules")]
    public async Task Replace_FolderOpenedMeanwhile_StaysClosed(string replaced, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var opened = Directory.CreateDirectory(Path.Combine(folder, "opened"));
            var otherFolder = Directory.CreateDirectory(Path.Combine(folder, "other"));
            if (string.Equals(replaced, "moved, own rules", StringComparison.Ordinal))
                PassNoRulesOn(otherFolder);
            var link = string.Equals(replaced, "link", StringComparison.Ordinal);
            var other = Path.Combine(otherFolder.FullName, "Tests.cs");
            var path = Path.Combine(opened.FullName, "Tests.cs");
            await File.WriteAllTextAsync(other, "old", ct);
            if (link)
            {
                LinkOrSkip(path, other);
            }
            else
            {
                await File.WriteAllTextAsync(path, "old", ct);
                PrivateRules(path);
            }

            // Only a baseline can be a link, and accept mode replaces a baseline whatever it holds.
            var replacing = link ? null : "old"u8.ToArray();
            var openAtAttempts = new List<bool>();
            await ReplaceAsync(path, replacing, created: null, move: (source, target) =>
            {
                if (OperatingSystem.IsWindows() && openAtAttempts.Count is 0)
                {
                    LetEveryoneRead(opened);
                    openAtAttempts.Add(EveryoneReads(source));
                    if (!link)
                        File.Move(other, path, overwrite: true);
                    throw new IOException("used by another process");
                }

                openAtAttempts.Add(OperatingSystem.IsWindows() && EveryoneReads(source));
                Move(source, target);
            }, ct);

            var control = Path.Combine(opened.FullName, "control.cs");
            await File.WriteAllTextAsync(control, "new", ct);
            await Assert.That(EveryoneReads(control)).IsTrue();
            await Assert.That(openAtAttempts).IsEquivalentTo([false, false]);
            await Assert.That(EveryoneReads(path)).IsFalse();
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows no one else can open the temporary file to read or write it before it replaced the file, whatever its
    /// rules are: also not when its folder starts to let everyone in while the move is blocked, and it with it.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_FolderOpenedMeanwhile_TemporaryFileClosedForOthers(CancellationToken ct)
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
            var opened = new List<bool>();
            var everyoneReads = false;

            await ReplaceAsync(path, replacing: null, created: temp =>
            {
                opened.Add(CanOpen(temp));
                return Task.CompletedTask;
            }, move: (source, target) =>
            {
                if (OperatingSystem.IsWindows() && !everyoneReads)
                {
                    LetEveryoneRead(new DirectoryInfo(folder));
                    everyoneReads = EveryoneReads(source);
                    opened.Add(CanOpen(source));
                    throw new IOException("used by another process");
                }

                opened.Add(CanOpen(source));
                Move(source, target);
            }, ct);

            await Assert.That(everyoneReads).IsTrue();
            await Assert.That(opened).IsEquivalentTo([false, false, false, false]);
            await Assert.That(CanOpen(path)).IsTrue();
            await Assert.That(EveryoneReads(path)).IsTrue();
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows a replacement inherits its rules as the file it replaces does, also when the folder's change
    /// meanwhile, and a later change of the folder's reaches it too; when that file no longer inherits, the replacement does not
    /// either.</summary>
    /// <param name="change">What changes meanwhile: nothing, the folder's rules, a rule of the file's own next to the ones it
    /// inherits, or that the file no longer inherits (and then has the same rules of its own), in a folder that passes rules
    /// on or in one that passes none on.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("nothing")]
    [Arguments("folder")]
    [Arguments("own rule")]
    [Arguments("inherits no more")]
    [Arguments("inherits no more, nothing to inherit")]
    public async Task Replace_InheritanceChangedMeanwhile_AsTheFile(string change, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            if (change.EndsWith("nothing to inherit", StringComparison.Ordinal))
                PassNoRulesOn(new DirectoryInfo(folder));
            var folderChanges = string.Equals(change, "folder", StringComparison.Ordinal);
            var cut = change.StartsWith("inherits no more", StringComparison.Ordinal);
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            var after = Access(path);

            await ReplaceAsync(path, replacing: null, created: _ =>
            {
                if (OperatingSystem.IsWindows() && string.Equals(change, "own rule", StringComparison.Ordinal))
                    DenyGuests(path);
                if (OperatingSystem.IsWindows() && cut)
                    StopInheriting(path);
                if (OperatingSystem.IsWindows() && folderChanges)
                    LetEveryoneRead(new DirectoryInfo(folder));
                after = OperatingSystem.IsWindows() ? Access(path) : null;
                return Task.CompletedTask;
            }, Move, ct);

            await Assert.That(Access(path)).IsEqualTo(after);
            await Assert.That(ReadRules(path).AreAccessRulesProtected).IsEqualTo(cut);
            await Assert.That(EveryoneReads(path)).IsEqualTo(folderChanges);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
            LetEveryoneRead(new DirectoryInfo(folder));
            await Assert.That(EveryoneReads(path)).IsEqualTo(!cut);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows a temporary file whose own rules change before it is moved, as when the folder's do, is not used: the
    /// next attempt writes another one, which inherits as the file does.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_TemporaryFileChanged_NotUsed(CancellationToken ct)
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
            var before = Access(path);
            var attempts = 0;

            await ReplaceAsync(path, replacing: null, created: _ =>
            {
                attempts++;
                return Task.CompletedTask;
            }, move: (source, target) =>
            {
                if (OperatingSystem.IsWindows() && attempts is 1)
                {
                    DenyGuests(source);
                    throw new IOException("used by another process");
                }

                Move(source, target);
            }, ct);

            await Assert.That(attempts).IsEqualTo(2);
            await Assert.That(Access(path)).IsEqualTo(before);
            await Assert.That(ReadRules(path).AreAccessRulesProtected).IsFalse();
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows a user whom a rule from the folder denies access before a rule of the file's own allows it stays
    /// denied. The first rule decides, and when a file gets both kinds, Windows puts its own rules first.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_DeniedByTheFolderFirst_StaysDenied(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var guests = new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null);
            var info = new DirectoryInfo(folder);
            var access = info.GetAccessControl(AccessControlSections.Access);
            access.AddAccessRule(new FileSystemAccessRule(guests, FileSystemRights.Read, InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny));
            info.SetAccessControl(access);
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            var rules = new RawSecurityDescriptor(ReadRules(path).GetSecurityDescriptorBinaryForm(), 0);
            rules.DiscretionaryAcl!.InsertAce(rules.DiscretionaryAcl.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, (int)FileSystemRights.Read, guests, isCallback: false, opaque: null));
            var bytes = new byte[rules.BinaryLength];
            rules.GetBinaryForm(bytes, 0);
            await Assert.That(SetFileSecurity(path, 4, bytes)).IsNotEqualTo(0);
            var before = RulesFor(path, guests);

            await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);

            await Assert.That(before).IsEqualTo("AccessDenied AccessAllowed");
            await Assert.That(RulesFor(path, guests)).IsEqualTo(before);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        [SupportedOSPlatform("windows")]
        static string RulesFor(string file, SecurityIdentifier user)
        {
            var qualifiers = new List<string>();
            foreach (var rule in new RawSecurityDescriptor(ReadRules(file).GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl!)
            {
                if (rule is CommonAce common && common.SecurityIdentifier == user)
                    qualifiers.Add(common.AceQualifier.ToString());
            }

            return string.Join(' ', qualifiers);
        }
    }

    /// <summary>A file without an access list, which lets everyone in, is replaced by one without a list, also through a
    /// link.</summary>
    /// <param name="rules">The file's access rules.</param>
    /// <param name="link">Whether the file is replaced through a link.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("D:NO_ACCESS_CONTROL", false)]
    [Arguments("D:PNO_ACCESS_CONTROL", false)]
    [Arguments("D:NO_ACCESS_CONTROL", true)]
    public async Task Write_NoAccessList_Kept(string rules, bool link, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var file = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(file, "old", ct);
            var access = new FileSecurity();
            access.SetSecurityDescriptorSddlForm(rules, AccessControlSections.Access);
            new FileInfo(file).SetAccessControl(access);
            await Assert.That(HasAccessList(file)).IsFalse();
            var path = link ? Path.Combine(folder, "link.cs") : file;
            if (link)
                LinkOrSkip(path, file);

            await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);

            await Assert.That(HasAccessList(path)).IsFalse();
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
            await Assert.That(Directory.GetFiles(folder)).Count().IsEqualTo(link ? 2 : 1);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows a file whose rules its user may not read is replaced by one that only this user can open: whom the
    /// file let in is not known.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_RulesNotReadable_ItsUsersOnly(CancellationToken ct)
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
            HideRules(new FileInfo(path));
            if (CanReadRules(path))
            {
                Skip.Test("This process may read the rules of every file, as an administrator with the right to back up files.");
                return;
            }

            await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);

            await Assert.That(IsItsUsersOnly(path)).IsTrue();
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file that is deleted while its replacement is written, or while another process blocks the move, is not
    /// written: the access of a new file could let in someone whom the deleted file kept out, and the deleted file's could keep
    /// out who may read a new one.</summary>
    /// <param name="blocked">Whether the file is deleted while the move is blocked, or before the content is written.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Replace_FileDeletedMeanwhile_Refused(bool blocked, CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            _ = Close(path);
            var starts = 0;

            await Assert.That(async () => await ReplaceAsync(path, replacing: null, created: _ =>
            {
                starts++;
                if (!blocked)
                    File.Delete(path);
                return Task.CompletedTask;
            }, move: (_, _) =>
            {
                File.Delete(path);
                throw new IOException("used by another process");
            }, ct)).Throws<IOException>().WithMessageContaining("changed while accept mode was writing it", StringComparison.Ordinal);

            await Assert.That(starts).IsEqualTo(1);
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEmpty();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A private file that comes into the place of a missing one while it is written keeps its access.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_FileCreatedMeanwhile_KeepsItsAccess(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            string? closed = null;

            await ReplaceAsync(path, replacing: null, created: async _ =>
            {
                if (closed is null)
                {
                    await File.WriteAllTextAsync(path, "old", ct);
                    closed = Close(path);
                }
            }, Move, ct);

            await Assert.That(AccessText(path)).IsEqualTo(closed);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file that was read and is gone when it is to be replaced is refused before anything is written: a
    /// temporary file with the defaults of a new file could show its content to others than the file did.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_ReadFileIsGone_RefusedUnwritten(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            var created = 0;

            await Assert.That(async () => await ReplaceAsync(path, "old"u8.ToArray(), created: _ =>
            {
                created++;
                return Task.CompletedTask;
            }, Move, ct)).Throws<IOException>().WithMessageContaining("changed while accept mode was writing it", StringComparison.Ordinal);

            await Assert.That(created).IsEqualTo(0);
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEmpty();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file whose access is another one in each attempt is not replaced: the write stops with the message for a
    /// file that changes meanwhile, or as soon as the test is canceled.</summary>
    /// <param name="canceledAt">The attempt that cancels, or 0 for none.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(0)]
    [Arguments(3)]
    public async Task Replace_AccessThatKeepsChanging_Refused(int canceledAt, CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            Open(path);
            using var canceled = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var attempts = 0;
            async Task WriteAsync() => await ReplaceAsync(path, replacing: null, created: async _ =>
            {
                if (++attempts == canceledAt)
                    await canceled.CancelAsync();
                if (attempts % 2 is 0)
                    Open(path);
                else
                    _ = Close(path);
            }, Move, canceled.Token);

            if (canceledAt is 0)
                await Assert.That(WriteAsync).Throws<IOException>().WithMessageContaining("changed while accept mode was writing it", StringComparison.Ordinal);
            else
                await Assert.That(WriteAsync).Throws<OperationCanceledException>();

            await Assert.That(attempts).IsEqualTo(canceledAt is 0 ? AtomicWrite.MaxStarts : canceledAt);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("old");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        static void Open(string file)
        {
            if (OperatingSystem.IsWindows())
                DenyGuests(file);
            else
                Mode(file, "644");
        }
    }

    /// <summary>A file that moves to another group while its replacement is written, which stays in the old one, does not
    /// give that group the new one's permissions (Linux, macOS).</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_GroupChangedMeanwhile_Narrowed(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix groups.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            Mode(path, "640");
            var own = await UnixReplacementAccess.OfAsync(path, ct);
            await Assert.That(own?.Group).IsNotNull();
            if (await OtherGroupAsync(own!.Value.Group!.Value, ct) is not { } other)
            {
                Skip.Test("A user in one group only.");
                return;
            }

            await ReplaceAsync(path, replacing: null, created: _ => ChangeGroupAsync(path, other, ct), Move, ct);

            await Assert.That(AccessText(path)).IsEqualTo("600");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Linux a file whose access list stops letting its group in, with the same mode, and that then moves to the
    /// group of its replacement, does not let that group in.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_ListAndGroupChangedMeanwhile_Linux(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip.Test("Access lists of Linux.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            var own = (await ExclusiveFileGate.ReadEntriesAsync([path], ct))[0].Gid;
            if (await OtherGroupAsync(own, ct) is not { } other)
            {
                Skip.Test("A user in one group only.");
                return;
            }

            await ChangeGroupAsync(path, other, ct);
            if (!SetLinuxList(path, "system.posix_acl_access", user: 54321, group: 4))
            {
                Skip.Test("A file system without access lists.");
                return;
            }

            await ReplaceAsync(path, replacing: null, created: async _ =>
            {
                SetLinuxList(path, "system.posix_acl_access", user: 54321, group: 0);
                await ChangeGroupAsync(path, own.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
            }, Move, ct);

            await Assert.That(LinuxList(path)).IsEqualTo(Convert.ToHexString(LinuxListOf(user: 54321, group: 0, owner: 6, mask: 4, others: 0)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Linux an access list that is taken off the file while its replacement is written lets no one read the
    /// temporary file meanwhile and is not on the replacement, and the list's mask is not left as the permissions of the
    /// file's group.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_AccessListRemovedMeanwhile_Linux(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip.Test("Access lists of Linux.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            if (!SetLinuxList(path, "system.posix_acl_access", user: 54321))
            {
                Skip.Test("A file system without access lists.");
                return;
            }

            string? whileWritten = null;
            await ReplaceAsync(path, replacing: null, created: temp =>
            {
                whileWritten = AccessText(temp);
                RemoveList(path);
                return Task.CompletedTask;
            }, Move, ct);

            await Assert.That(whileWritten).IsEqualTo("600");
            await Assert.That(LinuxList(path)).IsNull();
            await Assert.That(OctalText(File.GetUnixFileMode(path))).IsEqualTo("600");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        static void RemoveList(string file)
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException();

            using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            if (!UnixAccessLists.TryWriteOnLinux(handle, list: null))
                throw new IOException("The access list cannot be removed.");
            File.SetUnixFileMode(handle, Octal("600"));
        }
    }

    /// <summary>While another program, such as a virus scanner, has the temporary file open, the move is tried again with that
    /// file: no other one is written, and none is left behind.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_TemporaryFileHeld_MovedOnceReleased(CancellationToken ct)
    {
        var folder = CreateFolder();
        SafeFileHandle? held = null;
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            var written = new List<string>();
            var moved = new List<string>();

            await ReplaceAsync(path, replacing: "old"u8.ToArray(), created: temp =>
            {
                written.Add(temp);
                return Task.CompletedTask;
            }, move: (source, target) =>
            {
                moved.Add(source);
                if (moved.Count is 1)
                    held = Hold(source);
                else
                    held!.Dispose();
                MoveUnlessHeld(source, target, held);
            }, ct);

            await Assert.That(written).Count().IsEqualTo(1);
            await Assert.That(moved).IsEquivalentTo([written[0], written[0]]);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            held?.Dispose();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The temporary file of a refused write is deleted, also when another program still has it open then: the delete
    /// is tried again.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_RefusedWhileTheTemporaryFileIsHeld_NothingLeft(CancellationToken ct)
    {
        var folder = CreateFolder();
        Thread? release = null;
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);

            await Assert.That(async () => await ReplaceAsync(path, replacing: "old"u8.ToArray(), created: null, move: (source, target) =>
            {
                var held = Hold(source);
                File.WriteAllText(target, "saved by an editor");
                release = new Thread(() =>
                {
                    Thread.Sleep(100);
                    held.Dispose();
                });
                try
                {
                    MoveUnlessHeld(source, target, held);
                }
                finally
                {
                    release.Start();
                }
            }, ct)).Throws<IOException>().WithMessageContaining("changed while accept mode was writing it", StringComparison.Ordinal);

            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("saved by an editor");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            release?.Join();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The temporary file of a refused write is deleted with the access it has. That is not taken back first: the
    /// change could fail where the delete works, or let someone in.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_Refused_DeletedAsItIs(CancellationToken ct)
    {
        var folder = CreateFolder();
        SafeFileHandle? temporary = null;
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            if (!OperatingSystem.IsWindows())
                Mode(path, "644");
            var before = AccessText(path);

            await Assert.That(async () => await ReplaceAsync(path, replacing: "old"u8.ToArray(), created: null, move: (source, target) =>
            {
                temporary = OperatingSystem.IsWindows()
                    ? OpenWithoutReading(source, ReadPermissions, FileShare.ReadWrite | FileShare.Delete)
                    : File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                File.WriteAllText(target, "saved by an editor");
                throw new IOException("used by another process");
            }, ct)).Throws<IOException>().WithMessageContaining("changed while accept mode was writing it", StringComparison.Ordinal);

            await Assert.That(OperatingSystem.IsWindows() ? Access(temporary!) : OctalText(File.GetUnixFileMode(temporary!))).IsEqualTo(before);

            // On a file share the name of a deleted file stays until no one has the file open.
            temporary!.Dispose();
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            temporary?.Dispose();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A refused write whose temporary file is gone already, as when a cleanup program deleted it, says why it was
    /// refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_RefusedWithoutTemporaryFile_SaysWhy(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);

            await Assert.That(async () => await ReplaceAsync(path, replacing: "old"u8.ToArray(), created: null, move: (source, target) =>
            {
                File.Delete(source);
                File.WriteAllText(target, "saved by an editor");
                throw new IOException("used by another process");
            }, ct)).Throws<IOException>().WithMessageContaining("changed while accept mode was writing it", StringComparison.Ordinal);

            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("saved by an editor");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>When another program holds the temporary file for longer than the delete is tried again (Windows), a write that
    /// was refused still says why, and one that would start over ends: each start would leave one more file.</summary>
    /// <param name="refused">Whether the content of the file changes meanwhile, or its access.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Replace_TemporaryFileCannotBeDeleted(bool refused, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("On Linux and macOS an open file can be deleted.");
            return;
        }

        var folder = CreateFolder();
        var held = new List<SafeFileHandle>();
        var temporaryPath = "";
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);

            var exception = await Assert.That(async () => await ReplaceAsync(path, replacing: "old"u8.ToArray(), created: null, move: (source, target) =>
            {
                held.Add(Hold(source));
                temporaryPath = source;
                if (refused)
                    File.WriteAllText(target, "saved by an editor");
                else
                    Close(target);
                Move(source, target);
            }, ct)).Throws<IOException>();

            await Assert.That(held).Count().IsEqualTo(1);
            await Assert.That(exception!.Message).Contains(refused ? "changed while accept mode was writing it" : Path.GetFileName(temporaryPath), StringComparison.Ordinal);
        }
        finally
        {
            foreach (var file in held)
                file.Dispose();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>When the folder becomes read-only during the write (Linux, macOS), the temporary file cannot be moved or
    /// deleted. The write fails, and the file that stays behind is its user's only.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_FolderReadOnlyMeanwhile_LeftClosed(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Skip.Test("A folder that its user may not write in: Linux and macOS, not for the root user.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            Mode(path, "644");
            string? temporary = null;

            await Assert.That(async () => await ReplaceAsync(path, replacing: null, created: temp =>
            {
                temporary = temp;
                Mode(folder, "500");
                return Task.CompletedTask;
            }, Move, ct)).Throws<Exception>();

            await Assert.That(AccessText(temporary!)).IsEqualTo("600");
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("old");
        }
        finally
        {
            Mode(folder, "700");
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows a folder can let no one give a file rules of its own, as on a file server that keeps its users from
    /// changing them. A file with the folder's rules is replaced there all the same; one with others is not, as its replacement
    /// cannot keep them.</summary>
    /// <param name="sameRules">Whether the file has the rules that its folder passes on, or others.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Write_NoRightToSetRules_KeptOrRefused(bool sameRules, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var limited = Directory.CreateDirectory(Path.Combine(folder, "limited"));
            var other = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(other, "old", ct);
            LetNoOneSetRules(limited);
            var path = Path.Combine(limited.FullName, "Tests.cs");
            if (sameRules)
                await File.WriteAllTextAsync(path, "old", ct);
            else
                File.Move(other, path);
            var before = Access(path);

            if (sameRules)
                await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);
            else
                await Assert.That(async () => await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct)).Throws<UnauthorizedAccessException>().WithMessageContaining($"The access rules of '{path}' cannot be kept", StringComparison.Ordinal);

            await Assert.That(Access(path)).IsEqualTo(before);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(sameRules ? "new" : "old");
            await Assert.That(Directory.GetFileSystemEntries(limited.FullName)).IsEquivalentTo([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>In such a folder the temporary file lets in whom the folder does, who can also move it away. Nothing is written
    /// to it before the file turns out to let in the same: a refused write leaves no content that they can read.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_NoRightToSetRules_RefusedBeforeItIsWritten(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var limited = Directory.CreateDirectory(Path.Combine(folder, "limited"));
            var other = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(other, "old", ct);
            LetNoOneSetRules(limited);
            var path = Path.Combine(limited.FullName, "Tests.cs");
            var taken = Path.Combine(limited.FullName, "taken.cs");
            File.Move(other, path);

            await Assert.That(async () => await ReplaceAsync(path, replacing: null, created: temporaryPath =>
            {
                File.Move(temporaryPath, taken);
                return Task.CompletedTask;
            }, Move, ct)).Throws<UnauthorizedAccessException>().WithMessageContaining("cannot be kept", StringComparison.Ordinal);

            await Assert.That(await File.ReadAllTextAsync(taken, ct)).IsEmpty();
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("old");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>In such a folder a file with other rules is replaced all the same when it has the folder's by the time that its
    /// replacement is written, as when an editor saved it as a new file.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_NoRightToSetRules_FolderRulesMeanwhile_Kept(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var limited = Directory.CreateDirectory(Path.Combine(folder, "limited"));
            var other = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(other, "old", ct);
            LetNoOneSetRules(limited);
            var path = Path.Combine(limited.FullName, "Tests.cs");
            File.Move(other, path);
            var before = Access(path);
            var starts = 0;

            await ReplaceAsync(path, replacing: null, created: async _ =>
            {
                if (++starts > 1)
                    return;

                File.Delete(path);
                await File.WriteAllTextAsync(path, "saved by an editor", ct);
            }, Move, ct);

            var control = Path.Combine(limited.FullName, "control.cs");
            await File.WriteAllTextAsync(control, "control", ct);
            await Assert.That(starts).IsEqualTo(2);
            await Assert.That(Access(path)).IsNotEqualTo(before);
            await Assert.That(Access(path)).IsEqualTo(Access(control));
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A failing test in such a folder still reports its mismatch when the actual file of an earlier run has other
    /// rules: that one is a new file each time.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Mismatch_ActualFileWithOtherRules_Reported(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var limited = Directory.CreateDirectory(Path.Combine(folder, "limited"));
            var other = Path.Combine(folder, "earlier.txt");
            await File.WriteAllTextAsync(other, "earlier\n", ct);
            LetNoOneSetRules(limited);
            var paths = SnapshotFileResolver.ResolveByName(limited.FullName, "limited");
            await File.WriteAllTextAsync(paths.ExpectedFilePath, "expected\n", ct);
            File.Move(other, paths.ActualFilePath);

            var result = await SnapshotEvaluator.EvaluateAsync("content\n", paths, SnapshotOptions.Default, acceptModeOverride: false, cancellationToken: ct);

            await Assert.That(result.Outcome).IsEqualTo(SnapshotMatchOutcome.Mismatched);
            await Assert.That(await File.ReadAllTextAsync(paths.ActualFilePath, ct)).IsEqualTo("content\n");
            await Assert.That(Access(paths.ActualFilePath)).IsEqualTo(Access(paths.ExpectedFilePath));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A failure while the content is written, such as a full disk, fails at once: only the move is tried
    /// again.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_WriteFails_NotTriedAgain(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            var attempts = 0;

            await Assert.That(async () => await ReplaceAsync(path, replacing: null, created: _ =>
            {
                attempts++;
                throw new IOException("the disk is full");
            }, Move, ct)).Throws<IOException>().WithMessageContaining("the disk is full", StringComparison.Ordinal);

            await Assert.That(attempts).IsEqualTo(1);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("old");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The temporary file of a file whose access does not let its user delete it, in a folder that does not either
    /// (Windows, and macOS with a list that denies it), has the same access by the time that the write fails. It is deleted all
    /// the same.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_NoRightToDelete_NothingLeft(CancellationToken ct)
    {
        if (OperatingSystem.IsLinux())
        {
            Skip.Test("On Linux only the folder decides who can delete a file.");
            return;
        }

        var folder = CreateFolder();
        SafeFileHandle? temporary = null;
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            if (OperatingSystem.IsWindows())
            {
                AllowNoDelete(new DirectoryInfo(folder), new FileInfo(path));
            }
            else
            {
                Mode(path, "644");
                await RunAsync("/bin/chmod", ["+a", "everyone deny delete", path], ct);
            }

            await Assert.That(async () => await ReplaceAsync(path, replacing: null, created: null, move: (source, _) =>
            {
                temporary = OperatingSystem.IsWindows() ? null : File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                throw new InvalidOperationException("the move fails");
            }, ct)).Throws<InvalidOperationException>();

            // On macOS the mode closed the file before the list went, which could also have kept someone out.
            if (!OperatingSystem.IsWindows())
                await Assert.That(OctalText(File.GetUnixFileMode(temporary!))).IsEqualTo("600");
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("old");
            await Assert.That(Directory.GetFileSystemEntries(folder)).IsEquivalentTo([path]);
        }
        finally
        {
            temporary?.Dispose();
            if (OperatingSystem.IsWindows())
                PassNoRulesOn(new DirectoryInfo(folder));
            else
                await RunAsync("/bin/chmod", ["-R", "-N", folder], CancellationToken.None);
            Directory.Delete(folder, recursive: true);
        }

        [SupportedOSPlatform("windows")]
        static void AllowNoDelete(DirectoryInfo folder, FileInfo file)
        {
            using var identity = WindowsIdentity.GetCurrent();
            LetNoOneDelete(folder);
            var access = new FileSecurity();
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.Read | FileSystemRights.Write, AccessControlType.Allow));
            file.SetAccessControl(access);
        }
    }

    /// <summary>On Windows the temporary file is its user's only from its creation until it gets the rules of the file it
    /// replaces, also in a folder that lets everyone in, and again once they are taken back.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Create_ItsUsersOnlyUntilItGetsTheRules_Windows(CancellationToken ct)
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
            var temporaryPath = Path.Combine(folder, "temporary.tmp");
            LetEveryoneRead(new DirectoryInfo(folder));
            await File.WriteAllTextAsync(path, "old", ct);
            var access = new WindowsReplacementAccess(path, temporaryPath, keep: true);

            var stream = access.Create();
            await using (stream)
            {
                var itsUsersOnly = IsItsUsersOnly(temporaryPath);
                var given = access.TryGive(stream);

                await Assert.That(given).IsTrue();
                await Assert.That(EveryoneReads(path)).IsTrue();
                await Assert.That(Access(temporaryPath)).IsEqualTo(Access(path));
                await Assert.That(itsUsersOnly).IsTrue();

                access.TakeBack(stream);
                await Assert.That(IsItsUsersOnly(temporaryPath, orItsOwners: true)).IsTrue();
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On a file server that knows this process's user by another name, the rule for that user lets no one in. Its
    /// user can delete the temporary file there all the same, as its owner, once the rules are taken back.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task TakeBack_UserKnownByAnotherName_CanDelete(CancellationToken ct)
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
            var temporaryPath = Path.Combine(folder, "temporary.tmp");
            await File.WriteAllTextAsync(path, "old", ct);
            LetNoOneDelete(new DirectoryInfo(folder));
            var access = new WindowsReplacementAccess(path, temporaryPath, keep: true);

            var stream = access.Create();
            await using (stream)
            {
                RemoveItsUser(new FileInfo(temporaryPath));
                var before = RulesLetDelete(temporaryPath);
                access.TakeBack(stream);
                RemoveItsUser(new FileInfo(temporaryPath));

                await Assert.That(before).IsFalse();
                await Assert.That(RulesLetDelete(temporaryPath)).IsTrue();
            }
        }
        finally
        {
            PassNoRulesOn(new DirectoryInfo(folder));
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A temporary file with the rules of its folder keeps them when a write fails: there are none to take back. It has
    /// them as the folder lets no one give a file others, or as there was no file to replace.</summary>
    /// <param name="replaces">Whether there is a file to replace.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TakeBack_RulesOfFolder_AsTheyAre(bool replaces, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var limited = Directory.CreateDirectory(Path.Combine(folder, "limited"));
            LetNoOneSetRules(limited);
            var path = Path.Combine(limited.FullName, "Tests.cs");
            var temporaryPath = Path.Combine(limited.FullName, "temporary.tmp");
            if (replaces)
                await File.WriteAllTextAsync(path, "old", ct);
            var access = new WindowsReplacementAccess(path, temporaryPath, keep: true);

            var stream = access.Create();
            await using (stream)
            {
                var before = Access(temporaryPath);
                access.TakeBack(stream);

                await Assert.That(access.HasRulesOfFolder).IsEqualTo(replaces);
                await Assert.That(Access(temporaryPath)).IsEqualTo(before);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows the replacement of a link gets the rules of the link's target as its own: the same ones, with the
    /// one that denies first, which its folder does not change any more. The replacement of a file gets them as they
    /// are.</summary>
    /// <param name="own">Whether they become its own.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RulesToGive_OwnOrAsTheyAre(bool own, CancellationToken ct)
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
            DenyGuests(path);
            var before = Access(path);
            var temporaryPath = Path.Combine(folder, "temporary.tmp");
            var access = new WindowsReplacementAccess(path, temporaryPath, keep: true);

            var stream = access.Create();
            await using (stream)
                WindowsReplacementAccess.Set(stream.SafeFileHandle, WindowsReplacementAccess.RulesToGive(ReadRules(path), own), path);

            var expected = own ? before.Replace("D:", "D:P", StringComparison.Ordinal).Replace(";ID;", ";;", StringComparison.Ordinal) : before;
            var given = Access(temporaryPath);
            await Assert.That(before).Contains(";ID;", StringComparison.Ordinal);
            await Assert.That(given.Split('(')).IsEquivalentTo(expected.Split('('));
            await Assert.That(given).StartsWith(own ? "D:P(D;" : "D:(D;", StringComparison.Ordinal);
            LetEveryoneRead(new DirectoryInfo(folder));
            await Assert.That(EveryoneReads(temporaryPath)).IsEqualTo(!own);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows the replacement of a file without an access list, or of a link to one, has none either.</summary>
    /// <param name="own">Whether the rules become its own, as for a link.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RulesToGive_NoAccessList_None(bool own, CancellationToken ct)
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
            var rules = new FileSecurity();
            rules.SetSecurityDescriptorSddlForm("D:NO_ACCESS_CONTROL", AccessControlSections.Access);
            new FileInfo(path).SetAccessControl(rules);
            var temporaryPath = Path.Combine(folder, "temporary.tmp");
            var access = new WindowsReplacementAccess(path, temporaryPath, keep: true);

            var stream = access.Create();
            await using (stream)
            {
                var before = HasAccessList(temporaryPath);
                WindowsReplacementAccess.Set(stream.SafeFileHandle, WindowsReplacementAccess.RulesToGive(ReadRules(path), own), path);

                await Assert.That(before).IsTrue();
                await Assert.That(HasAccessList(temporaryPath)).IsFalse();
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Windows rules that the system does not take fail the write with the file and the system's reason.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Set_RulesNotTaken_SaysWhy(CancellationToken ct)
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
            var before = Access(path);
            using var handle = File.OpenHandle(path);

            // The file is open for reading only, without the right to change its rules: error 5, access denied.
            await Assert.That(FailureOfSet(handle, path)).IsEqualTo($"The access rules of '{path}' cannot be given to its replacement (error 5).");

            await Assert.That(Access(path)).IsEqualTo(before);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The group of a file that another evaluation deleted just before it is read is not known: the write goes on,
    /// and finds the file gone at the next read (Linux, macOS).</summary>
    /// <param name="followLink">Whether the group of the file that a link leads to is read.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GroupOf_DeletedFile_NotKnown(bool followLink, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix groups.");
            return;
        }

        var deleted = Path.Combine(Path.GetTempPath(), "atomic-file-" + Guid.NewGuid().ToString("N"));

        await Assert.That(await UnixReplacementAccess.GroupOfAsync(deleted, followLink, ct)).IsNull();
    }

    /// <summary>In a container with a user namespace, every group without a number there has the same one: it is not a group
    /// that two files can share. Elsewhere it is a group like the others.</summary>
    /// <param name="group">The group ID that the system gives.</param>
    /// <param name="map">The groups that have a number, as the system writes them.</param>
    /// <param name="expected">The group ID to compare, or <see langword="null"/> for none.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(1000, "0 1000 1", 1000)]
    [Arguments(65534, "         0          0 4294967295\n", 65534)]
    [Arguments(65534, "         0       1000          1\n         1     100000      65536\n", null)]
    public async Task KnownGroup_NotTheOneForAllOthers(int group, string map, int? expected, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix groups.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var mapPath = Path.Combine(folder, "gid_map");
            await File.WriteAllTextAsync(mapPath, map, ct);

            await Assert.That(await UnixReplacementAccess.KnownGroupAsync(group, mapPath, ct)).IsEqualTo(expected);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Replaces a file by one with the content <c>new</c>, with the steps that a test watches or stands in
    /// for.</summary>
    /// <param name="path">The file.</param>
    /// <param name="replacing">The bytes it must still hold, or <see langword="null"/>.</param>
    /// <param name="created">Called with each temporary file before its content is written, or <see langword="null"/>.</param>
    /// <param name="move">Moves the temporary file over the file.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    private static Task ReplaceAsync(string path, byte[]? replacing, Func<string, Task>? created, Action<string, string> move, CancellationToken ct)
        => new AtomicWrite(path, "new"u8.ToArray(), keepAccess: true, replacing, created, move).RunAsync(ct);

    /// <summary>Opens a file as a program does that lets no one move or delete it meanwhile.</summary>
    /// <param name="file">The file.</param>
    /// <returns>The open file.</returns>
    private static SafeFileHandle Hold(string file)
        => OperatingSystem.IsWindows() ? OpenWithoutReading(file, Delete, FileShare.ReadWrite) : File.OpenHandle(file);

    /// <summary>Opens a file with a right that works while another program keeps others from reading and writing it
    /// (Windows).</summary>
    /// <param name="file">The file.</param>
    /// <param name="right">The right: <see cref="Delete"/> or <see cref="ReadPermissions"/>.</param>
    /// <param name="share">What others may do with it meanwhile.</param>
    /// <returns>The open file.</returns>
    [SupportedOSPlatform("windows")]
    private static SafeFileHandle OpenWithoutReading(string file, uint right, FileShare share)
    {
        var name = Marshal.StringToHGlobalUni(file);
        try
        {
            const uint OpenExisting = 3;
            var handle = WindowsNativeMethods.CreateFile(name, right, (uint)share, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            return handle == WindowsNativeMethods.InvalidHandle
                ? throw new IOException($"'{file}' cannot be opened: error {Marshal.GetLastPInvokeError()}.")
                : new SafeFileHandle(handle, ownsHandle: true);
        }
        finally
        {
            Marshal.FreeHGlobal(name);
        }
    }

    /// <summary>Returns whether a file's rules, or those of its folder, let this process's user delete it (Windows).
    /// <see cref="File.Delete(string)"/> does not show that: for an administrator with the right to restore files it works
    /// whatever the rules are.</summary>
    /// <param name="file">The file.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    [SupportedOSPlatform("windows")]
    private static bool RulesLetDelete(string file)
    {
        try
        {
            using var handle = OpenWithoutReading(file, Delete, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Returns whether another program can open a file to read or write it now.</summary>
    /// <param name="file">The file, whose access lets this process's user in.</param>
    /// <returns><see langword="false"/> when a program that has it open keeps others out.</returns>
    private static bool CanOpen(string file)
    {
        var opened = false;
        foreach (var access in new[] { FileAccess.Read, FileAccess.Write })
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete);
                opened = true;
            }
            catch (IOException)
            {
                // It is in use.
            }
        }

        return opened;
    }

    /// <summary>Moves a file over another one, which fails while a program holds it, as Windows does itself.</summary>
    /// <param name="source">The file to move.</param>
    /// <param name="target">The file it replaces.</param>
    /// <param name="held">The file as a program has it open.</param>
    private static void MoveUnlessHeld(string source, string target, SafeFileHandle held)
    {
        if (!OperatingSystem.IsWindows() && !held.IsClosed)
            throw new IOException("used by another process");

        Move(source, target);
    }

    /// <summary>Makes a file its user's only.</summary>
    /// <param name="file">The file.</param>
    /// <returns>Its access then (<see cref="AccessText"/>).</returns>
    private static string Close(string file) => OperatingSystem.IsWindows() ? PrivateRules(file) : Mode(file, "600");

    /// <summary>Writes a file's access rules (Windows) or mode (Linux, macOS) as text.</summary>
    /// <param name="file">The file.</param>
    /// <returns>The rules in the security descriptor language, or the mode in octal.</returns>
    private static string AccessText(string file) => OperatingSystem.IsWindows() ? Access(file) : OctalText(File.GetUnixFileMode(file));

    /// <summary>Gives a file a rule of its own that denies guests to read it (Windows).</summary>
    /// <param name="file">The file.</param>
    [SupportedOSPlatform("windows")]
    private static void DenyGuests(string file)
    {
        var rules = ReadRules(file);
        rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null), FileSystemRights.Read, AccessControlType.Deny));
        new FileInfo(file).SetAccessControl(rules);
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

    /// <summary>Makes a symbolic link, or skips the test when this process may not.</summary>
    /// <param name="link">The link.</param>
    /// <param name="target">The file it leads to.</param>
    private static void LinkOrSkip(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Skip.Test("This process may not create a symbolic link: " + failure.Message);
        }
    }

    /// <summary>Makes the rules that a file inherits its own (Windows).</summary>
    /// <param name="file">The file.</param>
    [SupportedOSPlatform("windows")]
    private static void StopInheriting(string file)
    {
        var rules = ReadRules(file);
        rules.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        new FileInfo(file).SetAccessControl(rules);
    }

    /// <summary>Gives a folder rules for its user only that a new file in it does not inherit (Windows).</summary>
    /// <param name="folder">The folder.</param>
    [SupportedOSPlatform("windows")]
    private static void PassNoRulesOn(DirectoryInfo folder)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var access = new DirectorySecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        folder.SetAccessControl(access);
    }

    /// <summary>Gives a folder rules that let its user add files, but not delete one that does not allow it itself
    /// (Windows).</summary>
    /// <param name="folder">The folder.</param>
    [SupportedOSPlatform("windows")]
    private static void LetNoOneDelete(DirectoryInfo folder)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var access = new DirectorySecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.Modify, AccessControlType.Allow));
        folder.SetAccessControl(access);
    }

    /// <summary>Removes the rules for this process's user from a file's (Windows).</summary>
    /// <param name="file">The file.</param>
    [SupportedOSPlatform("windows")]
    private static void RemoveItsUser(FileInfo file)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var access = ReadRules(file.FullName);
        access.PurgeAccessRules(identity.User!);
        file.SetAccessControl(access);
    }

    /// <summary>Gives a folder a rule that lets everyone read the files in it (Windows).</summary>
    /// <param name="folder">The folder.</param>
    [SupportedOSPlatform("windows")]
    private static void LetEveryoneRead(DirectoryInfo folder)
    {
        var access = folder.GetAccessControl(AccessControlSections.Access);
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        access.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(access);
    }

    /// <summary>Gives a folder rules that let its user do everything with the files in it but set their rules, also as their owner
    /// (Windows).</summary>
    /// <param name="folder">The folder.</param>
    [SupportedOSPlatform("windows")]
    private static void LetNoOneSetRules(DirectoryInfo folder)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var access = new DirectorySecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.Modify, InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
        access.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(OwnerRights), FileSystemRights.Modify, InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
        folder.SetAccessControl(access);
    }

    /// <summary>Gives a file rules that let its user read, write and delete it, but not read its rules, also as its owner
    /// (Windows).</summary>
    /// <param name="file">The file.</param>
    [SupportedOSPlatform("windows")]
    private static void HideRules(FileInfo file)
    {
        const FileSystemRights Content = FileSystemRights.ReadData | FileSystemRights.WriteData | FileSystemRights.ReadAttributes | FileSystemRights.Delete;
        using var identity = WindowsIdentity.GetCurrent();
        var access = new FileSecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(identity.User!, Content, AccessControlType.Allow));
        access.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(OwnerRights), Content, AccessControlType.Allow));
        file.SetAccessControl(access);
    }

    /// <summary>Returns whether this process may read a file's rules (Windows).</summary>
    /// <param name="file">The file.</param>
    /// <returns><see langword="true"/> when it may.</returns>
    [SupportedOSPlatform("windows")]
    private static bool CanReadRules(string file)
    {
        try
        {
            _ = ReadRules(file);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Gives a file rules through an open handle, as accept mode does (Windows).</summary>
    /// <param name="handle">The file, open.</param>
    /// <param name="replaced">The replaced file.</param>
    /// <returns>The message of the failure, or <see langword="null"/> when the rules are set.</returns>
    [SupportedOSPlatform("windows")]
    private static string? FailureOfSet(SafeFileHandle handle, string replaced)
    {
        try
        {
            WindowsReplacementAccess.Set(handle, WindowsReplacementAccess.OwnerOnly().GetSecurityDescriptorBinaryForm(), replaced);
            return null;
        }
        catch (IOException failure)
        {
            return failure.Message;
        }
    }

    /// <summary>Returns whether a file's rules name everyone (Windows).</summary>
    /// <param name="file">The file.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    [SupportedOSPlatform("windows")]
    private static bool EveryoneReads(string file)
        => ReadRules(file).GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Any(static rule => rule.IdentityReference is SecurityIdentifier sid && sid.IsWellKnown(WellKnownSidType.WorldSid));

    /// <summary>Returns whether a file's rules name this process's user only, and none are inherited (Windows).</summary>
    /// <param name="file">The file.</param>
    /// <param name="orItsOwners">Whether they may name the owner of the file too, whoever that is.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    [SupportedOSPlatform("windows")]
    private static bool IsItsUsersOnly(string file, bool orItsOwners = false)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User;
        var rules = ReadRules(file);
        return rules.AreAccessRulesProtected
            && rules.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>()
                .All(rule => rule.IdentityReference == user || (orItsOwners && string.Equals(rule.IdentityReference.Value, OwnerRights, StringComparison.Ordinal)));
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

    /// <summary>On Linux a rewritten file keeps its access list exactly, and a file without one gets none, also in a folder
    /// whose default access list would give a new file a named user's entry.</summary>
    /// <param name="others">What other users may do: nothing, or as much as the group.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(0)]
    [Arguments(4)]
    public async Task Write_KeepsTheAccessList_Linux(int others, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip.Test("Access lists of Linux.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var withList = Path.Combine(folder, "with-list.cs");
            var withoutList = Path.Combine(folder, "without-list.cs");
            await File.WriteAllTextAsync(withList, "old", ct);
            await File.WriteAllTextAsync(withoutList, "old", ct);
            File.SetUnixFileMode(withoutList, Octal("640"));
            if (!SetLinuxList(withList, "system.posix_acl_access", user: 54321, others: (ushort)others) || !SetLinuxList(folder, "system.posix_acl_default", user: 54322))
            {
                Skip.Test("A file system without access lists.");
                return;
            }

            var kept = LinuxList(withList);
            var control = Path.Combine(folder, "control.cs");
            await File.WriteAllTextAsync(control, "new", ct);

            await AtomicFile.WriteAsync(withList, "new"u8.ToArray(), ct);
            await AtomicFile.WriteAsync(withoutList, "new"u8.ToArray(), ct);

            await Assert.That(LinuxList(control)).IsNotNull();
            await Assert.That(LinuxList(withList)).IsEqualTo(kept);
            await Assert.That(LinuxList(withoutList)).IsNull();
            await Assert.That(File.GetUnixFileMode(withoutList)).IsEqualTo(Octal("640"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Linux a file with an access list whose replacement belongs to another group is its user's only, without
    /// the list: the mode's permissions for the group are the list's mask, so a member of the old group whom the list kept
    /// out would otherwise read it as one of the other users.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_AccessListAnotherGroup_Linux(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip.Test("Access lists of Linux.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            var current = (await ExclusiveFileGate.ReadEntriesAsync([path], ct))[0].Gid;
            if (await OtherGroupAsync(current, ct) is not { } other)
            {
                Skip.Test("A user in one group only.");
                return;
            }

            await ChangeGroupAsync(path, other, ct);
            if (!SetLinuxList(path, "system.posix_acl_access", user: 54321, group: 0, others: 4))
            {
                Skip.Test("A file system without access lists.");
                return;
            }

            await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(Octal("644"));

            await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);

            await Assert.That(LinuxList(path)).IsNull();
            await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(Octal("600"));
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Linux a replacement does not have the access of a file whose list is not known, cannot be set (its bytes are
    /// not a list, as the list of another user namespace) or belongs to another group, and must be its user's only; the
    /// entries of its folder are off it. That of a file that is known to have no list has it.</summary>
    /// <param name="known">Whether the replaced file's list could be read.</param>
    /// <param name="list">The list, in hexadecimal digits, or <see langword="null"/> for none.</param>
    /// <param name="inOneGroup">Whether both files belong to one group.</param>
    /// <param name="expected">Whether the replacement has the access.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true, "010203", true, false)]
    [Arguments(true, "", false, false)]
    [Arguments(false, null, true, false)]
    [Arguments(true, null, true, true)]
    [Arguments(true, null, false, true)]
    public async Task GiveList_OrNone_Linux(bool known, string? list, bool inOneGroup, bool expected, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip.Test("Access lists of Linux.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var temp = Path.Combine(folder, "temporary.tmp");
            if (!SetLinuxList(folder, "system.posix_acl_default", user: 54322))
            {
                Skip.Test("A file system without access lists.");
                return;
            }

            await File.WriteAllTextAsync(temp, "", ct);
            var inherited = LinuxList(temp);
            using var handle = File.OpenHandle(temp, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

            var given = new UnixReplacementAccess(Octal("644"), known, list is "" ? inherited : list, Group: null).GiveListOnLinux(handle, inOneGroup);

            await Assert.That(given).IsEqualTo(expected);
            await Assert.That(inherited).IsNotNull();
            await Assert.That(LinuxList(temp)).IsNull();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Linux the list of a file that does not exist cannot be read, and a list cannot be set on or removed from a
    /// file that is not open; a replacement whose folder's entries cannot be removed is its user's only.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task AccessList_CannotBeReadOrWritten_Linux(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux())
        {
            Skip.Test("Access lists of Linux.");
            return;
        }

        using var notOpen = new SafeFileHandle(new IntPtr(-5), ownsHandle: false);
        var absent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "absent.cs");

        await Assert.That(UnixAccessLists.TryRead(absent, out var list)).IsFalse();
        await Assert.That(list).IsNull();
        await Assert.That(UnixAccessLists.TryWriteOnLinux(notOpen, "010203")).IsFalse();
        await Assert.That(UnixAccessLists.TryWriteOnLinux(notOpen, list: null)).IsFalse();
        await Assert.That(new UnixReplacementAccess(Octal("644"), ListRead: true, List: null, Group: null).GiveListOnLinux(notOpen, inOneGroup: true)).IsFalse();
    }

    /// <summary>On Linux a file on a file system without access lists, here one of <c>/proc</c>, has no list, and has none to
    /// remove.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task AccessList_FileSystemWithoutLists_Linux(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux())
        {
            Skip.Test("Access lists of Linux.");
            return;
        }

        const string OnProc = "/proc/self/comm";
        using var handle = File.OpenHandle(OnProc, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

        await Assert.That(UnixAccessLists.TryRead(OnProc, out var list)).IsTrue();
        await Assert.That(list).IsNull();
        await Assert.That(UnixAccessLists.TryWriteOnLinux(handle, list: null)).IsTrue();
        await Assert.That(UnixAccessLists.TryWriteOnLinux(handle, "010203")).IsFalse();
    }

    /// <summary>The access of a file has its permissions only, without the other bits of the mode, and its group only where
    /// that makes a difference: not when the group has the permissions of other users.</summary>
    /// <param name="mode">The file's mode, in octal.</param>
    /// <param name="permissions">Its permissions, in octal.</param>
    /// <param name="groupCounts">Whether the group makes a difference.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("640", "640", true)]
    [Arguments("4640", "640", true)]
    [Arguments("644", "644", false)]
    [Arguments("600", "600", false)]
    public async Task AccessOnUnix_GroupWhereItCounts(string mode, string permissions, bool groupCounts, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix groups.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "a.txt");
            await File.WriteAllTextAsync(path, "a", ct);
            File.SetUnixFileMode(path, Octal(mode));
            var group = (await ExclusiveFileGate.ReadEntriesAsync([path], ct))[0].Gid;

            var access = await UnixReplacementAccess.OfAsync(path, ct);

            await Assert.That(access).IsEqualTo(new UnixReplacementAccess(Octal(permissions), ListRead: true, List: null, groupCounts ? group : null));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file that this process may not open is still replaced: its group cannot be read, so the group gets only
    /// what other users had. The root user may open every file, so there the mode is kept.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_FileThatCannotBeOpened_Replaced(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix file modes.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.actual.txt");
            await File.WriteAllTextAsync(path, "old", ct);
            File.SetUnixFileMode(path, Octal("240"));

            await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);

            await Assert.That(OctalText(File.GetUnixFileMode(path))).IsEqualTo(Environment.IsPrivilegedProcess ? "240" : "200");
            File.SetUnixFileMode(path, Octal("600"));
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A link is replaced by a file with the access of the file it leads to: the group is that file's, not the
    /// link's own, so that the link's group gains nothing. The file it leads to stays as it was.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_Link_TheGroupOfItsTarget(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Unix groups.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var target = Path.Combine(folder, "target.txt");
            var link = Path.Combine(folder, "link.txt");
            await File.WriteAllTextAsync(target, "old", ct);
            File.CreateSymbolicLink(link, target);
            var current = (await ExclusiveFileGate.ReadEntriesAsync([target], ct))[0].Gid;
            if (await OtherGroupAsync(current, ct) is not { } other)
            {
                Skip.Test("A user in one group only.");
                return;
            }

            await ChangeGroupAsync(target, other, ct);
            File.SetUnixFileMode(target, Octal("640"));

            await AtomicFile.WriteAsync(link, "new"u8.ToArray(), ct);

            await Assert.That(new FileInfo(link).LinkTarget).IsNull();
            await Assert.That(OctalText(File.GetUnixFileMode(link))).IsEqualTo("600");
            await Assert.That(await File.ReadAllTextAsync(link, ct)).IsEqualTo("new");
            await Assert.That(await File.ReadAllTextAsync(target, ct)).IsEqualTo("old");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>An entry that the folder passes on to a new file lets no one read the temporary file: on Linux its mode keeps
    /// it closed, on macOS it is removed before anything is written.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_FolderEntryNotOnTheTemporaryFile(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Access lists of Linux and macOS.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            if (OperatingSystem.IsMacOS())
            {
                await RunAsync("/bin/chmod", ["+a", "everyone allow read,file_inherit", folder], ct);
            }
            else if (!SetLinuxList(folder, "system.posix_acl_default", user: 54322))
            {
                Skip.Test("A file system without access lists.");
                return;
            }

            var open = true;

            await ReplaceAsync(path, replacing: null, created: temp =>
            {
                open = OperatingSystem.IsMacOS() ? HasList(temp) : AccessText(temp) is not "600";
                return Task.CompletedTask;
            }, Move, ct);

            var control = Path.Combine(folder, "control.cs");
            await File.WriteAllTextAsync(control, "new", ct);
            await Assert.That(HasList(control)).IsTrue();
            await Assert.That(open).IsFalse();
            await Assert.That(HasList(path)).IsFalse();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        static bool HasList(string file)
        {
            if (OperatingSystem.IsMacOS())
                return MacAccessLists.AllowsAccess(file);
            return LinuxList(file) is not null;
        }
    }

    /// <summary>On macOS a rewritten file keeps its access list, and a file without one gets none, also in a folder whose
    /// inherited entry would give a new file an entry that allows reading.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_KeepsTheAccessList_MacOS(CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip.Test("Access lists of macOS.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var withList = Path.Combine(folder, "with-list.cs");
            var withoutList = Path.Combine(folder, "without-list.cs");
            await File.WriteAllTextAsync(withList, "old", ct);
            await File.WriteAllTextAsync(withoutList, "old", ct);
            await RunAsync("/bin/chmod", ["+a", "nobody allow read", withList], ct);
            await RunAsync("/bin/chmod", ["+a", "everyone allow read,file_inherit", folder], ct);
            var kept = await EntriesAsync(withList);
            var control = Path.Combine(folder, "control.cs");
            await File.WriteAllTextAsync(control, "new", ct);

            await AtomicFile.WriteAsync(withList, "new"u8.ToArray(), ct);
            await AtomicFile.WriteAsync(withoutList, "new"u8.ToArray(), ct);

            await Assert.That(MacAccessLists.AllowsAccess(control)).IsTrue();
            await Assert.That(kept).Contains("allow read");
            await Assert.That(await EntriesAsync(withList)).IsEqualTo(kept);
            await Assert.That(MacAccessLists.AllowsAccess(withoutList)).IsFalse();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        // The entries that "ls -le" lists after the file's own line.
        async Task<string> EntriesAsync(string file)
        {
            var output = await RunAsync("/bin/ls", ["-le", file], ct);
            return output[(output.IndexOf('\n', StringComparison.Ordinal) + 1)..];
        }
    }

    /// <summary>On macOS a file whose access list changes while its replacement is written keeps the new list, also when it
    /// has none by then.</summary>
    /// <param name="added">Whether it gets an entry meanwhile, or loses one.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Replace_AccessListChangedMeanwhile_MacOS(bool added, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip.Test("Access lists of macOS.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            if (!added)
                await RunAsync("/bin/chmod", ["+a", "nobody allow read", path], ct);
            var attempts = 0;

            await ReplaceAsync(path, replacing: null, created: async _ =>
            {
                if (++attempts is 1)
                    await RunAsync("/bin/chmod", added ? ["+a", "nobody allow read", path] : ["-N", path], ct);
            }, Move, ct);

            await Assert.That(attempts).IsEqualTo(2);
            await Assert.That(MacAccessLists.AllowsAccess(path)).IsEqualTo(added);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On macOS a list that cannot be read, here at the end of a link to itself, or that cannot be set or removed,
    /// here on a file that is not open, fails the write with the file and the error number; a list that is not the expected
    /// one any more is not set.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task AccessList_CannotBeReadOrWritten_MacOS(CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip.Test("Access lists of macOS.");
            return;
        }

        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            var loop = Path.Combine(folder, "loop.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            File.CreateSymbolicLink(loop, loop);
            using var notOpen = new SafeFileHandle(new IntPtr(-5), ownsHandle: false);

            await Assert.That(FailureOf(() => UnixAccessLists.TryRead(loop, out _))).StartsWith($"The access list of '{loop}' cannot be read (error ");
            await Assert.That(FailureOf(() => Copy(path, notOpen, expected: null))).StartsWith($"The access list of '{path}' cannot be copied onto its replacement (error ");
            await Assert.That(Copy(path, notOpen, "another list")).IsFalse();
            await RunAsync("/bin/chmod", ["+a", "nobody allow read", path], ct);
            await Assert.That(UnixAccessLists.TryRead(path, out var list)).IsTrue();
            await Assert.That(list).IsNotNull();
            await Assert.That(FailureOf(() => Copy(path, notOpen, list))).StartsWith($"The access list of '{path}' cannot be copied onto its replacement (error ");
            await Assert.That(Copy(path, notOpen, expected: null)).IsFalse();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        static bool Copy(string source, SafeFileHandle target, string? expected)
            => OperatingSystem.IsMacOS() && UnixAccessLists.TryCopyOnMac(source, target, expected);

        static string FailureOf(Action action)
        {
            try
            {
                action();
                return "";
            }
            catch (IOException exception)
            {
                return exception.Message;
            }
        }
    }

    /// <summary>A file system without access lists (error 45 on macOS) has no inherited entries to remove, so only a list of
    /// the replaced file's own is a failure there; every other error is one.</summary>
    /// <param name="error">The error number.</param>
    /// <param name="hasList">Whether the replaced file has a list.</param>
    /// <param name="throws">Whether the copy fails.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(45, false, false)]
    [Arguments(45, true, true)]
    [Arguments(1, false, true)]
    [Arguments(1, true, true)]
    public async Task AccessListNotSet_OnlyWithoutListsIsNoFailure(int error, bool hasList, bool throws, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Access lists of Linux and macOS.");
            return;
        }

        IOException? failure = null;
        try
        {
            UnixAccessLists.ThrowUnlessNothingToRemove("Tests.cs", error, hasList);
        }
        catch (IOException exception)
        {
            failure = exception;
        }

        await Assert.That(failure?.Message).IsEqualTo(throws ? $"The access list of 'Tests.cs' cannot be copied onto its replacement (error {error})." : null);
    }

    /// <summary>Reads a file's access list on Linux.</summary>
    /// <param name="file">The file.</param>
    /// <returns>The list, in hexadecimal digits, or <see langword="null"/> without one.</returns>
    private static string? LinuxList(string file)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException();

        return UnixAccessLists.TryRead(file, out var list) ? list : throw new IOException("The access list cannot be read: " + file);
    }

    /// <summary>Gives a file or folder (Linux) an access list with a named user's read entry: the owner with read and write,
    /// the named user with read, the group and other users as given, and a mask with read.</summary>
    /// <param name="path">The file or folder.</param>
    /// <param name="attribute"><c>system.posix_acl_access</c>, or <c>system.posix_acl_default</c> for what a folder passes
    /// on.</param>
    /// <param name="user">The named user's ID.</param>
    /// <param name="group">The group's permissions.</param>
    /// <param name="others">The permissions of other users.</param>
    /// <returns><see langword="false"/> on a file system without access lists.</returns>
    private static bool SetLinuxList(string path, string attribute, uint user, ushort group = 4, ushort others = 0)
    {
        var list = LinuxListOf(user, group, owner: 6, mask: 4, others);
        var nativePath = Marshal.StringToCoTaskMemUTF8(path);
        var name = Marshal.StringToCoTaskMemUTF8(attribute);
        try
        {
            if (SetXattr(nativePath, name, list, (nuint)list.Length, 0) is 0)
                return true;
            var error = Marshal.GetLastPInvokeError();
            return error is 95 ? false : throw new IOException("setxattr failed with error " + error);
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
            Marshal.FreeCoTaskMem(nativePath);
        }
    }

    /// <summary>Returns the bytes of an access list of Linux with a named user's read entry.</summary>
    /// <param name="user">The named user's ID.</param>
    /// <param name="group">The group's permissions.</param>
    /// <param name="owner">The owner's permissions.</param>
    /// <param name="mask">The mask: the most that the list gives to the named user and the group.</param>
    /// <param name="others">The permissions of other users.</param>
    /// <returns>The list.</returns>
    private static byte[] LinuxListOf(uint user, ushort group, ushort owner, ushort mask, ushort others)
    {
        const uint Undefined = 0xFFFFFFFF;
        var entries = new (ushort Tag, ushort Permissions, uint Id)[]
        {
            (0x01, owner, Undefined), (0x02, 4, user), (0x04, group, Undefined), (0x10, mask, Undefined), (0x20, others, Undefined),
        };
        var list = new byte[4 + (entries.Length * 8)];
        BinaryPrimitives.WriteUInt32LittleEndian(list, 2);
        for (var i = 0; i < entries.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(list.AsSpan(4 + (i * 8)), entries[i].Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(list.AsSpan(6 + (i * 8)), entries[i].Permissions);
            BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(8 + (i * 8)), entries[i].Id);
        }

        return list;
    }

    /// <summary>Sets an extended attribute of a file (Linux <c>setxattr</c>).</summary>
    /// <param name="path">The file, as a null-terminated UTF-8 string.</param>
    /// <param name="name">The attribute's name, as a null-terminated UTF-8 string.</param>
    /// <param name="value">The value.</param>
    /// <param name="size">The value's size.</param>
    /// <param name="flags">0.</param>
    /// <returns>0 on success.</returns>
    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int SetXattr(IntPtr path, IntPtr name, byte[] value, nuint size, int flags);

    /// <summary>Sets the access rules of a file as they are given, without what Windows makes of them otherwise (Windows
    /// <c>SetFileSecurityW</c>).</summary>
    /// <param name="path">The file.</param>
    /// <param name="sections">4: the access rules.</param>
    /// <param name="descriptor">The security descriptor.</param>
    /// <returns>Not 0 on success.</returns>
    [DllImport("advapi32.dll", EntryPoint = "SetFileSecurityW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetFileSecurity(string path, int sections, byte[] descriptor);

    /// <summary>Runs a program and returns what it writes.</summary>
    /// <param name="program">The program.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>Its output.</returns>
    private static async Task<string> RunAsync(string program, string[] arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return process.ExitCode is 0 ? output : throw new InvalidOperationException($"{program} {string.Join(' ', arguments)} failed with exit code {process.ExitCode}.");
    }

    /// <summary>Moves a file over another one, as accept mode does.</summary>
    /// <param name="source">The file to move.</param>
    /// <param name="target">The file it replaces.</param>
    private static void Move(string source, string target) => File.Move(source, target, overwrite: true);

    /// <summary>Reads a file's access rules.</summary>
    /// <param name="file">The file.</param>
    /// <returns>Its rules.</returns>
    [SupportedOSPlatform("windows")]
    private static FileSecurity ReadRules(string file) => new FileInfo(file).GetAccessControl(AccessControlSections.Access);

    /// <summary>Returns whether a file has an access list, also an empty one.</summary>
    /// <param name="file">The file.</param>
    /// <returns><see langword="false"/> for a file without a list, which lets everyone in.</returns>
    [SupportedOSPlatform("windows")]
    private static bool HasAccessList(string file)
        => new RawSecurityDescriptor(ReadRules(file).GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is not null;

    /// <summary>Reads a file's access rules just after another evaluation deleted it.</summary>
    /// <param name="file">The file.</param>
    /// <returns>Nothing: the read fails.</returns>
    [SupportedOSPlatform("windows")]
    private static FileSecurity ReadRulesOnceDeleted(string file)
    {
        File.Delete(file);
        return ReadRules(file);
    }

    /// <summary>Returns a file's access rules in the security descriptor language.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The rules.</returns>
    [SupportedOSPlatform("windows")]
    private static string Access(string path) => Access(ReadRules(path));

    /// <summary>Returns the access rules of an open file in the security descriptor language, also of one that is deleted
    /// meanwhile.</summary>
    /// <param name="file">The file, opened with the right to read its rules.</param>
    /// <returns>The rules.</returns>
    [SupportedOSPlatform("windows")]
    private static string Access(SafeFileHandle file)
    {
        using var stream = new FileStream(file, FileAccess.Read, bufferSize: 0);
        return Access(stream.GetAccessControl());
    }

    /// <summary>Returns access rules in the security descriptor language, without the flag <c>AI</c>: it says how a file got
    /// its inherited rules, not whom they let in, and a new file does not have it in every folder.</summary>
    /// <param name="rules">The rules.</param>
    /// <returns>The rules as text.</returns>
    [SupportedOSPlatform("windows")]
    private static string Access(FileSecurity rules)
    {
        var text = rules.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var first = text.IndexOf('(', StringComparison.Ordinal);
        return first < 0 ? text : text[..first].Replace("AI", "", StringComparison.Ordinal) + text[first..];
    }

    /// <summary>Returns a group other than a file's that this process may give the file to: another group of the user
    /// (<c>id -G</c>), or any group for the root user.</summary>
    /// <param name="current">The file's group ID.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>The group ID, or <see langword="null"/> for a user in one group only.</returns>
    private static async Task<string?> OtherGroupAsync(int current, CancellationToken ct)
    {
        if (Environment.IsPrivilegedProcess)
            return current is 54321 ? "54322" : "54321";

        var groups = await RunAsync("/usr/bin/id", ["-G"], ct);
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
        => await RunAsync(File.Exists("/bin/chgrp") ? "/bin/chgrp" : "/usr/bin/chgrp", [group, path], ct);

    /// <summary>Creates a folder for one test in the temporary folder.</summary>
    /// <returns>Its path.</returns>
    private static string CreateFolder()
        => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "atomic-file-" + Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>Reads a mode written in octal.</summary>
    /// <param name="mode">The mode, such as <c>640</c>.</param>
    /// <returns>The mode.</returns>
    private static UnixFileMode Octal(string mode) => (UnixFileMode)Convert.ToInt32(mode, 8);
}
