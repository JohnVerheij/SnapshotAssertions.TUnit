using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// The checksums the compiler recorded for the source files of the test assemblies: a portable PDB holds, per source
/// document, the SHA-256 of the bytes it compiled, under the same path that <c>[CallerFilePath]</c> records. Accept mode
/// compares a source file with it to know whether the file is the text this build's line numbers refer to. Read once per
/// process from the PDB files next to the test binary and from the PDBs embedded in its assemblies.
/// </summary>
internal static class CompiledSourceChecksums
{
    /// <summary>The PDB hash algorithm identifier of SHA-256.</summary>
    private static readonly Guid Sha256Algorithm = new(0x8829d00f, 0x11b8, 0x4213, 0x87, 0x8b, 0x77, 0x0e, 0x85, 0x97, 0xac, 0x16);

    /// <summary>Checksums registered for a path directly, ahead of the PDBs; for tests, which compile no PDB for their
    /// temporary source files.</summary>
    private static readonly ConcurrentDictionary<string, RecordedChecksum> Registered = new(StringComparer.Ordinal);

    /// <summary>Lets one caller read the PDBs next to the test binary while the others wait.</summary>
    private static readonly SemaphoreSlim LoadGate = new(1, 1);

    /// <summary>The checksums of the PDBs next to the test binary, once read.</summary>
    private static Dictionary<string, RecordedChecksum>? s_fromPdbs;

    /// <summary>Returns the checksum the compiler recorded for a source file.</summary>
    /// <param name="recordedPath">The path as <c>[CallerFilePath]</c> recorded it.</param>
    /// <param name="cancellationToken">A token to cancel the wait for another caller's read.</param>
    /// <returns>What the PDBs record, or <see langword="null"/> when none records the file.</returns>
    internal static async Task<RecordedChecksum?> FindAsync(string recordedPath, CancellationToken cancellationToken)
    {
        if (Registered.TryGetValue(recordedPath, out var registered))
            return registered;
        var fromPdbs = Volatile.Read(ref s_fromPdbs) ?? await LoadOnceAsync(cancellationToken).ConfigureAwait(false);
        return fromPdbs.TryGetValue(recordedPath, out var fromPdb) ? fromPdb : null;
    }

