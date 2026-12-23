using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SnapshotAssertions;

/// <summary>
/// The calls into the C library that .NET has no API for on Linux: the extended attributes in which Linux keeps a file's
/// access list (<c>system.posix_acl_access</c>). Every parameter is a pointer, a number or a file handle (passed as its
/// descriptor, and kept open during the call), so the calls need no unsafe code and work under Native AOT.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class LinuxNativeMethods
{
    /// <summary>The C library.</summary>
    private const string LibC = "libc";

    /// <summary>Reads an extended attribute of a file, following a link at the end of its path (<c>getxattr</c>).</summary>
    /// <param name="path">The path, as a null-terminated UTF-8 string.</param>
    /// <param name="name">The attribute's name, as a null-terminated UTF-8 string.</param>
    /// <param name="value">The buffer.</param>
    /// <param name="size">The buffer's size.</param>
    /// <returns>The attribute's size, or -1 on failure.</returns>
    [DllImport(LibC, EntryPoint = "getxattr", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern nint GetXattr(IntPtr path, IntPtr name, IntPtr value, nuint size);

    /// <summary>Sets an extended attribute of an open file (<c>fsetxattr</c>).</summary>
    /// <param name="file">The open file.</param>
    /// <param name="name">The attribute's name, as a null-terminated UTF-8 string.</param>
    /// <param name="value">The value.</param>
    /// <param name="size">The value's size.</param>
    /// <param name="flags">0: create or replace.</param>
    /// <returns>0 on success, -1 on failure.</returns>
    [DllImport(LibC, EntryPoint = "fsetxattr", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern int FSetXattr(SafeFileHandle file, IntPtr name, IntPtr value, nuint size, int flags);

    /// <summary>Removes an extended attribute of an open file (<c>fremovexattr</c>).</summary>
    /// <param name="file">The open file.</param>
    /// <param name="name">The attribute's name, as a null-terminated UTF-8 string.</param>
    /// <returns>0 on success, -1 on failure.</returns>
    [DllImport(LibC, EntryPoint = "fremovexattr", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static extern int FRemoveXattr(SafeFileHandle file, IntPtr name);
}
