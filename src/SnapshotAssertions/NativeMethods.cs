using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SnapshotAssertions;

/// <summary>
/// The calls into the system library that .NET has no API for: the access lists of files on macOS, which a file's mode
/// does not show. Every parameter is a pointer or a number (an out value is pinned by the runtime's stub), so the calls
/// need no unsafe code and work under Native AOT.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class NativeMethods
{
    /// <summary>The system library of macOS, which holds the access-list functions.</summary>
    private const string SystemLibrary = "/usr/lib/libSystem.B.dylib";

    /// <summary>Returns the extended access list of a file, without following a link at the end of its path
    /// (<c>acl_get_link_np</c>).</summary>
    /// <param name="path">The path, as a null-terminated UTF-8 string.</param>
    /// <param name="type">The type of list: <c>ACL_TYPE_EXTENDED</c>.</param>
    /// <returns>The list, to free with <see cref="AclFree"/>, or zero: with error <c>ENOENT</c> when the file has
    /// none.</returns>
    [DllImport(SystemLibrary, EntryPoint = "acl_get_link_np", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern IntPtr AclGetLink(IntPtr path, int type);

    /// <summary>Returns an entry of an access list (<c>acl_get_entry</c>).</summary>
    /// <param name="list">The list.</param>
    /// <param name="entryId"><c>ACL_FIRST_ENTRY</c> for the first entry, <c>ACL_NEXT_ENTRY</c> for the next one.</param>
    /// <param name="entry">The entry, which belongs to the list.</param>
    /// <returns>0 when there is an entry, -1 when there is none left.</returns>
    [DllImport(SystemLibrary, EntryPoint = "acl_get_entry")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern int AclGetEntry(IntPtr list, int entryId, out IntPtr entry);

    /// <summary>Returns the tag of an access-list entry (<c>acl_get_tag_type</c>): whether it allows or denies.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="tag"><c>ACL_EXTENDED_ALLOW</c> or <c>ACL_EXTENDED_DENY</c>.</param>
    /// <returns>0 on success.</returns>
    [DllImport(SystemLibrary, EntryPoint = "acl_get_tag_type")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern int AclGetTagType(IntPtr entry, out int tag);

    /// <summary>Frees what <see cref="AclGetLink"/> returned (<c>acl_free</c>).</summary>
    /// <param name="item">The list.</param>
    /// <returns>0 on success.</returns>
    [DllImport(SystemLibrary, EntryPoint = "acl_free")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern int AclFree(IntPtr item);
}