    /// <summary>Reads the PDBs next to the test binary, the first time only.</summary>
    /// <param name="cancellationToken">A token to cancel the wait for another caller's read.</param>
    /// <returns>The checksums by document path.</returns>
    private static async Task<Dictionary<string, RecordedChecksum>> LoadOnceAsync(CancellationToken cancellationToken)
    {
        await LoadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var loaded = Volatile.Read(ref s_fromPdbs) ?? await LoadAsync(AppContext.BaseDirectory, TestAssemblyFile(Assembly.GetEntryAssembly())).ConfigureAwait(false);
            Volatile.Write(ref s_fromPdbs, loaded);
            return loaded;
        }
        finally
        {
            LoadGate.Release();
        }
    }

    /// <summary>Returns the running test assembly's file: the entry assembly, the test application under Microsoft.Testing
    /// Platform, by its name in the test binary's folder (a single-file host has no such file, and no PDB).</summary>
    /// <param name="entryAssembly">The entry assembly, or <see langword="null"/> when the process has none.</param>
    /// <returns>The file's path, or <see langword="null"/> without an entry assembly.</returns>
    internal static string? TestAssemblyFile(Assembly? entryAssembly)
    {
        var name = entryAssembly?.GetName().Name;
        return name is null ? null : Path.Combine(AppContext.BaseDirectory, name + ".dll");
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
    /// Reads the checksums the running test assembly vouches for, and those of its folder. The test assembly's own
    /// portable PDB (next to it or embedded) records the files it compiled, and no other PDB speaks for those; the other
    /// PDBs and assemblies of the folder record the files of the libraries it uses (an inline snapshot in a shared helper
    /// library). A test assembly without a readable portable PDB vouches for nothing, so nothing is returned: another PDB
    /// that records the same path cannot stand in for the build of the running tests. Without a test assembly (a host
    /// that has no entry assembly) the folder alone is read.
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <param name="testAssembly">The running test assembly's file, or <see langword="null"/> or empty without one.</param>
    /// <returns>The checksums by document path.</returns>
    internal static async Task<Dictionary<string, RecordedChecksum>> LoadAsync(string folder, string? testAssembly)
    {
        if (string.IsNullOrEmpty(testAssembly))
            return await LoadAsync(folder).ConfigureAwait(false);

        var own = new Dictionary<string, RecordedChecksum>(StringComparer.Ordinal);
        var pdb = Path.ChangeExtension(testAssembly, ".pdb");
        var hasPdbFile = File.Exists(pdb);
        await ReadAsync(hasPdbFile ? pdb : testAssembly, own, embedded: !hasPdbFile).ConfigureAwait(false);
        if (own.Count is 0)
            return own;

        var checksums = await LoadAsync(folder).ConfigureAwait(false);
        foreach (var (path, checksum) in own)
            checksums[path] = checksum;
        return checksums;
    }

    /// <summary>Reads the checksums of every source document of the PDB files in a folder, and of the PDBs embedded in
    /// the folder's assemblies that have no PDB file. A file that is not a portable PDB or an assembly is skipped.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The checksums by document path.</returns>
    internal static async Task<Dictionary<string, RecordedChecksum>> LoadAsync(string folder)
    {
        var checksums = new Dictionary<string, RecordedChecksum>(StringComparer.Ordinal);
        foreach (var pdb in Directory.EnumerateFiles(folder, "*.pdb"))
            await ReadAsync(pdb, checksums, embedded: false).ConfigureAwait(false);
        foreach (var assembly in Directory.EnumerateFiles(folder, "*.dll").Where(static assembly => !File.Exists(Path.ChangeExtension(assembly, ".pdb"))))
            await ReadAsync(assembly, checksums, embedded: true).ConfigureAwait(false);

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

    /// <summary>Reads the documents of a PDB file, or of the PDB embedded in an assembly.</summary>
    /// <param name="file">The PDB file or the assembly.</param>
    /// <param name="checksums">The checksums by document path.</param>
    /// <param name="embedded">Whether <paramref name="file"/> is an assembly with an embedded PDB.</param>
    /// <returns>A task that completes when the documents are read.</returns>
    private static async Task ReadAsync(string file, Dictionary<string, RecordedChecksum> checksums, bool embedded)
    {
        try
        {
            var stream = File.OpenRead(file);
            await using var disposeStream = stream.ConfigureAwait(false);
            if (embedded)
                ReadEmbedded(stream, checksums);
            else
                ReadDocuments(MetadataReaderProvider.FromPortablePdbStream(stream), checksums);
        }
        catch (Exception exception) when (IsUnreadable(exception))
        {
            // Not a portable PDB (a Windows PDB) or not an assembly, a damaged one, or not readable: it records no
            // checksums for us.
        }
    }

    /// <summary>Reads the documents of the portable PDB embedded in an assembly, if it has one.</summary>
    /// <param name="stream">The assembly.</param>
    /// <param name="checksums">The checksums by document path.</param>
    private static void ReadEmbedded(Stream stream, Dictionary<string, RecordedChecksum> checksums)
    {
        using var assembly = new PEReader(stream, PEStreamOptions.LeaveOpen);
        foreach (var entry in assembly.ReadDebugDirectory().Where(static entry => entry.Type is DebugDirectoryEntryType.EmbeddedPortablePdb))
            ReadDocuments(assembly.ReadEmbeddedPortablePdbDebugDirectoryData(entry), checksums);
    }

    /// <summary>Reads the documents of a portable PDB.</summary>
    /// <param name="provider">The PDB.</param>
    /// <param name="checksums">The checksums by document path.</param>
    private static void ReadDocuments(MetadataReaderProvider provider, Dictionary<string, RecordedChecksum> checksums)
    {
        using (provider)
        {
            var reader = provider.GetMetadataReader();
            foreach (var handle in reader.Documents)
            {
                var document = reader.GetDocument(handle);
                Add(checksums, reader.GetString(document.Name), ChecksumOf(reader.GetGuid(document.HashAlgorithm), reader.GetBlobBytes(document.Hash)));
            }
        }
    }
}
