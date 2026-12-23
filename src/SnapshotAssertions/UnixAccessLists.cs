using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SnapshotAssertions;

/// <summary>
/// Reads the access list of a file and sets it on the file that replaces it, through the new file's own handle: on Linux
/// the POSIX access list (the extended attribute <c>system.posix_acl_access</c>), on macOS the extended access list. The
/// copy is exact (on Linux once the new file has its mode, <see cref="ClosedOnLinux"/>), and the replacement of a file
/// without a list gets none, so that the entries a folder passes on to a new file (a default access list on Linux,
/// inherited entries on macOS) let no one in whom the replaced file kept out. On a file system without access lists
/// there is nothing to copy or to remove.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static class UnixAccessLists
{
    /// <summary>The extended attribute that holds a file's access list on Linux.</summary>
    private const string LinuxAttribute = "system.posix_acl_access";

    /// <summary>The most bytes an extended attribute can have on Linux (<c>XATTR_SIZE_MAX</c>).</summary>
    private const int LinuxMaxSize = 65_536;

    /// <summary>The bytes before the first entry of an access list on Linux: its version.</summary>
    private const int LinuxHeaderSize = 4;

    /// <summary>The bytes of an entry on Linux: a tag and permissions of two bytes each, and a user's or group's number.</summary>
    private const int LinuxEntrySize = 8;

    /// <summary><c>ACL_USER_OBJ</c>: the entry of the owner.</summary>
    private const ushort LinuxOwner = 0x01;

    /// <summary><c>ACL_MASK</c>: the entry with the most that the list gives to anyone but the owner and other users.</summary>
    private const ushort LinuxMask = 0x10;

    /// <summary><c>ACL_OTHER</c>: the entry of other users.</summary>
    private const ushort LinuxOthers = 0x20;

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

    /// <summary>Reads the access list of a file on Linux, following a link at the end of its path.</summary>
    /// <param name="path">The file.</param>
    /// <param name="list">The attribute's bytes, or <see langword="null"/> when the file has none, its file system has no
    /// access lists, or it cannot be read.</param>
    /// <returns><see langword="false"/> when it cannot be read, such as for a file that does not exist.</returns>
    [SupportedOSPlatform("linux")]
    internal static bool TryReadOnLinux(string path, out byte[]? list)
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

            list = new byte[int.CreateChecked(size)];
            Marshal.Copy(buffer, list, 0, list.Length);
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
    /// <param name="list">The attribute's bytes, or <see langword="null"/> to remove the list.</param>
    /// <returns>Whether the file has that list, or none, now. Not when the system refuses the list, such as one with a user
    /// that has no number in this process's user namespace.</returns>
    [SupportedOSPlatform("linux")]
    internal static bool TryWriteOnLinux(SafeFileHandle target, byte[]? list)
    {
        var name = Marshal.StringToCoTaskMemUTF8(LinuxAttribute);
        var pinned = GCHandle.Alloc(list ?? [], GCHandleType.Pinned);
        try
        {
            var result = list is null
                ? LinuxNativeMethods.FRemoveXattr(target, name)
                : LinuxNativeMethods.FSetXattr(target, name, pinned.AddrOfPinnedObject(), nuint.CreateChecked(list.Length), 0);
            return result is 0 || (list is null && Marshal.GetLastPInvokeError() is LinuxNoAttribute or LinuxNotSupported);
        }
        finally
        {
            pinned.Free();
            Marshal.FreeCoTaskMem(name);
        }
    }

    /// <summary>Returns an access list of Linux as it is on a file whose mode gives nothing to the group and other users: its
    /// mask and its entry of other users give nothing, so that it lets no one but the owner in. Setting the mode of the list
    /// (<see cref="ModeOnLinux"/>) sets both again, and makes it that list exactly.</summary>
    /// <param name="list">The attribute's bytes, whose numbers are little-endian on every processor.</param>
    /// <returns>The closed list, in bytes of its own; bytes that are no list stay as they are.</returns>
    [SupportedOSPlatform("linux")]
    internal static byte[] ClosedOnLinux(byte[] list)
    {
        byte[] closed = [.. list];
        for (var entry = LinuxHeaderSize; entry + LinuxEntrySize <= closed.Length; entry += LinuxEntrySize)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(closed.AsSpan(entry)) is LinuxMask or LinuxOthers)
                BinaryPrimitives.WriteUInt16LittleEndian(closed.AsSpan(entry + sizeof(ushort)), 0);
        }

        return closed;
    }

    /// <summary>Returns the mode of a file with an access list on Linux, from the list itself, which the system keeps equal to
    /// it: the permissions of the owner, of the mask (in the place of the group) and of other users.</summary>
    /// <param name="list">The attribute's bytes, whose numbers are little-endian on every processor.</param>
    /// <returns>The mode, or <see langword="null"/> for bytes without these three entries, which are no list with a
    /// mode.</returns>
    [SupportedOSPlatform("linux")]
    internal static UnixFileMode? ModeOnLinux(byte[] list)
        => PermissionsOnLinux(list, LinuxOwner, UnixFileMode.UserRead, UnixFileMode.UserWrite, UnixFileMode.UserExecute)
            | PermissionsOnLinux(list, LinuxMask, UnixFileMode.GroupRead, UnixFileMode.GroupWrite, UnixFileMode.GroupExecute)
            | PermissionsOnLinux(list, LinuxOthers, UnixFileMode.OtherRead, UnixFileMode.OtherWrite, UnixFileMode.OtherExecute);

    /// <summary>Returns the permissions that an entry of an access list on Linux gives, as those of a mode.</summary>
    /// <param name="list">The attribute's bytes.</param>
    /// <param name="tag">The entry's tag, one that a list has once at most.</param>
    /// <param name="read">The mode's permission for the entry's <c>4</c>.</param>
    /// <param name="write">The mode's permission for its <c>2</c>.</param>
    /// <param name="execute">The mode's permission for its <c>1</c>.</param>
    /// <returns>The permissions, or <see langword="null"/> when the list has no such entry.</returns>
    private static UnixFileMode? PermissionsOnLinux(byte[] list, ushort tag, UnixFileMode read, UnixFileMode write, UnixFileMode execute)
    {
        for (var entry = LinuxHeaderSize; entry + LinuxEntrySize <= list.Length; entry += LinuxEntrySize)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(entry)) != tag)
                continue;

            var given = BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(entry + sizeof(ushort)));
            return ((given & 4) is 0 ? UnixFileMode.None : read)
                | ((given & 2) is 0 ? UnixFileMode.None : write)
                | ((given & 1) is 0 ? UnixFileMode.None : execute);
        }

        return null;
    }

    /// <summary>Copies the extended access list of a file onto an open file on macOS: an empty list when it has none, which
    /// removes inherited entries.</summary>
    /// <param name="source">The replaced file.</param>
    /// <param name="target">The replacement, open.</param>
    /// <exception cref="IOException">The access list cannot be read or set.</exception>
    [SupportedOSPlatform("macos")]
    internal static void CopyOnMac(string source, SafeFileHandle target)
    {
        var own = ReadOnMac(source);
        var list = own == IntPtr.Zero ? NativeMethods.AclInit(0) : own;
        try
        {
            if (NativeMethods.AclSetFd(target, list, MacExtendedType) is not 0)
                ThrowUnlessNothingToRemove(source, Marshal.GetLastPInvokeError(), hasList: own != IntPtr.Zero);
        }
        finally
        {
            _ = NativeMethods.AclFree(list);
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
