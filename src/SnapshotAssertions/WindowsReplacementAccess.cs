using System;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace SnapshotAssertions;

/// <summary>
/// The access rules of a file on Windows that accept mode replaces, for the temporary file that replaces it. Rules that the
/// replaced file inherits are the same on the temporary file when both take them from one folder, and stay inherited.
/// Otherwise (the target of a link, or a file that was moved into the folder with the rules of its old one) the temporary
/// file gets a copy of every rule and inherits none, so that the folder lets no one in whom the replaced file kept out.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsReplacementAccess
{
    /// <summary>The rules, as text, of a file on a file system that has none.</summary>
    internal const string NoRules = "none";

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

    /// <summary>The rules that the temporary file got, as text.</summary>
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

    /// <summary>Creates the temporary file for its user only, or with the rules of its folder when there are none to give. Also
    /// with those when the folder lets no one give a file rules of its own, as on a file server that passes on a rule for the
    /// owner of a file (<c>OWNER RIGHTS</c>) without the right to change them. Until the stream is closed, no one else can read
    /// or write it.</summary>
    /// <returns>The stream to write it.</returns>
    /// <exception cref="UnauthorizedAccessException">This user may not create a file in the folder.</exception>
    internal FileStream Create()
    {
        if (_rules is not null)
        {
            try
            {
                return new FileInfo(_temporaryPath).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.Asynchronous, OwnerOnly());
            }
            catch (UnauthorizedAccessException exception)
            {
                _denied = exception;
            }
        }

        return new FileStream(_temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
    }

    /// <summary>Gives the temporary file, which is still empty, the rules of the file to replace, if it has any.</summary>
    /// <param name="copyInherited">Whether the rules that the replaced file inherits become the temporary file's own.</param>
    /// <returns><see langword="false"/> when they must: Windows makes the inherited rules itself, and they are not those of the
    /// replaced file. The folder passes on others, or the replaced file has them before its own ones, which matters as the
    /// first rule for a user decides. Someone whom these rules let in can have opened the temporary file by now, to change
    /// its rules later: it must not be used.</returns>
    /// <exception cref="UnauthorizedAccessException">The folder lets no one give a file rules of its own, and those that it
    /// passes on are not the rules of the replaced file.</exception>
    internal bool TryGive(bool copyInherited)
    {
        if (!_keep)
            return true;

        if (_denied is not null)
        {
            _given = RulesOf(_temporaryPath);
            return string.Equals(_given, _replaced, StringComparison.Ordinal) ? true : throw new UnauthorizedAccessException(string.Format(CultureInfo.InvariantCulture, RulesCannotBeKept, MessageText.EscapeLineBreaks(_path)), _denied);
        }

        var inherits = false;
        if (_rules is not null)
        {
            inherits = !copyInherited && !_rules.AreAccessRulesProtected && new FileInfo(_path).LinkTarget is null;
            new FileInfo(_temporaryPath).SetAccessControl(ReplacementAccess(_rules, inherits));
        }

        _given = RulesOf(_temporaryPath);
        return !inherits || string.Equals(_given, _replaced, StringComparison.Ordinal);
    }

    /// <summary>Returns whether the file to replace still has the rules it had, or is still not there, and the temporary file
    /// the ones it got.</summary>
    /// <returns><see langword="false"/> when one of them has others now, unless there are none to keep.</returns>
    internal bool IsUnchanged()
        => !_keep || (string.Equals(RulesOf(_path), _replaced, StringComparison.Ordinal) && string.Equals(RulesOf(_temporaryPath), _given, StringComparison.Ordinal));

    /// <summary>Makes a temporary file that got rules its user's only again, so that its user can delete it.</summary>
    internal void TakeBack()
    {
        if (_rules is not null)
            new FileInfo(_temporaryPath).SetAccessControl(OwnerOnly());
    }

    /// <summary>
    /// Returns the access rules of a file to replace, or <see langword="null"/> when it has none to keep: it does not exist,
    /// or it is on a file system without access rules (a FAT drive, or a share such as <c>\\wsl.localhost</c>, where reading
    /// them fails with an <see cref="InvalidOperationException"/> or a <see cref="NotSupportedException"/>). Rules for its
    /// user only when they cannot be read otherwise, so that a replacement never opens the content to more users; but none
    /// when the file is gone by then (another evaluation deleted it).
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

    /// <summary>Returns the rules for a replacement: the replaced file's.</summary>
    /// <param name="replaced">The replaced file's rules.</param>
    /// <param name="inherits">Whether the replacement inherits the rules that the replaced file inherits, rather than getting
    /// them as its own.</param>
    /// <returns>The rules.</returns>
    private static FileSecurity ReplacementAccess(FileSecurity replaced, bool inherits)
    {
        var access = new FileSecurity();
        access.SetSecurityDescriptorBinaryForm(replaced.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        if (!inherits && !replaced.AreAccessRulesProtected)
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        return access;
    }

    /// <summary>Reads the access rules of a file, or of the file a link leads to.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its access rules.</returns>
    private static FileSecurity ReadAccess(string path) => new FileInfo(AtomicFile.TargetOf(path)).GetAccessControl(AccessControlSections.Access);

    /// <summary>Writes the rules of a file as text: two files have the same access when their texts are the same.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The text, <see cref="NoRules"/> for a file on a file system without access rules, or <see langword="null"/>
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
