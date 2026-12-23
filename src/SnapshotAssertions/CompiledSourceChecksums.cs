using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// The checksums the compiler recorded for the source files of the test assemblies: a portable PDB holds, per source
/// document, the SHA-256 of the bytes it compiled, under the same path that <c>[CallerFilePath]</c> records. Accept mode
/// compares a source file with it to know whether the file is the text this build's line numbers refer to. Read from the
/// assemblies loaded in the process from the test binary's folder, each with its own PDB, and read again when more are
/// loaded.
/// </summary>
internal static class CompiledSourceChecksums
{
    /// <summary>The PDB hash algorithm identifier of SHA-256.</summary>
    private static readonly Guid Sha256Algorithm = new(0x8829d00f, 0x11b8, 0x4213, 0x87, 0x8b, 0x77, 0x0e, 0x85, 0x97, 0xac, 0x16);

    /// <summary>Checksums registered for a path directly, ahead of the PDBs; for tests, which compile no PDB for their
    /// temporary source files.</summary>
    private static readonly ConcurrentDictionary<string, RecordedChecksum> Registered = new(StringComparer.Ordinal);

    /// <summary>Lets one caller read the PDBs while the others wait.</summary>
    private static readonly SemaphoreSlim LoadGate = new(1, 1);

    /// <summary>The checksums of the PDBs of the assemblies loaded so far, once read.</summary>
    private static Loaded? s_loaded;

    /// <summary>Returns the checksum the compiler recorded for a source file.</summary>
    /// <param name="recordedPath">The path as <c>[CallerFilePath]</c> recorded it.</param>
    /// <param name="cancellationToken">A token to cancel the wait for another caller's read.</param>
    /// <returns>What the PDBs record, or <see langword="null"/> when none records the file.</returns>
    internal static async Task<RecordedChecksum?> FindAsync(string recordedPath, CancellationToken cancellationToken)
    {
        if (Registered.TryGetValue(recordedPath, out var registered))
            return registered;
        var loaded = await CurrentAsync(cancellationToken).ConfigureAwait(false);
        return loaded.Checksums.TryGetValue(recordedPath, out var fromPdb) ? fromPdb : null;
    }

