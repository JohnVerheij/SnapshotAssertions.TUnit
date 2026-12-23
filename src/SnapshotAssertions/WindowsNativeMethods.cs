using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SnapshotAssertions;

/// <summary>
/// The calls into the system that .NET has no API for on Windows: the final path of a folder, as the system resolves it
/// (links, junctions, short names, substituted drives), a handle that keeps the lock folder in its place, and the access
/// rules of a file, set as they are. Every parameter is a pointer, a handle, a number or an array of bytes, so the calls need
/// no unsafe code and work under Native AOT.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsNativeMethods
{
    /// <summary>The handle that <see cref="CreateFile"/> returns when it fails.</summary>
    internal static readonly IntPtr InvalidHandle = new(-1);

    /// <summary>The system library that holds the file functions.</summary>
    private const string Kernel32 = "kernel32.dll";

    /// <summary>Opens a file or a folder (<c>CreateFileW</c>).</summary>
    /// <param name="fileName">The path, as a null-terminated UTF-16 string.</param>
    /// <param name="access">The access asked for.</param>
    /// <param name="share">What others may do with it meanwhile.</param>
    /// <param name="security">Zero.</param>
    /// <param name="creation">What to do when it exists or not.</param>
    /// <param name="flags">Flags, such as the one that opens a folder.</param>
    /// <param name="template">Zero.</param>
    /// <returns>The handle, to close with <see cref="CloseHandle"/>, or <see cref="InvalidHandle"/>.</returns>
    [DllImport(Kernel32, EntryPoint = "CreateFileW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern IntPtr CreateFile(IntPtr fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    /// <summary>Writes the final path of an open file or folder (<c>GetFinalPathNameByHandleW</c>).</summary>
    /// <param name="file">The handle.</param>
    /// <param name="path">The buffer for the path, as UTF-16 characters.</param>
    /// <param name="length">The buffer's length in characters.</param>
    /// <param name="flags">0: the normalized path with a drive letter.</param>
    /// <returns>The path's length without the terminating null; the length needed with it when the buffer is too small;
    /// 0 on failure.</returns>
    [DllImport(Kernel32, EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern uint GetFinalPathNameByHandle(IntPtr file, IntPtr path, uint length, uint flags);

    /// <summary>Sets the security of an open file exactly as given (<c>SetKernelObjectSecurity</c>). The functions that .NET uses
    /// make the inherited rules anew from the file's folder.</summary>
    /// <param name="file">The file, opened with the right to change its rules.</param>
    /// <param name="parts">The parts to set.</param>
    /// <param name="descriptor">The security descriptor, in its binary form.</param>
    /// <returns>Zero when it fails.</returns>
    [DllImport("advapi32.dll", EntryPoint = "SetKernelObjectSecurity", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int SetKernelObjectSecurity(SafeFileHandle file, int parts, byte[] descriptor);

    /// <summary>Closes a handle (<c>CloseHandle</c>).</summary>
    /// <param name="handle">The handle.</param>
    /// <returns>Not zero on success.</returns>
    [DllImport(Kernel32, EntryPoint = "CloseHandle")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int CloseHandle(IntPtr handle);
}
