using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace SnapshotAssertions;

/// <summary>
/// Gives a temporary file on Windows the access rules of the file it is to replace. Rules that the replaced file inherits
/// are the same on the temporary file when both take them from one folder, and stay inherited. Where they differ (the
/// target of a link in another folder, or a file that was moved into the folder with the rules of its old one), the
/// temporary file gets a copy of every rule and inherits none, so that the folder lets no one in whom the replaced file kept
/// out.
/// </summary>
/// <param name="path">The file to replace.</param>
/// <param name="temporaryPath">The temporary file, new, so that it has only the rules of its folder.</param>
[SupportedOSPlatform("windows")]
internal sealed class WindowsReplacementAccess(string path, string temporaryPath)
{
    /// <summary>The replaced file's rules that the temporary file has now, or <see langword="null"/> before it has them.</summary>
    private string? _given;

    /// <summary>The rules that a file inherits from the temporary file's folder, or <see langword="null"/> before they are
    /// read.</summary>
    private string? _folderRules;

    /// <summary>Gives the temporary file the rules that the replaced file has now, unless it has them already. It keeps its
    /// rules when there is no file to replace, or none with access rules (<see cref="AccessOf"/>).</summary>
    internal void Give()
    {
        if (AccessOf(path, ReadAccess) is not { } replaced)
            return;

        var rules = RulesOf(replaced);
        if (string.Equals(rules, _given, StringComparison.Ordinal))
            return;

        var temporary = new FileInfo(temporaryPath);
        _folderRules ??= InheritedRulesOf(temporary.GetAccessControl(AccessControlSections.Access));
        temporary.SetAccessControl(ReplacementAccess(replaced, _folderRules));
        _given = rules;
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
    /// <returns>The rules, or <see langword="null"/>.</returns>
    internal static FileSecurity? AccessOf(string path, Func<string, FileSecurity> read)
    {
        if (!File.Exists(path))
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
            return File.Exists(path) ? OwnerOnly() : null;
        }
    }

    /// <summary>Returns the rules for a replacement: the replaced file's, inherited where the folder passes on the same
    /// ones, else all of them as its own.</summary>
    /// <param name="replaced">The replaced file's rules.</param>
    /// <param name="folderRules">The rules that a file inherits from the replacement's folder.</param>
    /// <returns>The rules.</returns>
    private static FileSecurity ReplacementAccess(FileSecurity replaced, string folderRules)
    {
        var access = new FileSecurity();
        access.SetSecurityDescriptorBinaryForm(replaced.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        if (!replaced.AreAccessRulesProtected && !string.Equals(InheritedRulesOf(replaced), folderRules, StringComparison.Ordinal))
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        return access;
    }

    /// <summary>Reads the access rules of a file, or of the file a link leads to.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its access rules.</returns>
    private static FileSecurity ReadAccess(string path) => new FileInfo(AtomicFile.TargetOf(path)).GetAccessControl(AccessControlSections.Access);

    /// <summary>Writes access rules as text, in the security descriptor language.</summary>
    /// <param name="access">The rules.</param>
    /// <returns>The text.</returns>
    private static string RulesOf(FileSecurity access) => access.GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    /// <summary>Writes the inherited rules among a file's access rules as text, in their order.</summary>
    /// <param name="access">The file's rules.</param>
    /// <returns>The text, empty without inherited rules.</returns>
    private static string InheritedRulesOf(FileSecurity access)
    {
        var text = new StringBuilder();
        foreach (FileSystemAccessRule rule in access.GetAccessRules(includeExplicit: false, includeInherited: true, typeof(SecurityIdentifier)))
            text.Append(rule.IdentityReference.Value).Append(' ').Append(rule.AccessControlType).Append(' ').Append(rule.FileSystemRights).Append('\n');
        return text.ToString();
    }

    /// <summary>Returns access rules that let only this process's user in.</summary>
    /// <returns>The rules.</returns>
    private static FileSecurity OwnerOnly()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var access = new FileSecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return access;
    }
}
