using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SnapshotAssertions;

/// <summary>
/// The calls into the system library that .NET has no API for: the access lists of files on macOS, which a file's mode
/// does not show: read, and copied onto a rewritten file. Every parameter is a pointer, a number or a file handle
/// (passed as its descriptor and kept open during the call; an out value is pinned by the runtime's stub), so the calls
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

    /// <summary>Returns the extended access list of a file, following a link at the end of its path
    /// (<c>acl_get_file</c>).</summary>
    /// <param name="path">The path, as a null-terminated UTF-8 string.</param>
    /// <param name="type">The type of list: <c>ACL_TYPE_EXTENDED</c>.</param>
    /// <returns>The list, to free with <see cref="AclFree"/>, or zero: with error <c>ENOENT</c> when the file has
    /// none.</returns>
    [DllImport(SystemLibrary, EntryPoint = "acl_get_file", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern IntPtr AclGetFile(IntPtr path, int type);

    /// <summary>Sets the extended access list of an open file (<c>acl_set_fd_np</c>).</summary>
    /// <param name="file">The open file, passed as its descriptor and kept open during the call.</param>
    /// <param name="list">The list.</param>
    /// <param name="type">The type of list: <c>ACL_TYPE_EXTENDED</c>.</param>
    /// <returns>0 on success, -1 on failure.</returns>
    [DllImport(SystemLibrary, EntryPoint = "acl_set_fd_np", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern int AclSetFd(SafeFileHandle file, IntPtr list, int type);

    /// <summary>Returns a new, empty access list (<c>acl_init</c>).</summary>
    /// <param name="count">The number of entries to make room for.</param>
    /// <returns>The list, to free with <see cref="AclFree"/>, or zero on failure.</returns>
    [DllImport(SystemLibrary, EntryPoint = "acl_init", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern IntPtr AclInit(int count);

    /// <summary>Writes an access list as text (<c>acl_to_text</c>).</summary>
    /// <param name="list">The list.</param>
    /// <param name="length">Zero: the text's length is not asked for.</param>
    /// <returns>The null-terminated text, to free with <see cref="AclFree"/>, or zero on failure.</returns>
    [DllImport(SystemLibrary, EntryPoint = "acl_to_text", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern IntPtr AclToText(IntPtr list, IntPtr length);

    /// <summary>Frees an access list that <see cref="AclGetLink"/>, <see cref="AclGetFile"/> or <see cref="AclInit"/>
    /// returned, or the text of one (<c>acl_free</c>).</summary>
    /// <param name="item">The list or the text. Zero does nothing.</param>
    /// <returns>0 on success.</returns>
    [DllImport(SystemLibrary, EntryPoint = "acl_free")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern int AclFree(IntPtr item);
}
