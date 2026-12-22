using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SnapshotAssertions;

/// <summary>Reads the final path of a folder on Windows, as the system resolves it: through symbolic links, junctions and
/// mounted folders, with long names for short ones, and a substituted or mapped drive as the folder it stands for.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsFinalPath
{
    /// <summary>Read the attributes only.</summary>
    private const uint ReadAttributes = 0x80;

    /// <summary>Let others read, write and delete meanwhile.</summary>
    private const uint ShareAll = 0x1 | 0x2 | 0x4;

    /// <summary>Open only what exists.</summary>
    private const uint OpenExisting = 3;

    /// <summary>Open a folder.</summary>
    private const uint BackupSemantics = 0x02000000;

    /// <summary>Returns the final path of a folder, or <see langword="null"/> when it cannot be opened (it does not exist).</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The final path, without the <c>\\?\</c> prefix: <c>C:\...</c>, or <c>\\server\share\...</c>.</returns>
    internal static string? Of(string folder)
    {
        var name = Marshal.StringToHGlobalUni(ExtendedPath(folder));
        IntPtr handle;
        try
        {
            handle = WindowsNativeMethods.CreateFile(name, ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(name);
        }

        if (handle == WindowsNativeMethods.InvalidHandle)
            return null;
        try
        {
            return Read(handle);
        }
        finally
        {
            _ = WindowsNativeMethods.CloseHandle(handle);
        }
    }

    /// <summary>Reads the final path of an open folder: first its length, then the path.</summary>
    /// <param name="handle">The folder.</param>
    /// <returns>The path without its prefix, or <see langword="null"/> when it cannot be read.</returns>
    private static string? Read(IntPtr handle)
    {
        var needed = WindowsNativeMethods.GetFinalPathNameByHandle(handle, IntPtr.Zero, 0, 0);
        if (needed is 0)
            return null;

        var buffer = Marshal.AllocHGlobal(checked(int.CreateChecked(needed) * sizeof(char)));
        try
        {
            var written = WindowsNativeMethods.GetFinalPathNameByHandle(handle, buffer, needed, 0);
            return written is 0 || written >= needed ? null : WithoutPrefix(Marshal.PtrToStringUni(buffer, int.CreateChecked(written)));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Returns a folder's full path with the <c>\\?\</c> prefix (<c>\\?\UNC\</c> for a share), which lifts the
    /// limit of 260 characters on a path.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The prefixed path; a path that has a prefix already as it is.</returns>
    internal static string ExtendedPath(string folder)
    {
        var full = Path.GetFullPath(folder);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>Removes the <c>\\?\</c> prefix of a final path: <c>\\?\C:\x</c> becomes <c>C:\x</c>, and
    /// <c>\\?\UNC\server\share</c> becomes <c>\\server\share</c>.</summary>
    /// <param name="path">The final path.</param>
    /// <returns>The path without its prefix.</returns>
    internal static string WithoutPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }
}
