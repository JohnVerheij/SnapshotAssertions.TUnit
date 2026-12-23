using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SnapshotAssertions;

/// <summary>
/// The access rules of a file on Windows that accept mode replaces, for the temporary file that replaces it. That gets the
/// same rules, with the same one first where two of them differ on a user, and the ones that the replaced file inherits stay
/// inherited, also when its folder passes on others (it was moved there): a later change of the folder's rules reaches the
/// replacement as it would have reached the file. Only for a link, whose target can inherit its rules in another folder, they
/// become rules of the replacement's own.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsReplacementAccess
{
    /// <summary>The rules, as text, of a file on a file system where they cannot be read.</summary>
    internal const string NoRules = "none";

    /// <summary><c>DACL_SECURITY_INFORMATION</c>: the part of a security descriptor with the access rules.</summary>
    private const int AccessRules = 4;

    /// <summary>The refusal for a file whose rules its replacement cannot get, with <c>{0}</c> for the file.</summary>
    private static readonly CompositeFormat RulesCannotBeKept = CompositeFormat.Parse("The access rules of '{0}' cannot be kept: its folder does not let this user give a new file other rules than the folder's. Nothing was written.");

    /// <summary>The file to replace.</summary>
    private readonly string _path;

    /// <summary>The temporary file.</summary>
    private readonly string _temporaryPath;

    /// <summary>Whether the temporary file gets the rules of the file to replace, or keeps those of a new file.</summary>
    private readonly bool _keep;

    /// <summary>The rules of the file to replace, or <see langword="null"/> when it has none to keep.</summary>
    private readonly FileSecurity? _rules;

    /// <summary>These rules as text (<see cref="TextOf"/>).</summary>
    private readonly string? _replaced;

    /// <summary>Why the temporary file could not be created with rules of its own, or <see langword="null"/>.</summary>
    private UnauthorizedAccessException? _denied;

    /// <summary>The rules that the temporary file got, as text, or <see langword="null"/> before that.</summary>
    private string? _given;

    /// <summary>Reads the rules of the file to replace.</summary>
    /// <param name="path">The file to replace.</param>
    /// <param name="temporaryPath">The path of the temporary file, which does not exist yet.</param>
    /// <param name="keep">Whether the temporary file gets these rules. Otherwise nothing is read: it is a new file.</param>
    internal WindowsReplacementAccess(string path, string temporaryPath, bool keep)
    {
        _path = path;
        _temporaryPath = temporaryPath;
        _keep = keep;
        if (!keep)
            return;

        _rules = AccessOf(path, ReadAccess, out var exists);
        _replaced = TextOf(_rules, exists);
    }

    /// <summary>Whether there was a file to replace when its rules were read.</summary>
    internal bool FileExists => _replaced is not null;

    /// <summary>Whether the temporary file has the rules of its folder, as it could not be created with rules of its own.</summary>
    internal bool HasRulesOfFolder => _denied is not null;

    /// <summary>Creates the temporary file for its user only, or with the rules of its folder when there are none to give. Also
    /// with those when the folder lets no one give a file rules of its own, as on a file server that passes on a rule for the
    /// owner of a file (<c>OWNER RIGHTS</c>) without the right to change them. Whatever its rules are or become, no one else can
    /// read or write it until the stream is closed; it can be moved and deleted.</summary>
    /// <returns>The stream to write it.</returns>
    /// <exception cref="UnauthorizedAccessException">This user may not create a file in the folder.</exception>
    internal FileStream Create()
    {
        if (_rules is not null)
        {
            try
            {
                return new FileInfo(_temporaryPath).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadPermissions | FileSystemRights.ChangePermissions, FileShare.Delete, 4096, FileOptions.Asynchronous, OwnerOnly());
            }
            catch (UnauthorizedAccessException exception)
            {
                _denied = exception;
            }
        }

        return new FileStream(_temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.Delete, 4096, FileOptions.Asynchronous);
    }

    /// <summary>Gives the temporary file the rules of the file to replace, if it has any, unless one of the two has others now
    /// (<see cref="IsUnchanged"/>). One with the rules of its folder keeps those, when they are the same.</summary>
    /// <param name="temporary">The temporary file, open.</param>
    /// <returns><see langword="false"/> when one of the two has others now.</returns>
    /// <exception cref="IOException">The rules cannot be set.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder lets no one give a file rules of its own, and those that it
    /// passes on are not the rules of the replaced file.</exception>
    internal bool TryGive(FileStream temporary)
    {
        if (!IsUnchanged(temporary))
            return false;
        if (_rules is null)
            return true;

        if (_denied is null)
            Set(temporary.SafeFileHandle, RulesToGive(_rules, new FileInfo(_path).LinkTarget is not null), _path);
        _given = RulesOf(temporary.GetAccessControl());
        if (_denied is not null && !string.Equals(_given, _replaced, StringComparison.Ordinal))
            throw new UnauthorizedAccessException(string.Format(CultureInfo.InvariantCulture, RulesCannotBeKept, MessageText.EscapeLineBreaks(_path)), _denied);
        return true;
    }

    /// <summary>Returns whether the file to replace still has the rules it had, or is still not there, and the temporary file
    /// the ones it got, if it got any. Those are read from the open file, which always works, so they are never assumed.</summary>
    /// <param name="temporary">The temporary file, open.</param>
    /// <returns><see langword="false"/> when one of them has others now, unless there are none to keep.</returns>
    internal bool IsUnchanged(FileStream temporary)
        => !_keep || (string.Equals(RulesOf(_path), _replaced, StringComparison.Ordinal) && (_given is null || string.Equals(RulesOf(temporary.GetAccessControl()), _given, StringComparison.Ordinal)));

    /// <summary>Makes a temporary file with rules of its own its user's only again, so that its user can delete it. Its owner
    /// gets in too: that is its user, whom a file server can know by another name than this computer does.</summary>
    /// <param name="temporary">The temporary file, open.</param>
    /// <exception cref="IOException">The rules cannot be set.</exception>
    internal void TakeBack(FileStream temporary)
    {
        if (_rules is null || _denied is not null)
            return;

        var access = OwnerOnly();
        access.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WinCreatorOwnerRightsSid, domainSid: null), FileSystemRights.FullControl, AccessControlType.Allow));
        Set(temporary.SafeFileHandle, access.GetSecurityDescriptorBinaryForm(), _path);
    }

    /// <summary>Sets the access rules of an open file, exactly as given.</summary>
    /// <param name="file">The file, opened with the right to change its rules.</param>
    /// <param name="rules">The rules, as a security descriptor in its binary form.</param>
    /// <param name="replaced">The replaced file, for the message of a failure.</param>
    /// <exception cref="IOException">The rules cannot be set.</exception>
    internal static void Set(SafeFileHandle file, byte[] rules, string replaced)
    {
        if (WindowsNativeMethods.SetKernelObjectSecurity(file, AccessRules, rules) is 0)
            throw new IOException(string.Format(CultureInfo.InvariantCulture, "The access rules of '{0}' cannot be given to its replacement (error {1}).", MessageText.EscapeLineBreaks(replaced), Marshal.GetLastPInvokeError()));
    }

    /// <summary>Returns the rules for the temporary file.</summary>
    /// <param name="replaced">The replaced file's rules.</param>
    /// <param name="own">Whether the rules that the replaced file inherits become the temporary file's own.</param>
    /// <returns>The rules, as a security descriptor in its binary form.</returns>
    internal static byte[] RulesToGive(FileSecurity replaced, bool own)
    {
        var rules = new RawSecurityDescriptor(replaced.GetSecurityDescriptorBinaryForm(), 0);
        var flags = rules.ControlFlags;
        if (own)
        {
            flags |= ControlFlags.DiscretionaryAclProtected;
            foreach (var rule in rules.DiscretionaryAcl ?? new RawAcl(GenericAcl.AclRevision, 0))
                rule.AceFlags &= ~AceFlags.Inherited;
        }

        // The system keeps the flag for inherited rules only together with the request to set it.
        if (flags.HasFlag(ControlFlags.DiscretionaryAclAutoInherited))
            flags |= ControlFlags.DiscretionaryAclAutoInheritRequired;
        rules.SetFlags(flags);
        var bytes = new byte[rules.BinaryLength];
        rules.GetBinaryForm(bytes, 0);
        return bytes;
    }

    /// <summary>
    /// Returns the access rules of a file to replace, or <see langword="null"/> when it has none to keep: it does not exist,
    /// or it is on a file system where reading them fails with an <see cref="InvalidOperationException"/> or a
    /// <see cref="NotSupportedException"/> (a share such as <c>\\wsl.localhost</c>). A file on a FAT drive has rules without an
    /// access list, and Windows ignores the ones that it gets. Rules for its user only when they cannot be read otherwise, so
    /// that a replacement never opens the content to more users; but none when the file is gone by then (another evaluation
    /// deleted it).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="read">Reads a file's access rules (<see cref="ReadAccess"/>, or a stand-in in tests).</param>
    /// <param name="exists">Whether the file exists.</param>
    /// <returns>The rules, or <see langword="null"/>.</returns>
    internal static FileSecurity? AccessOf(string path, Func<string, FileSecurity> read, out bool exists)
    {
        exists = File.Exists(path);
        if (!exists)
            return null;

        try
        {
            return read(path);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            exists = File.Exists(path);
            return exists ? OwnerOnly() : null;
        }
    }

    /// <summary>Returns access rules that let only this process's user in.</summary>
    /// <returns>The rules, new for each file: setting them on a file marks them as set.</returns>
    internal static FileSecurity OwnerOnly()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var access = new FileSecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return access;
    }

    /// <summary>Writes what <see cref="AccessOf"/> found as text.</summary>
    /// <param name="access">The rules, or <see langword="null"/>.</param>
    /// <param name="exists">Whether the file exists.</param>
    /// <returns>The rules, <see cref="NoRules"/> for a file without any to keep, or <see langword="null"/> when there is no
    /// file.</returns>
    internal static string? TextOf(FileSecurity? access, bool exists)
    {
        if (access is not null)
            return RulesOf(access);

        return exists ? NoRules : null;
    }

    /// <summary>Reads the access rules of a file, or of the file a link leads to.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its access rules.</returns>
    private static FileSecurity ReadAccess(string path) => new FileInfo(AtomicFile.TargetOf(path)).GetAccessControl(AccessControlSections.Access);

    /// <summary>Writes the rules of a file as text: two files have the same access when their texts are the same.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The text, <see cref="NoRules"/> for a file on a file system where they cannot be read, or <see langword="null"/>
    /// when there is no file.</returns>
    private static string? RulesOf(string path) => TextOf(AccessOf(path, ReadAccess, out var exists), exists);

    /// <summary>Writes a file's access rules as text, in their order and with whether they are inherited, and whether the file
    /// inherits any. A file without an access list, which lets everyone in, differs from one with an empty list, which lets no
    /// one in.</summary>
    /// <param name="access">The file's rules.</param>
    /// <returns>The text.</returns>
    private static string RulesOf(FileSecurity access)
    {
        var text = new StringBuilder(access.AreAccessRulesProtected ? "protected\n" : "");
        if (new RawSecurityDescriptor(access.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is not { } rules)
            return text.Append("no access list").ToString();

        foreach (var rule in rules)
        {
            var bytes = new byte[rule.BinaryLength];
            rule.GetBinaryForm(bytes, 0);
            text.Append(Convert.ToHexString(bytes)).Append('\n');
        }

        return text.ToString();
    }
}
