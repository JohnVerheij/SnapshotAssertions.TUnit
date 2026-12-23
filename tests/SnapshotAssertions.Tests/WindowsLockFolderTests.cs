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
/// Pins <see cref="WindowsLockFolder"/>: the lock folder is created for its user only, one that lets others in is made
/// private (with what it holds), and a link, a folder of another user, or one whose rules cannot be changed is refused.
/// </summary>
[Timeout(15_000)]
internal sealed class WindowsLockFolderTests
{
    /// <summary>A missing lock folder is created with the user as owner and only the user's rule, which a file in it
    /// inherits; a second check changes nothing.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Ensure_CreatesAPrivateFolder(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var root = CreateFolder();
        try
        {
            var folder = Path.Combine(root, "SnapshotAssertions");

            WindowsLockFolder.Ensure(folder);
            var file = Path.Combine(folder, "journal.txt");
            await File.WriteAllTextAsync(file, "copy", ct);
            var before = Access(folder);
            WindowsLockFolder.Ensure(folder);

            using var identity = WindowsIdentity.GetCurrent();
            var access = new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            await Assert.That(access.GetOwner(typeof(SecurityIdentifier))).IsEqualTo(identity.User!);
            await Assert.That(WindowsLockFolder.IsPrivate(access, identity.User!)).IsTrue();
            await Assert.That(OnlyUser(new FileInfo(file).GetAccessControl(), identity.User!)).IsTrue();
            await Assert.That(Access(folder)).IsEqualTo(before);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A lock folder that inherits the rules of the folder above (as one made by an earlier version in the
    /// temporary folder) is made private, and so are the files in it, also one with a rule of its own or one that does not
    /// inherit.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Ensure_MakesAnOpenFolderPrivate(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var root = CreateFolder();
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "SnapshotAssertions-user")).FullName;
            var file = Path.Combine(folder, "journal.txt");
            await File.WriteAllTextAsync(file, "copy", ct);
            var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            var ownRule = Path.Combine(folder, "own-rule.txt");
            await File.WriteAllTextAsync(ownRule, "copy", ct);
            var withRule = new FileInfo(ownRule).GetAccessControl();
            withRule.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, AccessControlType.Allow));
            new FileInfo(ownRule).SetAccessControl(withRule);
            var protectedFile = Path.Combine(folder, "protected.txt");
            await File.WriteAllTextAsync(protectedFile, "copy", ct);
            var open2 = new FileSecurity();
            open2.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            open2.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(protectedFile).SetAccessControl(open2);
            var open = new DirectoryInfo(folder).GetAccessControl();
            open.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(folder).SetAccessControl(open);
            using var identity = WindowsIdentity.GetCurrent();
            await Assert.That(WindowsLockFolder.IsPrivate(new DirectoryInfo(folder).GetAccessControl(), identity.User!)).IsFalse();

            WindowsLockFolder.Ensure(folder);

            await Assert.That(WindowsLockFolder.IsPrivate(new DirectoryInfo(folder).GetAccessControl(), identity.User!)).IsTrue();
            await Assert.That(OnlyUser(new FileInfo(file).GetAccessControl(), identity.User!)).IsTrue();
            await Assert.That(OnlyUser(new FileInfo(ownRule).GetAccessControl(), identity.User!)).IsTrue();
            await Assert.That(OnlyUser(new FileInfo(protectedFile).GetAccessControl(), identity.User!)).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A junction in place of the lock folder is refused, and nothing is changed where it points.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Ensure_Junction_Refused(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Junctions of Windows.");
            return;
        }

        var root = CreateFolder();
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
            var link = Path.Combine(root, "SnapshotAssertions");
            await MakeJunctionAsync(link, target, ct);
            var before = Access(target);

            var exception = await Assert.That(() =>
                {
                    if (OperatingSystem.IsWindows())
                        WindowsLockFolder.Ensure(link);
                }).Throws<IOException>();

            await Assert.That(exception!.Message).Contains("is a link (a junction or a symbolic link)");
            await Assert.That(Access(target)).IsEqualTo(before);
        }
        finally
        {
            // The junction alone: deleting it with what it points to would empty the folder first.
            if (Directory.Exists(Path.Combine(root, "SnapshotAssertions")))
                Directory.Delete(Path.Combine(root, "SnapshotAssertions"));
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The lock folder under a junction is used by its final path, which a later change of the junction does not
    /// lead elsewhere.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Resolve_UnderAJunction_FinalPath(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Junctions of Windows.");
            return;
        }

        var root = CreateFolder();
        var link = Path.Combine(root, "linked");
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            await MakeJunctionAsync(link, target, ct);

            var resolved = await ExclusiveFileGate.FinalLockFolderAsync([Path.Combine(link, "SnapshotAssertions")], static () => throw new InvalidOperationException("Not needed."), ct);

            await Assert.That(resolved).IsEqualTo(WindowsFinalPath.Of(Path.Combine(target, "SnapshotAssertions")));
            using var identity = WindowsIdentity.GetCurrent();
            await Assert.That(WindowsLockFolder.IsPrivate(new DirectoryInfo(resolved).GetAccessControl(), identity.User!)).IsTrue();
        }
        finally
        {
            // The junction alone: deleting it with what it points to would empty the folder first.
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A lock folder that lets others in and whose rules cannot be changed (the change does nothing, or is
    /// refused) is refused.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Ensure_CannotBeMadePrivate_Refused(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var root = CreateFolder();
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "SnapshotAssertions-user")).FullName;

            var ignored = await Assert.That(() =>
                {
                    if (OperatingSystem.IsWindows())
                        WindowsLockFolder.Ensure(folder, static (_, _) => { });
                }).Throws<IOException>();
            var denied = await Assert.That(() =>
                {
                    if (OperatingSystem.IsWindows())
                        WindowsLockFolder.Ensure(folder, static (_, _) => throw new UnauthorizedAccessException("denied"));
                }).Throws<IOException>();

            await Assert.That(ignored!.Message).Contains("lets other users in, and its access rules cannot be changed");
            await Assert.That(denied!.InnerException).IsTypeOf<UnauthorizedAccessException>();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A repair that stops because the folder's rules cannot be changed has closed every file in it and opened none,
    /// also not one that was closed before; the next check repairs the rest, and the files then inherit the folder's rules.</summary>
    /// <param name="refused">Whether the change is refused, or has no effect.</param>
    /// <param name="ct">The test's token.</param>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Ensure_RepairStops_NextCheckFinishesIt(bool refused, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var root = CreateFolder();
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User!;
            var directory = Directory.CreateDirectory(Path.Combine(root, "SnapshotAssertions-user"));
            var security = directory.GetAccessControl(AccessControlSections.Access);
            security.AddAccessRule(EveryoneRead(InheritanceFlags.ObjectInherit));
            directory.SetAccessControl(security);
            var closed = new FileInfo(Path.Combine(directory.FullName, "closed.txt"));
            var inheriting = new FileInfo(Path.Combine(directory.FullName, "inheriting.txt"));
            var open = new FileInfo(Path.Combine(directory.FullName, "open.txt"));
            FileInfo[] files = [closed, inheriting, open];
            foreach (var file in files)
                await File.WriteAllTextAsync(file.FullName, "copy", ct);
            closed.SetAccessControl(WindowsReplacementAccess.OwnerOnly());
            var everyone = open.GetAccessControl(AccessControlSections.Access);
            everyone.AddAccessRule(EveryoneRead(InheritanceFlags.None));
            open.SetAccessControl(everyone);
            await Assert.That(ClosedFiles()).IsEqualTo("closed.txt");

            await Assert.That(() =>
                {
                    if (OperatingSystem.IsWindows())
                    {
                        WindowsLockFolder.Ensure(directory.FullName, (_, _) =>
                        {
                            if (refused)
                                throw new UnauthorizedAccessException("denied");
                        });
                    }
                }).Throws<IOException>();

            await Assert.That(ClosedFiles()).IsEqualTo("closed.txt inheriting.txt open.txt");
            await Assert.That(WindowsLockFolder.IsPrivate(directory.GetAccessControl(), user)).IsFalse();

            WindowsLockFolder.Ensure(directory.FullName);

            await Assert.That(ClosedFiles()).IsEqualTo("closed.txt inheriting.txt open.txt");
            await Assert.That(files.Any(static file => OperatingSystem.IsWindows() && file.GetAccessControl().AreAccessRulesProtected)).IsFalse();
            await Assert.That(WindowsLockFolder.IsPrivate(directory.GetAccessControl(), user)).IsTrue();

            string ClosedFiles() => string.Join(' ', files.Where(file => OperatingSystem.IsWindows() && OnlyUser(file.GetAccessControl(), user)).Select(static file => file.Name));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        [SupportedOSPlatform("windows")]
        static FileSystemAccessRule EveryoneRead(InheritanceFlags inheritance)
            => new(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, inheritance, PropagationFlags.None, AccessControlType.Allow);
    }

    /// <summary>A repair closes the files before it changes the folder, so that a private folder never holds a file that a
    /// stopped repair left open. A file that is added meanwhile is closed too, and one that is gone does not stop it.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Ensure_ClosesTheFilesFirst(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        var root = CreateFolder();
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "SnapshotAssertions-user")).FullName;
            var file = new FileInfo(Path.Combine(folder, "journal.txt"));
            var added = new FileInfo(Path.Combine(folder, "added-meanwhile.txt"));
            WriteOpenFile(file);
            using var identity = WindowsIdentity.GetCurrent();
            var closedFirst = false;

            WindowsLockFolder.Ensure(folder, (directory, access) =>
            {
                if (OperatingSystem.IsWindows())
                {
                    closedFirst = OnlyUser(file.GetAccessControl(), identity.User!);
                    WriteOpenFile(added);
                    directory.SetAccessControl(access);
                }
            });

            WindowsLockFolder.SetAccess(new FileInfo(Path.Combine(folder, "gone.txt")), WindowsReplacementAccess.OwnerOnly());

            await Assert.That(closedFirst).IsTrue();
            await Assert.That(WindowsLockFolder.IsPrivate(new DirectoryInfo(folder).GetAccessControl(), identity.User!)).IsTrue();
            await Assert.That(OnlyUser(file.GetAccessControl(), identity.User!)).IsTrue();
            await Assert.That(OnlyUser(added.GetAccessControl(), identity.User!)).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        [SupportedOSPlatform("windows")]
        static void WriteOpenFile(FileInfo file)
        {
            File.WriteAllText(file.FullName, "copy");
            var open = file.GetAccessControl();
            var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            open.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, AccessControlType.Allow));
            file.SetAccessControl(open);
        }
    }

    /// <summary>While the lock folder is pinned, neither it nor the folder above it can be renamed, and files can still be
    /// written in it; once the pin is released both can. A folder that does not exist cannot be pinned.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Pin_KeepsThePathInPlace(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Handles of Windows.");
            return;
        }

        var root = CreateFolder();
        try
        {
            var parent = Directory.CreateDirectory(Path.Combine(root, "parent")).FullName;
            var folder = Directory.CreateDirectory(Path.Combine(parent, "SnapshotAssertions")).FullName;

            using (WindowsLockFolder.Pin(folder))
            {
                await Assert.That(() => Directory.Move(folder, folder + "-moved")).Throws<IOException>();
                await Assert.That(() => Directory.Move(parent, parent + "-moved")).Throws<IOException>();
                await File.WriteAllTextAsync(Path.Combine(folder, "journal.txt"), "copy", ct);
            }

            Directory.Move(parent, parent + "-moved");
            await Assert.That(File.Exists(Path.Combine(parent + "-moved", "SnapshotAssertions", "journal.txt"))).IsTrue();
            var missing = await Assert.That(() =>
                {
                    if (OperatingSystem.IsWindows())
                        WindowsLockFolder.Pin(Path.Combine(root, "absent")).Dispose();
                }).Throws<IOException>();
            await Assert.That(missing!.Message).Contains("cannot be opened");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>While accept mode runs in the lock folder, the folder is pinned: no one can open it for deletion, which a
    /// rename needs.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Run_PinsTheLockFolder(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Handles of Windows.");
            return;
        }

        const uint Delete = 0x00010000;
        const uint ShareAll = 0x1 | 0x2 | 0x4;
        var folder = await ExclusiveFileGate.LockFolderAsync(ct);

        var opened = await ExclusiveFileGate.RunAsync(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "Tests.cs"),
            file =>
            {
                if (!OperatingSystem.IsWindows())
                    return Task.FromResult(true);

                var handle = WindowsFinalPath.Open(folder, Delete, ShareAll);
                if (handle == WindowsNativeMethods.InvalidHandle)
                    return Task.FromResult(false);
                _ = WindowsNativeMethods.CloseHandle(handle);
                return Task.FromResult(true);
            },
            ct);

        await Assert.That(opened).IsFalse();
    }

    /// <summary>A link, a folder of another owner, a folder without an owner and a folder on a file system without access
    /// rules (which shows Everyone as the owner) are not the user's own.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task ForeignFolderProblem_LinkOrOtherOwner(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Security identifiers of Windows.");
            return;
        }

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        await Assert.That(WindowsLockFolder.ForeignFolderProblem("locks", isLink: false, user, user)).IsNull();
        await Assert.That(WindowsLockFolder.ForeignFolderProblem("locks", isLink: true, user, user)).Contains("is a link");
        await Assert.That(WindowsLockFolder.ForeignFolderProblem("locks", isLink: false, administrators, user)).Contains("belongs to another user");
        await Assert.That(WindowsLockFolder.ForeignFolderProblem("locks", isLink: false, null, user)).Contains("belongs to another user");
        await Assert.That(WindowsLockFolder.ForeignFolderProblem("locks", isLink: false, new SecurityIdentifier(WellKnownSidType.WorldSid, null), user))
            .Contains("on a file system without access rules (such as FAT or exFAT)");
    }

    /// <summary>Only protected rules that allow nothing to anyone but the user are private: a rule that denies is fine; a
    /// rule for another, also one that only the folder's content inherits, and inherited rules are not.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task IsPrivate_OnlyTheUserAllowed(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Access rules of Windows.");
            return;
        }

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

        var own = WindowsLockFolder.PrivateAccess(user, withOwner: false);
        var denying = WindowsLockFolder.PrivateAccess(user, withOwner: false);
        denying.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Write, AccessControlType.Deny));
        var other = WindowsLockFolder.PrivateAccess(user, withOwner: false);
        other.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, AccessControlType.Allow));
        var inheritOnly = WindowsLockFolder.PrivateAccess(user, withOwner: false);
        inheritOnly.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
        var inheriting = WindowsLockFolder.PrivateAccess(user, withOwner: false);
        inheriting.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);

        await Assert.That(WindowsLockFolder.IsPrivate(own, user)).IsTrue();
        await Assert.That(WindowsLockFolder.IsPrivate(denying, user)).IsTrue();
        await Assert.That(WindowsLockFolder.IsPrivate(other, user)).IsFalse();
        await Assert.That(WindowsLockFolder.IsPrivate(inheritOnly, user)).IsFalse();
        await Assert.That(WindowsLockFolder.IsPrivate(inheriting, user)).IsFalse();
    }

    /// <summary>Returns whether rules allow nothing to anyone but the user.</summary>
    /// <param name="access">The rules.</param>
    /// <param name="user">The user.</param>
    /// <returns><see langword="true"/> when only the user is allowed.</returns>
    [SupportedOSPlatform("windows")]
    private static bool OnlyUser(FileSystemSecurity access, SecurityIdentifier user)
        => access.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .All(rule => rule.AccessControlType is AccessControlType.Deny || user.Equals(rule.IdentityReference));

    /// <summary>Returns a folder's access rules in the security descriptor language.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The rules.</returns>
    [SupportedOSPlatform("windows")]
    private static string Access(string folder)
        => new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    /// <summary>Makes a junction (<c>mklink /J</c>), which needs no administrator rights.</summary>
    /// <param name="link">The junction.</param>
    /// <param name="target">The folder it points to.</param>
    /// <param name="ct">The test's token.</param>
    /// <returns>A task that completes when the junction is made.</returns>
    private static async Task MakeJunctionAsync(string link, string target, CancellationToken ct)
    {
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
        => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "windows-lock-folder-" + Guid.NewGuid().ToString("N"))).FullName;
}
