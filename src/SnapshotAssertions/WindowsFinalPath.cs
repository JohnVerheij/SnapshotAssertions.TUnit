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

    /// <summary>Let others read, write, delete and rename meanwhile.</summary>
    private const uint ShareAll = 0x1 | 0x2 | 0x4;

    /// <summary>Open only what exists.</summary>
    private const uint OpenExisting = 3;

    /// <summary>Open a folder.</summary>
    private const uint BackupSemantics = 0x02000000;

    /// <summary>Room for the longest path on Windows, 32,767 characters, and its terminating null.</summary>
    private const int MaxLength = 32_768;

    /// <summary>Returns the final path of a folder, or <see langword="null"/> when it cannot be opened (it does not exist) or
    /// has none that can be used.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The final path, without the <c>\\?\</c> prefix: <c>C:\...</c>, or <c>\\server\share\...</c>.</returns>
    internal static string? Of(string folder)
    {
        var handle = Open(folder, ReadAttributes, ShareAll);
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

    /// <summary>Opens a folder that exists.</summary>
    /// <param name="folder">The folder.</param>
    /// <param name="access">The access to ask for.</param>
    /// <param name="share">What others may do with the folder while the handle is open.</param>
    /// <returns>The handle, to close, or <see cref="WindowsNativeMethods.InvalidHandle"/> when the folder cannot be opened, with
    /// the reason in <see cref="Marshal.GetLastPInvokeError"/>.</returns>
    internal static IntPtr Open(string folder, uint access, uint share)
    {
        var name = Marshal.StringToHGlobalUni(ExtendedPath(folder));
        try
        {
            return WindowsNativeMethods.CreateFile(name, access, share, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(name);
        }
    }

    /// <summary>Reads the final path of an open folder.</summary>
    /// <param name="handle">The folder.</param>
    /// <returns>The path without its prefix, or <see langword="null"/> when it cannot be read.</returns>
    internal static string? Read(IntPtr handle)
    {
        var buffer = Marshal.AllocHGlobal(MaxLength * sizeof(char));
        try
        {
            var length = WindowsNativeMethods.GetFinalPathNameByHandle(handle, buffer, MaxLength, 0);
            return length is 0 or >= MaxLength ? null : WithoutPrefix(Marshal.PtrToStringUni(buffer, int.CreateChecked(length)));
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
    /// <returns>The path without its prefix, or <see langword="null"/> when that is not a full path: a folder that a Windows
    /// container shares with its host can have the final path <c>\\?\ContainerMappedDirectories\...</c>, which opens
    /// nothing.</returns>
    internal static string? WithoutPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        var plain = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        return Path.IsPathFullyQualified(plain) ? plain : null;
    }
}
