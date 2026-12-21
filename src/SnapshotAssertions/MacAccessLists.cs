using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SnapshotAssertions;

/// <summary>
/// Reads the access lists of folders on macOS. An entry of such a list can let another user read or change a folder
/// whatever its mode says; one that denies only takes access away (a home folder has one: everyone may not delete it).
/// On Linux an access list shows in the group bits of the mode, which the lock folder's checks read, so only macOS needs
/// this.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacAccessLists
{
    /// <summary><c>ACL_TYPE_EXTENDED</c>: the access lists of macOS.</summary>
    private const int ExtendedType = 0x00000100;

    /// <summary><c>ACL_FIRST_ENTRY</c>.</summary>
    private const int FirstEntry = 0;

    /// <summary><c>ACL_NEXT_ENTRY</c>.</summary>
    private const int NextEntry = -1;

    /// <summary><c>ACL_EXTENDED_ALLOW</c>: the tag of an entry that allows something.</summary>
    private const int AllowTag = 1;

    /// <summary><c>ENOENT</c>: the file has no access list.</summary>
    private const int NoAccessList = 2;

    /// <summary>Returns whether the access list of a folder has an entry that allows something, without following a link
    /// at the end of its path.</summary>
    /// <param name="path">The folder.</param>
    /// <returns><see langword="true"/> for such an entry; <see langword="false"/> without one, or without a list.</returns>
    /// <exception cref="IOException">The access list cannot be read.</exception>
    internal static bool AllowsAccess(string path)
    {
        var nativePath = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            var list = NativeMethods.AclGetLink(nativePath, ExtendedType);
            if (list == IntPtr.Zero)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error is NoAccessList)
                    return false;
                throw new IOException(string.Format(CultureInfo.InvariantCulture, "The access list of '{0}' cannot be read (error {1}).", MessageText.EscapeLineBreaks(path), error));
            }

            try
            {
                return HasAllowEntry(list);
            }
            finally
            {
                _ = NativeMethods.AclFree(list);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(nativePath);
        }
    }

    /// <summary>Returns whether an access list has an entry that allows something.</summary>
    /// <param name="list">The list.</param>
    /// <returns><see langword="true"/> for such an entry.</returns>
    private static bool HasAllowEntry(IntPtr list)
    {
        var id = FirstEntry;
        while (NativeMethods.AclGetEntry(list, id, out var entry) is 0)
        {
            if (IsAllowEntry(entry))
                return true;
            id = NextEntry;
        }

        return false;
    }

    /// <summary>Returns whether an access-list entry allows something.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns><see langword="true"/> for an entry tagged <c>ACL_EXTENDED_ALLOW</c>.</returns>
    private static bool IsAllowEntry(IntPtr entry) => NativeMethods.AclGetTagType(entry, out var tag) is 0 && tag is AllowTag;
}
