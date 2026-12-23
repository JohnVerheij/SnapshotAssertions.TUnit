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

            var access = WindowsReplacementAccess.AccessOf(path, static _ => throw new UnauthorizedAccessException("denied"));

            await Assert.That(WindowsReplacementAccess.AccessOf(path, static _ => throw new IOException("read"))?.AreAccessRulesProtected).IsTrue();
            await Assert.That(access).IsNotNull();
            await Assert.That(access!.AreAccessRulesProtected).IsTrue();
            var rule = access.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Single();
            await Assert.That(rule.IdentityReference).IsEqualTo(identity.User!);
            await Assert.That(rule.FileSystemRights).IsEqualTo(FileSystemRights.FullControl);
            await Assert.That(rule.AccessControlType).IsEqualTo(AccessControlType.Allow);
            await Assert.That(WindowsReplacementAccess.AccessOf(Path.Combine(folder, "absent.cs"), static _ => throw new InvalidOperationException("read"))).IsNull();
            await Assert.That(WindowsReplacementAccess.AccessOf(path, static _ => throw new InvalidOperationException("Method failed with unexpected error code 1."))).IsNull();
            await Assert.That(WindowsReplacementAccess.AccessOf(path, static _ => throw new NotSupportedException("no rules"))).IsNull();
            await Assert.That(WindowsReplacementAccess.AccessOf(path, ReadRules)?.AreAccessRulesProtected).IsFalse();
            await Assert.That(WindowsReplacementAccess.AccessOf(path, ReadRulesOnceDeleted)).IsNull();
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

            await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, replacing: null, created: temp =>
            {
                whileWritten = OperatingSystem.IsWindows() ? Access(temp) : OctalText(File.GetUnixFileMode(temp));
                return Task.CompletedTask;
            }, Move, ct);

            await Assert.That(whileWritten).IsEqualTo(OperatingSystem.IsWindows() ? before : "600");
            await Assert.That(OperatingSystem.IsWindows() ? Access(path) : OctalText(File.GetUnixFileMode(path))).IsEqualTo(before);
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

            var exception = await Assert.That(async () => await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, read,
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

            var exception = await Assert.That(async () => await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, read, created: null, move: (_, target) =>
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

            await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, "old"u8.ToArray(), created: null, move: (source, target) =>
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
    /// folder's rule for others does not open the replacement.</summary>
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
            var security = open.GetAccessControl(AccessControlSections.Access);
            var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            security.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            open.SetAccessControl(security);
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

            var openBeforeWritten = true;
            await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, replacing: null, created: temporary =>
            {
                openBeforeWritten = OperatingSystem.IsWindows() && EveryoneReads(temporary);
                return Task.CompletedTask;
            }, Move, ct);

            await Assert.That(openBeforeWritten).IsFalse();
            var control = Path.Combine(open.FullName, "control.cs");
            await File.WriteAllTextAsync(control, "new", ct);
            await Assert.That(Rules(control)).Contains(everyone.Value, StringComparison.Ordinal);
            await Assert.That(Rules(path)).IsEqualTo(before);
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
    /// keeps the new access: the replacement gets the access that the file has just before each attempt.</summary>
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

            await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, replacing: "old"u8.ToArray(), created: _ =>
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

        static string Close(string file) => OperatingSystem.IsWindows() ? PrivateRules(file) : Mode(file, "600");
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

            var openAtAttempts = new List<bool>();
            await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, replacing: "old"u8.ToArray(), created: null, move: (source, target) =>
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

    /// <summary>On Windows a replacement inherits its rules as the file it replaces does, also when the folder's change
    /// meanwhile; when that file no longer inherits, the replacement does not either.</summary>
    /// <param name="change">What changes meanwhile: nothing, the folder's rules, or that the file no longer inherits (and then
    /// has the same rules of its own), in a folder that passes rules on or in one that passes none on.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("nothing")]
    [Arguments("folder")]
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

            await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, replacing: null, created: _ =>
            {
                if (OperatingSystem.IsWindows() && cut)
                    StopInheriting(path);
                if (OperatingSystem.IsWindows() && folderChanges)
                    LetEveryoneRead(new DirectoryInfo(folder));
                return Task.CompletedTask;
            }, Move, ct);

            await Assert.That(ReadRules(path).AreAccessRulesProtected).IsEqualTo(cut);
            await Assert.That(EveryoneReads(path)).IsEqualTo(folderChanges);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file without an access list, which lets everyone in, is replaced by one without a list.</summary>
    /// <param name="rules">The file's access rules.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("D:NO_ACCESS_CONTROL")]
    [Arguments("D:PNO_ACCESS_CONTROL")]
    public async Task Write_NoAccessList_Kept(string rules, CancellationToken ct)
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
            var access = new FileSecurity();
            access.SetSecurityDescriptorSddlForm(rules, AccessControlSections.Access);
            new FileInfo(path).SetAccessControl(access);
            await Assert.That(HasAccessList(path)).IsFalse();

            await AtomicFile.WriteAsync(path, "new"u8.ToArray(), ct);

            await Assert.That(HasAccessList(path)).IsFalse();
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
            await Assert.That(Directory.GetFiles(folder)).Count().IsEqualTo(1);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file that another evaluation deletes while its replacement is written gets that replacement with the access
    /// it had.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Replace_FileDeletedMeanwhile_KeepsItsAccess(CancellationToken ct)
    {
        var folder = CreateFolder();
        try
        {
            var path = Path.Combine(folder, "Tests.cs");
            await File.WriteAllTextAsync(path, "old", ct);
            var before = OperatingSystem.IsWindows() ? PrivateRules(path) : Mode(path, "640");

            await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, replacing: null, created: _ =>
            {
                File.Delete(path);
                return Task.CompletedTask;
            }, Move, ct);

            await Assert.That(OperatingSystem.IsWindows() ? Access(path) : OctalText(File.GetUnixFileMode(path))).IsEqualTo(before);
            await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo("new");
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

            var hadList = false;
            string? whileWritten = null;
            await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, replacing: null, created: temp =>
            {
                hadList = LinuxList(temp) is not null;
                whileWritten = OperatingSystem.IsWindows() ? null : OctalText(File.GetUnixFileMode(temp));
                RemoveList(path);
                return Task.CompletedTask;
            }, Move, ct);

            await Assert.That(hadList).IsTrue();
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

    /// <summary>Returns whether a file's rules name everyone (Windows).</summary>
    /// <param name="file">The file.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    [SupportedOSPlatform("windows")]
    private static bool EveryoneReads(string file)
        => ReadRules(file).GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Any(static rule => rule.IdentityReference is SecurityIdentifier sid && sid.IsWellKnown(WellKnownSidType.WorldSid));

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
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Write_KeepsTheAccessList_Linux(CancellationToken ct)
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
            if (!SetLinuxList(withList, "system.posix_acl_access", user: 54321) || !SetLinuxList(folder, "system.posix_acl_default", user: 54322))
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
            await Assert.That(LinuxList(withList)).IsEquivalentTo(kept!);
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

    /// <summary>A file's access list and mode are taken from one moment on Linux, also when they change between the reads. The
    /// mode of a file with a list comes from the list, so that a mode of another moment cannot open one of its entries, and is
    /// not read. A file without a list does not get the mode of one that came and went. A file that is deleted meanwhile has
    /// no access.</summary>
    /// <param name="lists">What each read of the list gives: a list as the permissions of its owner, mask and other users,
    /// <c>-</c> for none, <c>x</c> for bytes that are no list, or <c>?</c> when it cannot be read.</param>
    /// <param name="modes">What each read of the mode gives, in octal, or <c>gone</c>.</param>
    /// <param name="expected">The list and the mode, or <c>gone</c>.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("640", "", "640 640")]
    [Arguments("751", "", "751 751")]
    [Arguments("- 640", "660", "640 640")]
    [Arguments("? 640", "660", "640 640")]
    [Arguments("- -", "644 644", "- 644")]
    [Arguments("- - -", "664 644 644", "- 644")]
    [Arguments("? ?", "644 644", "? 644")]
    [Arguments("? - -", "644 644 644", "- 644")]
    [Arguments("x x", "644 644", "? 644")]
    [Arguments("-", "gone", "gone")]
    [Arguments("- ?", "644 gone", "gone")]
    public async Task ListAndMode_OfOneMoment_Linux(string lists, string modes, string expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux())
        {
            Skip.Test("Access lists of Linux.");
            return;
        }

        var listReads = new Queue<string>(lists.Split(' '));
        var modeReads = new Queue<string>(modes.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        var access = AtomicFile.ListAndMode("Test.cs", ReadList, ReadMode, ct);

        await Assert.That(access is { } found ? $"{ListText(found)} {OctalText(found.Mode)}" : "gone").IsEqualTo(expected);
        await Assert.That(listReads).IsEmpty();
        await Assert.That(modeReads).IsEmpty();

        (bool Read, byte[]? List) ReadList()
            => listReads.Dequeue() switch
            {
                "?" => (false, null),
                "-" => (true, null),
                "x" => (true, "no list"u8.ToArray()),
                var list => (true, LinuxListOf(user: 54321, group: 7, owner: Digit(list, 0), mask: Digit(list, 1), others: Digit(list, 2))),
            };

        static ushort Digit(string permissions, int index) => (ushort)(permissions[index] - '0');

        UnixFileMode? ReadMode() => modeReads.Dequeue() is var mode and not "gone" ? Octal(mode) : null;

        static string ListText(AtomicFile.UnixAccess access) => access switch
        {
            { ListRead: false } => "?",
            { List: { } list } => $"{list[6]}{list[30]}{list[38]}",
            _ => "-",
        };
    }

    /// <summary>On macOS a file's access list is copied until the file has one mode before and after it, so that both are of
    /// one moment. The replacement of a file that is deleted meanwhile, whose list can no longer be read, is its owner's
    /// only.</summary>
    /// <param name="modes">What each read of the mode after a copy gives, in octal, or <c>gone</c>; it was 644 before the
    /// first.</param>
    /// <param name="expected">The mode.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments("644", "644")]
    [Arguments("600 600", "600")]
    [Arguments("600 644 644", "644")]
    [Arguments("gone", "600")]
    [Arguments("640 gone", "600")]
    public async Task ModeAroundCopy_OfOneMoment(string modes, string expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var reads = new Queue<string>(modes.Split(' '));
        var copies = 0;

        var mode = AtomicFile.ModeAroundCopy("Test.cs", Octal("644"), () => copies++, () => reads.Dequeue() is var read and not "gone" ? Octal(read) : null, ct);

        await Assert.That(OctalText(mode)).IsEqualTo(expected);
        await Assert.That(reads).IsEmpty();
        await Assert.That(copies).IsEqualTo(modes.Split(' ').Length);
    }

    /// <summary>A file whose mode is another one each time it is read is not replaced: the reads of its access on Linux and
    /// macOS stop with the message for a file that changes meanwhile, or as soon as the test is canceled.</summary>
    /// <param name="onLinux">Whether to read the access as on Linux, or as on macOS.</param>
    /// <param name="canceledAt">The read of the mode that cancels, or 0 for none.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true, 0)]
    [Arguments(true, 3)]
    [Arguments(true, AtomicFile.MaxAccessRounds)]
    [Arguments(false, 0)]
    [Arguments(false, 3)]
    [Arguments(false, AtomicFile.MaxAccessRounds)]
    public async Task Access_ThatKeepsChanging_IsNotCopied(bool onLinux, int canceledAt, CancellationToken ct)
    {
        if (onLinux && !OperatingSystem.IsLinux())
        {
            Skip.Test("Access lists of Linux.");
            return;
        }

        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reads = 0;

        if (canceledAt is 0)
            await Assert.That(ReadAccess).Throws<IOException>().WithMessageContaining("The file 'Test.cs' changed while accept mode was writing it", StringComparison.Ordinal);
        else
            await Assert.That(ReadAccess).Throws<OperationCanceledException>();

        await Assert.That(reads).IsEqualTo(canceledAt is 0 ? AtomicFile.MaxAccessRounds : canceledAt);

        void ReadAccess()
        {
            if (OperatingSystem.IsLinux() && onLinux)
                _ = AtomicFile.ListAndMode("Test.cs", static () => (true, null), ReadMode, canceled.Token);
            else
                _ = AtomicFile.ModeAroundCopy("Test.cs", Octal("644"), static () => { }, ReadMode, canceled.Token);
        }

        UnixFileMode? ReadMode()
        {
            if (++reads == canceledAt)
                canceled.Cancel();
            return Octal(reads % 2 is 0 ? "644" : "640");
        }
    }

    /// <summary>On Linux the mode that is read from a file's access list is the one the system gives.</summary>
    /// <param name="mode">The mode to set on the file with the list, in octal, or <see langword="null"/> for none.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(null)]
    [Arguments("600")]
    [Arguments("421")]
    [Arguments("777")]
    public async Task ModeOnLinux_IsTheModeOfTheFile(string? mode, CancellationToken ct)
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
            if (!SetLinuxList(path, "system.posix_acl_access", user: 54321, others: 1))
            {
                Skip.Test("A file system without access lists.");
                return;
            }

            if (mode is not null)
                File.SetUnixFileMode(path, Octal(mode));

            var ofTheList = UnixAccessLists.ModeOnLinux(LinuxList(path)!);

            await Assert.That(ofTheList).IsEqualTo(File.GetUnixFileMode(path));
            await Assert.That(OctalText(ofTheList!.Value)).IsEqualTo(mode ?? "641");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Linux the access list lets no one in from the moment it is set: only the mode that the temporary file gets
    /// once it is written opens it, and makes it the replaced file's list exactly.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task CopyAccess_ListClosedUntilTheModeIsSet_Linux(CancellationToken ct)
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
            var temp = Path.Combine(folder, "temporary.tmp");
            await File.WriteAllTextAsync(path, "old", ct);
            await File.WriteAllTextAsync(temp, "", ct);
            if (!SetLinuxList(path, "system.posix_acl_access", user: 54321, others: 4))
            {
                Skip.Test("A file system without access lists.");
                return;
            }

            var list = LinuxList(path)!;
            using var handle = File.OpenHandle(temp, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

            var mode = await AtomicFile.CopyAccessOnLinuxAsync(path, temp, handle, new AtomicFile.UnixAccess(File.GetUnixFileMode(path), ListRead: true, list), ct);
            var untilWritten = File.GetUnixFileMode(temp);
            var hasList = LinuxList(temp) is not null;
            File.SetUnixFileMode(handle, mode);

            await Assert.That(OctalText(untilWritten)).IsEqualTo("600");
            await Assert.That(hasList).IsTrue();
            await Assert.That(OctalText(mode)).IsEqualTo("644");
            await Assert.That(Convert.ToHexString(LinuxList(temp)!)).IsEqualTo(Convert.ToHexString(list));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>On Linux a replacement whose access list is not known or cannot be set (its bytes are not a list, as the list
    /// of another user namespace) is its user's only, without the entries of its folder; one of a file that is known to have
    /// no list keeps the mode.</summary>
    /// <param name="known">Whether the replaced file's list could be read.</param>
    /// <param name="hasList">Whether it has a list.</param>
    /// <param name="expected">The replacement's mode, in octal.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true, true, "600")]
    [Arguments(false, false, "600")]
    [Arguments(true, false, "644")]
    public async Task CopyAccess_ListCannotBeCopied_Linux(bool known, bool hasList, string expected, CancellationToken ct)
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
            var temp = Path.Combine(folder, "temporary.tmp");
            await File.WriteAllTextAsync(path, "old", ct);
            if (!SetLinuxList(folder, "system.posix_acl_default", user: 54322))
            {
                Skip.Test("A file system without access lists.");
                return;
            }

            await File.WriteAllTextAsync(temp, "", ct);
            var inherited = LinuxList(temp);
            using var handle = File.OpenHandle(temp, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

            var mode = await AtomicFile.CopyAccessOnLinuxAsync(path, temp, handle, new AtomicFile.UnixAccess(Octal("644"), known, hasList ? [1, 2, 3] : null), ct);

            await Assert.That(OctalText(mode)).IsEqualTo(expected);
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

        await Assert.That(UnixAccessLists.TryReadOnLinux(absent, out var list)).IsFalse();
        await Assert.That(list).IsNull();
        await Assert.That(UnixAccessLists.TryWriteOnLinux(notOpen, [1, 2, 3])).IsFalse();
        await Assert.That(UnixAccessLists.TryWriteOnLinux(notOpen, list: null)).IsFalse();
        await Assert.That(OctalText(await AtomicFile.CopyAccessOnLinuxAsync(absent, absent, notOpen, new AtomicFile.UnixAccess(Octal("644"), ListRead: true, List: null), ct))).IsEqualTo("600");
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

        await Assert.That(UnixAccessLists.TryReadOnLinux(OnProc, out var list)).IsTrue();
        await Assert.That(list).IsNull();
        await Assert.That(UnixAccessLists.TryWriteOnLinux(handle, list: null)).IsTrue();
        await Assert.That(UnixAccessLists.TryWriteOnLinux(handle, [1, 2, 3])).IsFalse();
    }

    /// <summary>A file whose group cannot be read, as another evaluation deleted it, does not count as one of the
    /// replacement's group, so that its replacement gets the narrowed mode; nor does one whose mode changed since it was
    /// read, as its group can have changed with it. One in the same folder with those permissions does.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task InOneGroup_FileGoneOrChanged_IsNot(CancellationToken ct)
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
            var other = Path.Combine(folder, "b.txt");
            await File.WriteAllTextAsync(path, "a", ct);
            await File.WriteAllTextAsync(other, "b", ct);

            File.SetUnixFileMode(path, Octal("640"));

            await Assert.That(await AtomicFile.InOneGroupAsync(path, other, Octal("640"), ct)).IsTrue();
            await Assert.That(await AtomicFile.InOneGroupAsync(path, other, Octal("660"), ct)).IsFalse();
            File.SetUnixFileMode(path, Octal("640") | UnixFileMode.SetUser);
            await Assert.That(await AtomicFile.InOneGroupAsync(path, other, Octal("640"), ct)).IsTrue();
            await Assert.That(await AtomicFile.InOneGroupAsync(Path.Combine(folder, "absent.txt"), other, Octal("640"), ct)).IsFalse();
            await Assert.That(await AtomicFile.InOneGroupAsync(Path.Combine(folder, "absent", "a.txt"), other, Octal("640"), ct)).IsFalse();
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

    /// <summary>On Linux and macOS an entry that the folder passes on to a new file is off the temporary file before
    /// anything is written to it.</summary>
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

            bool? passedOn = null;

            await AtomicFile.ReplaceAsync(path, "new"u8.ToArray(), keepAccess: true, replacing: null, created: temp =>
            {
                passedOn = HasList(temp);
                return Task.CompletedTask;
            }, Move, ct);

            var control = Path.Combine(folder, "control.cs");
            await File.WriteAllTextAsync(control, "new", ct);
            await Assert.That(HasList(control)).IsTrue();
            await Assert.That(passedOn).IsFalse();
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

    /// <summary>On macOS a list that cannot be read, here at the end of a link to itself, or that cannot be set, here on a
    /// file that is not open, fails the write with the file and the error number.</summary>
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

            await Assert.That(CopyFailure(loop, notOpen)).StartsWith($"The access list of '{loop}' cannot be read (error ");
            await Assert.That(CopyFailure(path, notOpen)).StartsWith($"The access list of '{path}' cannot be copied onto its replacement (error ");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        [SupportedOSPlatform("macos")]
        static string CopyFailure(string source, SafeFileHandle target)
        {
            try
            {
                UnixAccessLists.CopyOnMac(source, target);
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
    /// <returns>The list, or <see langword="null"/> without one.</returns>
    private static byte[]? LinuxList(string file)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException();

        return UnixAccessLists.TryReadOnLinux(file, out var list) ? list : throw new IOException("The access list cannot be read: " + file);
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