    /// <summary>Returns the checksums of the assemblies loaded now: those read before, or read again when an assembly was
    /// loaded since (a helper library that the test assembly uses later).</summary>
    /// <param name="cancellationToken">A token to cancel the wait for another caller's read.</param>
    /// <returns>The checksums, with the assemblies they were read from.</returns>
    private static async Task<Loaded> CurrentAsync(CancellationToken cancellationToken)
    {
        var loadedNow = AppDomain.CurrentDomain.GetAssemblies();
        var known = Volatile.Read(ref s_loaded);
        if (known is not null && known.LoadedCount == loadedNow.Length)
            return known;

        var assemblies = LoadedAssemblies(loadedNow, AppContext.BaseDirectory);
        if (known is not null && known.Covers(assemblies))
        {
            // Nothing new from the test binary's folder: remember the count, so that the next call needs no look.
            known = known with { LoadedCount = loadedNow.Length };
            Volatile.Write(ref s_loaded, known);
            return known;
        }

        await LoadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            known = Volatile.Read(ref s_loaded);
            if (known is null || !known.Covers(assemblies))
            {
                var checksums = await LoadForAsync(Assembly.GetEntryAssembly(), AppContext.BaseDirectory, assemblies).ConfigureAwait(false);
                known = new Loaded(checksums, [.. assemblies], loadedNow.Length);
                Volatile.Write(ref s_loaded, known);
            }

            return known;
        }
        finally
        {
            LoadGate.Release();
        }
    }

    /// <summary>Reads the checksums for a process with an entry assembly (the running test assembly), or without one: a
    /// test assembly whose file is not in the folder (a single-file host) vouches for nothing, so nothing is
    /// returned.</summary>
    /// <param name="entry">The entry assembly, or <see langword="null"/> when the process has none.</param>
    /// <param name="folder">The test binary's folder.</param>
    /// <param name="assemblies">The files of the loaded assemblies.</param>
    /// <returns>The checksums by document path.</returns>
    internal static async Task<Dictionary<string, RecordedChecksum>> LoadForAsync(Assembly? entry, string folder, IReadOnlyList<AssemblyFile> assemblies)
    {
        if (entry is null)
            return await LoadAsync(testAssembly: null, assemblies).ConfigureAwait(false);
        return FileOf(entry, folder) is { } file
            ? await LoadAsync(file, assemblies).ConfigureAwait(false)
            : new Dictionary<string, RecordedChecksum>(StringComparer.Ordinal);
    }

    /// <summary>Returns the files of loaded assemblies in a folder: an assembly whose file of its name is there (an
    /// assembly loaded from elsewhere, from memory or generated, has none).</summary>
    /// <param name="assemblies">The loaded assemblies.</param>
    /// <param name="folder">The folder: the test binary's.</param>
    /// <returns>Their files, each with the module version ID of the loaded assembly.</returns>
    internal static List<AssemblyFile> LoadedAssemblies(IEnumerable<Assembly> assemblies, string folder)
    {
        var files = new List<AssemblyFile>();
        foreach (var assembly in assemblies)
        {
            if (FileOf(assembly, folder) is { } file)
                files.Add(file);
        }

        return files;
    }

    /// <summary>Returns the file of a loaded assembly in a folder, by its name (a single-file host has no such file, and no
    /// PDB), with the module version ID of the loaded assembly, which the file must have.</summary>
    /// <param name="assembly">The assembly.</param>
    /// <param name="folder">The folder.</param>
    /// <returns>The file, or <see langword="null"/> when the folder has none of its name.</returns>
    internal static AssemblyFile? FileOf(Assembly assembly, string folder)
    {
        if (assembly.IsDynamic || assembly.GetName().Name is not { Length: > 0 } name)
            return null;
        var path = Path.Combine(folder, name + ".dll");
        return File.Exists(path) ? new AssemblyFile(path, assembly.ManifestModule.ModuleVersionId) : null;
    }

    /// <summary>Registers the checksum of a source file, as a build would have recorded it.</summary>
    /// <param name="recordedPath">The path as <c>[CallerFilePath]</c> would record it.</param>
    /// <param name="checksum">What the PDBs would record.</param>
    internal static void Register(string recordedPath, RecordedChecksum checksum) => Registered[recordedPath] = checksum;

    /// <summary>Registers the SHA-256 of a source file, as a build would have recorded it.</summary>
    /// <param name="recordedPath">The path as <c>[CallerFilePath]</c> would record it.</param>
    /// <param name="checksum">The SHA-256 as hexadecimal digits.</param>
    internal static void Register(string recordedPath, string checksum)
        => Register(recordedPath, new RecordedChecksum(RecordedChecksumState.Sha256, checksum));

    /// <summary>Returns the SHA-256 of bytes as hexadecimal digits, the form of a compiled checksum.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The checksum.</returns>
    internal static string Of(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>
    /// Reads the checksums that the running test assembly vouches for, and those of the other assemblies. The test
    /// assembly's own portable PDB records the files it compiled, and no other PDB speaks for those; the other assemblies'
    /// PDBs record the files of the libraries it uses (an inline snapshot in a shared helper library). A test assembly
    /// without a readable portable PDB vouches for nothing, so nothing is returned: another PDB that records the same path
    /// cannot stand in for the build of the running tests. Without a test assembly (a host that has no entry assembly) the
    /// other assemblies are read alone. Each PDB is the assembly's own (<see cref="ReadAsync"/>).
    /// </summary>
    /// <param name="testAssembly">The running test assembly's file, or <see langword="null"/> without one.</param>
    /// <param name="assemblies">The files of the loaded assemblies; the test assembly may be among them.</param>
    /// <returns>The checksums by document path.</returns>
    internal static async Task<Dictionary<string, RecordedChecksum>> LoadAsync(AssemblyFile? testAssembly, IReadOnlyList<AssemblyFile> assemblies)
    {
        var own = new Dictionary<string, RecordedChecksum>(StringComparer.Ordinal);
        if (testAssembly is { } test)
        {
            await ReadAsync(test, own).ConfigureAwait(false);
            if (own.Count is 0)
                return own;
        }

        var checksums = new Dictionary<string, RecordedChecksum>(StringComparer.Ordinal);
        foreach (var assembly in assemblies)
            await ReadAsync(assembly, checksums).ConfigureAwait(false);
        foreach (var (path, checksum) in own)
            checksums[path] = checksum;
        return checksums;
    }

    /// <summary>Adds a document's checksum, or marks it as conflicting when another PDB recorded a different one.</summary>
    /// <param name="checksums">The checksums by document path.</param>
    /// <param name="path">The document path.</param>
    /// <param name="checksum">What this PDB records.</param>
    internal static void Add(Dictionary<string, RecordedChecksum> checksums, string path, RecordedChecksum checksum)
    {
        if (checksums.TryGetValue(path, out var earlier) && earlier != checksum)
            checksum = new RecordedChecksum(RecordedChecksumState.Conflicting, string.Empty);
        checksums[path] = checksum;
    }

    /// <summary>Returns a document's checksum as hexadecimal digits when it is a SHA-256, the compiler's default.</summary>
    /// <param name="algorithm">The PDB hash algorithm identifier.</param>
    /// <param name="hash">The hash.</param>
    /// <returns>The checksum, or a state of another algorithm (such as SHA-1).</returns>
    internal static RecordedChecksum ChecksumOf(Guid algorithm, byte[] hash)
        => algorithm == Sha256Algorithm
            ? new RecordedChecksum(RecordedChecksumState.Sha256, Convert.ToHexString(hash))
            : new RecordedChecksum(RecordedChecksumState.OtherAlgorithm, string.Empty);

    /// <summary>Returns whether an exception from reading a file means the file records no checksums for accept mode:
    /// anything but a cancellation (not a portable PDB or an assembly, a damaged one, or a file that cannot be read).</summary>
    /// <param name="exception">The exception.</param>
    /// <returns><see langword="true"/> for such an exception.</returns>
    internal static bool IsUnreadable(Exception exception) => exception is not OperationCanceledException;

    /// <summary>
    /// Reads the documents of an assembly's own portable PDB: the PDB file next to it whose ID is the one the assembly
    /// records (a PDB of another build is passed over, and one that cannot be read too), else the PDB embedded in it. Only
    /// the assembly's folder is searched, not the path its build recorded. An assembly that is not the loaded one (another
    /// module version ID), and a file that is not an assembly, record nothing.
    /// </summary>
    /// <param name="assembly">The assembly's file.</param>
    /// <param name="checksums">The checksums by document path.</param>
    /// <returns>A task that completes when the documents are read.</returns>
    private static async Task ReadAsync(AssemblyFile assembly, Dictionary<string, RecordedChecksum> checksums)
    {
        try
        {
            var stream = File.OpenRead(assembly.Path);
            await using var disposeStream = stream.ConfigureAwait(false);
            using var reader = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var metadata = reader.GetMetadataReader();
            if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != assembly.ModuleVersionId)
                return;

            var folder = Path.GetDirectoryName(Path.GetFullPath(assembly.Path));
            MetadataReaderProvider? pdb = null;
            try
            {
                if (reader.TryOpenAssociatedPortablePdb(assembly.Path, path => OpenInFolder(path, folder), out pdb, out _) && pdb is not null)
                    ReadDocuments(pdb, checksums);
            }
            finally
            {
                pdb?.Dispose();
            }
        }
        catch (Exception exception) when (IsUnreadable(exception))
        {
            // Not an assembly, a damaged one, or not readable, or its PDB is not portable or damaged and it embeds none:
            // it records no checksums for us.
        }
    }

    /// <summary>Opens a PDB file when it is in the assembly's folder and can be opened.</summary>
    /// <param name="path">The PDB file.</param>
    /// <param name="folder">The assembly's folder.</param>
    /// <returns>The file, or <see langword="null"/>, so that the embedded PDB is read instead.</returns>
    internal static FileStream? OpenInFolder(string path, string? folder)
    {
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), folder, StringComparison.Ordinal))
            return null;
        try
        {
            return File.OpenRead(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Reads the documents of a portable PDB.</summary>
    /// <param name="provider">The PDB.</param>
    /// <param name="checksums">The checksums by document path.</param>
    private static void ReadDocuments(MetadataReaderProvider provider, Dictionary<string, RecordedChecksum> checksums)
    {
        var reader = provider.GetMetadataReader();
        foreach (var handle in reader.Documents)
        {
            var document = reader.GetDocument(handle);
            Add(checksums, reader.GetString(document.Name), ChecksumOf(reader.GetGuid(document.HashAlgorithm), reader.GetBlobBytes(document.Hash)));
        }
    }

    /// <summary>The file of a loaded assembly.</summary>
    /// <param name="Path">The file.</param>
    /// <param name="ModuleVersionId">The module version ID of the loaded assembly.</param>
    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct AssemblyFile(string Path, Guid ModuleVersionId);

    /// <summary>The checksums read from the PDBs of a set of assemblies.</summary>
    /// <param name="Checksums">The checksums by document path.</param>
    /// <param name="Assemblies">The assemblies they were read from.</param>
    /// <param name="LoadedCount">The number of assemblies loaded in the process then, so that a call that finds as many
    /// loaded skips the look for new ones.</param>
    internal sealed record Loaded(Dictionary<string, RecordedChecksum> Checksums, HashSet<AssemblyFile> Assemblies, int LoadedCount)
    {
        /// <summary>Returns whether the checksums were read from all of these assemblies.</summary>
        /// <param name="assemblies">The assemblies loaded now.</param>
        /// <returns><see langword="true"/> when no assembly is new.</returns>
        internal bool Covers(List<AssemblyFile> assemblies) => Assemblies.IsSupersetOf(assemblies);
    }
}
