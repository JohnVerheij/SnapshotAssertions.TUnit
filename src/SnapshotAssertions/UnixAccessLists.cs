using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SnapshotAssertions;

/// <summary>
/// Reads the access list of a file and sets it on the file that replaces it, through the new file's own handle: on Linux
/// the POSIX access list (the extended attribute <c>system.posix_acl_access</c>), on macOS the extended access list. The
/// copy is exact, and the replacement of a file without a list gets none, so that the entries a folder passes on to a new
/// file (a default access list on Linux, inherited entries on macOS) let no one in whom the replaced file kept out. On a
/// file system without access lists there is nothing to copy or to remove.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static class UnixAccessLists
{
    /// <summary>The extended attribute that holds a file's access list on Linux.</summary>
    private const string LinuxAttribute = "system.posix_acl_access";

    /// <summary>The most bytes an extended attribute can have on Linux (<c>XATTR_SIZE_MAX</c>).</summary>
    private const int LinuxMaxSize = 65_536;

    /// <summary><c>ENODATA</c> on Linux: the file has no such attribute.</summary>
    private const int LinuxNoAttribute = 61;

    /// <summary><c>EOPNOTSUPP</c> on Linux: the file system has no access lists.</summary>
    private const int LinuxNotSupported = 95;

    /// <summary><c>ACL_TYPE_EXTENDED</c>: the access lists of macOS.</summary>
    private const int MacExtendedType = 0x00000100;

    /// <summary><c>ENOENT</c> on macOS: the file has no access list.</summary>
    private const int MacNoAccessList = 2;

    /// <summary><c>ENOTSUP</c> on macOS: the file system has no access lists.</summary>
    private const int MacNotSupported = 45;

    /// <summary>Reads the access list of a file as text, following a link at the end of its path: two lists are the same
    /// when their texts are.</summary>
    /// <param name="path">The file.</param>
    /// <param name="list">The list, or <see langword="null"/> when the file has none, its file system has no access lists, or
    /// it cannot be read.</param>
    /// <returns><see langword="false"/> when it cannot be read, such as for a file that does not exist (Linux).</returns>
    /// <exception cref="IOException">The access list cannot be read (macOS, where a file that does not exist has none).</exception>
    internal static bool TryRead(string path, out string? list)
    {
        if (OperatingSystem.IsLinux())
            return TryReadOnLinux(path, out list);

        list = OperatingSystem.IsMacOS() ? TextOnMac(path) : null;
        return true;
    }

    /// <summary>Reads the access list of a file on Linux, following a link at the end of its path.</summary>
    /// <param name="path">The file.</param>
    /// <param name="list">The attribute's bytes in hexadecimal digits, or <see langword="null"/> when the file has none, its
    /// file system has no access lists, or it cannot be read.</param>
    /// <returns><see langword="false"/> when it cannot be read, such as for a file that does not exist.</returns>
    [SupportedOSPlatform("linux")]
    private static bool TryReadOnLinux(string path, out string? list)
    {
        list = null;
        var nativePath = Marshal.StringToCoTaskMemUTF8(path);
        var name = Marshal.StringToCoTaskMemUTF8(LinuxAttribute);
        var buffer = Marshal.AllocHGlobal(LinuxMaxSize);
        try
        {
            var size = LinuxNativeMethods.GetXattr(nativePath, name, buffer, LinuxMaxSize);
            if (size < 0)
                return Marshal.GetLastPInvokeError() is LinuxNoAttribute or LinuxNotSupported;

            var bytes = new byte[int.CreateChecked(size)];
            Marshal.Copy(buffer, bytes, 0, bytes.Length);
            list = Convert.ToHexString(bytes);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeCoTaskMem(name);
            Marshal.FreeCoTaskMem(nativePath);
        }
    }

    /// <summary>Sets the access list of an open file on Linux, or removes the one it has.</summary>
    /// <param name="target">The file.</param>
    /// <param name="list">The attribute's bytes in hexadecimal digits, or <see langword="null"/> to remove the list.</param>
    /// <returns>Whether the file has that list, or none, now. Not when the system refuses the list, such as one with a user
    /// that has no number in this process's user namespace.</returns>
    [SupportedOSPlatform("linux")]
    internal static bool TryWriteOnLinux(SafeFileHandle target, string? list)
    {
        var bytes = list is null ? [] : Convert.FromHexString(list);
        var name = Marshal.StringToCoTaskMemUTF8(LinuxAttribute);
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var result = list is null
                ? LinuxNativeMethods.FRemoveXattr(target, name)
                : LinuxNativeMethods.FSetXattr(target, name, pinned.AddrOfPinnedObject(), nuint.CreateChecked(bytes.Length), 0);
            return result is 0 || (list is null && Marshal.GetLastPInvokeError() is LinuxNoAttribute or LinuxNotSupported);
        }
        finally
        {
            pinned.Free();
            Marshal.FreeCoTaskMem(name);
        }
    }

    /// <summary>Copies the extended access list of a file onto its replacement on macOS, or removes the entries that the folder
    /// passed on when the file has none.</summary>
    /// <param name="source">The replaced file.</param>
    /// <param name="target">The replacement, open.</param>
    /// <param name="expected">The list that the file must still have, as text (<see cref="TryRead"/>).</param>
    /// <returns><see langword="false"/> when it has another one by now: nothing is set then.</returns>
    /// <exception cref="IOException">The access list cannot be read or set.</exception>
    [SupportedOSPlatform("macos")]
    internal static bool TryCopyOnMac(string source, SafeFileHandle target, string? expected)
    {
        var list = ReadOnMac(source);
        try
        {
            if (!string.Equals(TextOnMac(source, list), expected, StringComparison.Ordinal))
                return false;

            if (list == IntPtr.Zero)
                RemoveOnMac(source, target);
            else if (NativeMethods.AclSetFd(target, list, MacExtendedType) is not 0)
                ThrowUnlessNothingToRemove(source, Marshal.GetLastPInvokeError(), hasList: true);
            return true;
        }
        finally
        {
            _ = NativeMethods.AclFree(list);
        }
    }

    /// <summary>Removes the entries of the extended access list of a replacement on macOS.</summary>
    /// <param name="source">The replaced file, for the message of a failure.</param>
    /// <param name="target">The replacement, open.</param>
    /// <exception cref="IOException">They cannot be removed.</exception>
    [SupportedOSPlatform("macos")]
    internal static void RemoveOnMac(string source, SafeFileHandle target)
    {
        var none = NativeMethods.AclInit(0);
        try
        {
            if (NativeMethods.AclSetFd(target, none, MacExtendedType) is not 0)
                ThrowUnlessNothingToRemove(source, Marshal.GetLastPInvokeError(), hasList: false);
        }
        finally
        {
            _ = NativeMethods.AclFree(none);
        }
    }

    /// <summary>Reads the extended access list of a file on macOS as text.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The text, or <see langword="null"/> when the file has no list.</returns>
    /// <exception cref="IOException">The access list cannot be read.</exception>
    [SupportedOSPlatform("macos")]
    private static string? TextOnMac(string path)
    {
        var list = ReadOnMac(path);
        try
        {
            return TextOnMac(path, list);
        }
        finally
        {
            _ = NativeMethods.AclFree(list);
        }
    }

    /// <summary>Writes an extended access list of macOS as text (<c>acl_to_text</c>).</summary>
    /// <param name="path">The file that has it, for the message of a failure.</param>
    /// <param name="list">The list, or zero for none.</param>
    /// <returns>The text, or <see langword="null"/> for none.</returns>
    /// <exception cref="IOException">The list cannot be written as text.</exception>
    [SupportedOSPlatform("macos")]
    private static string? TextOnMac(string path, IntPtr list)
    {
        if (list == IntPtr.Zero)
            return null;

        var text = NativeMethods.AclToText(list, IntPtr.Zero);
        try
        {
            return Marshal.PtrToStringUTF8(text) ?? throw Failure("read", path, Marshal.GetLastPInvokeError());
        }
        finally
        {
            _ = NativeMethods.AclFree(text);
        }
    }

    /// <summary>Throws for an access list that cannot be set on macOS, unless it is the empty one on a file system without
    /// access lists, where there are no inherited entries to remove.</summary>
    /// <param name="source">The replaced file.</param>
    /// <param name="error">The error number.</param>
    /// <param name="hasList">Whether the replaced file has a list.</param>
    /// <exception cref="IOException">The access list cannot be set.</exception>
    internal static void ThrowUnlessNothingToRemove(string source, int error, bool hasList)
    {
        if (hasList || error is not MacNotSupported)
            throw Failure("copied onto its replacement", source, error);
    }

    /// <summary>Reads the extended access list of a file on macOS, following a link at the end of its path.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The list, to free with <see cref="NativeMethods.AclFree"/>, or zero when the file has none or its file
    /// system has no access lists (on which macOS can report either).</returns>
    /// <exception cref="IOException">The access list cannot be read.</exception>
    [SupportedOSPlatform("macos")]
    private static IntPtr ReadOnMac(string path)
    {
        var nativePath = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            var list = NativeMethods.AclGetFile(nativePath, MacExtendedType);
            if (list == IntPtr.Zero)
                ThrowUnlessNoList(path, Marshal.GetLastPInvokeError());
            return list;
        }
        finally
        {
            Marshal.FreeCoTaskMem(nativePath);
        }
    }

    /// <summary>Throws for a failed read of an access list on macOS, unless the file has none or its file system has no access
    /// lists.</summary>
    /// <param name="path">The file.</param>
    /// <param name="error">The error number.</param>
    /// <exception cref="IOException">Another error.</exception>
    private static void ThrowUnlessNoList(string path, int error)
    {
        if (error is not MacNoAccessList and not MacNotSupported)
            throw Failure("read", path, error);
    }

    /// <summary>Returns the exception for an access list that cannot be read or set on macOS.</summary>
    /// <param name="action">What failed: <c>read</c>, or <c>copied onto its replacement</c>.</param>
    /// <param name="path">The file.</param>
    /// <param name="error">The error number.</param>
    /// <returns>The exception.</returns>
    private static IOException Failure(string action, string path, int error)
        => new(string.Format(CultureInfo.InvariantCulture, "The access list of '{0}' cannot be {1} (error {2}).", MessageText.EscapeLineBreaks(path), action, error));
}
