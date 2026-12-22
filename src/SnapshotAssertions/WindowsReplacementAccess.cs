using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace SnapshotAssertions;

/// <summary>
/// Gives a temporary file on Windows the access rules of the file it is to replace. Rules that the replaced file inherits
/// are the same on the temporary file when both take them from one folder, and stay inherited. Otherwise (the target of a
/// link, or a file that was moved into the folder with the rules of its old one) the temporary file gets a copy of every
/// rule and inherits none, so that the folder lets no one in whom the replaced file kept out.
/// </summary>
/// <param name="path">The file to replace.</param>
/// <param name="temporaryPath">The temporary file, new, so that it has only the rules of its folder.</param>
[SupportedOSPlatform("windows")]
internal sealed class WindowsReplacementAccess(string path, string temporaryPath)
{
    /// <summary>Whether the temporary file got its rules before, so that it can hold the content by now.</summary>
    private bool _given;

    /// <summary>
    /// Gives the temporary file the rules that the replaced file has now, unless it has them already. It keeps its rules when
    /// there is no file to replace, or none with access rules (<see cref="AccessOf"/>).
    /// <para>
    /// Only the first time, while the file is empty, can it get rules that it inherits: those are the folder's at the moment
    /// they are set, whatever was read before. Later it gets a copy, so that no change of the folder can open the content.
    /// </para>
    /// </summary>
    internal void Give()
    {
        if (AccessOf(path, ReadAccess) is not { } replaced)
            return;

        var temporary = new FileInfo(temporaryPath);
        var current = temporary.GetAccessControl(AccessControlSections.Access);
        if (_given && HasRulesOf(replaced, current))
            return;

        var inherits = !_given && new FileInfo(path).LinkTarget is null
            && string.Equals(RulesOf(replaced, includeExplicit: false), RulesOf(current, includeExplicit: false), StringComparison.Ordinal);
        temporary.SetAccessControl(ReplacementAccess(replaced, inherits));
        _given = true;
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

    /// <summary>Returns whether a replacement already has the rules of the file it replaces, and inherits the same ones. One
    /// that got a copy of inherited rules does not, and gets the copy again.</summary>
    /// <param name="replaced">The replaced file's rules.</param>
    /// <param name="current">The replacement's rules.</param>
    /// <returns><see langword="true"/> when it has them.</returns>
    private static bool HasRulesOf(FileSecurity replaced, FileSecurity current)
        => current.AreAccessRulesProtected == replaced.AreAccessRulesProtected
            && string.Equals(RulesOf(replaced, includeExplicit: true), RulesOf(current, includeExplicit: true), StringComparison.Ordinal);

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

    /// <summary>Writes a file's access rules as text, in their order and with whether they are inherited. A file without an
    /// access list, which lets everyone in, differs from one with an empty list, which lets no one in.</summary>
    /// <param name="access">The file's rules.</param>
    /// <param name="includeExplicit">Whether to write the file's own rules too, or only those it inherits.</param>
    /// <returns>The text, empty for a list without such rules.</returns>
    private static string RulesOf(FileSecurity access, bool includeExplicit)
    {
        if (new RawSecurityDescriptor(access.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is not { } rules)
            return "no access list";

        var text = new StringBuilder();
        foreach (var rule in rules)
        {
            if (!includeExplicit && !rule.IsInherited)
                continue;

            var bytes = new byte[rule.BinaryLength];
            rule.GetBinaryForm(bytes, 0);
            text.Append(Convert.ToHexString(bytes)).Append('\n');
        }

        return text.ToString();
    }
}
