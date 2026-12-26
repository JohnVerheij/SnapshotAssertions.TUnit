using System;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// One atomic write of a file (<see cref="AtomicFile"/>): a temporary file in its folder is written and then moved over it.
/// The temporary name is a GUID alone, not the target's name with a suffix, so that a name close to the file system's limit
/// for one name still gets a temporary file, and parallel writers of different files never meet on one.
/// <para>
/// A replacement gets the access of the file it replaces. That is read before the temporary file is created, again once it
/// is written, and again just before each attempt to move it. When it is another one by then, also because there is a file
/// now, the temporary file is deleted and the write starts over with a new one: so a replacement never has a mix of two
/// moments, and access that changes meanwhile is kept. Only a change after the last read is not. A file that is gone by then
/// is refused.
/// </para>
/// <para>
/// The temporary file of a file that exists lets no one in whom that file does not. It is created for its user only, and gets
/// the access once it is written and the access is read again (<see cref="UnixReplacementAccess"/>,
/// <see cref="WindowsReplacementAccess"/>). On Windows it also stays open until it replaced the file, and no one else can open
/// it to read or write it before that, whatever its rules are or its folder passes on; who opens the file in the instant
/// after the replacement can be refused and must try again. In a Windows folder that lets no one set access rules it has the
/// folder's from the start, and nothing is written to it unless the file has the same. On macOS an entry that the folder
/// passes on to new files holds from the creation of the temporary file until it is removed, before anything is written: whom
/// it lets in could open the file in that instant, and keep it open. A file that does not exist gets the defaults of the folder
/// and the process, as any new file does.
/// </para>
/// <para>
/// A file that gets the access of a new one (<paramref name="keepAccess"/> is <see langword="false"/>) has nothing to protect:
/// on Windows its temporary file is closed before the move. An open file cannot be replaced, so the write of another process
/// that follows at once would have to try again.
/// </para>
/// </summary>
/// <param name="path">The full path of the file. For a link, the access is that of the file it leads to; the link itself
/// becomes a file.</param>
/// <param name="bytes">The file's new bytes.</param>
/// <param name="keepAccess">Whether the file keeps the access of the file it replaces, or gets that of a new file.</param>
/// <param name="replacing">The bytes the file was read with, which it must still hold just before it is replaced, and not as a
/// link, or <see langword="null"/> to replace it whatever it is and holds, or write it when there is none. A change in the
/// instant between that check and the replace is not seen.</param>
/// <param name="created">Called with the path of each temporary file before its content is written; for tests.</param>
/// <param name="move">Moves the temporary file over the file, or a stand-in in tests, such as one that fails at first.</param>
internal sealed class AtomicWrite(string path, ReadOnlyMemory<byte> bytes, bool keepAccess, byte[]? replacing, Func<string, Task>? created, Action<string, string> move)
{
    /// <summary>How often a write starts at most. Two or three times is enough when the access changes once meanwhile; a file
    /// whose access is another one each time is not replaced.</summary>
    internal const int MaxStarts = 100;

    /// <summary>The refusal for a file that changed while accept mode wrote it, with <c>{0}</c> for the file.</summary>
    private static readonly CompositeFormat ChangedMeanwhile = CompositeFormat.Parse("The file '{0}' changed while accept mode was writing it, as when an editor saves it: nothing was written. Build and run the tests again.");

    /// <summary>Whether the file was there at an earlier start.</summary>
    private bool _existed;

    /// <summary>Whether the write is refused when there is no file.</summary>
    private bool MustExist => _existed || replacing is not null;

    /// <summary>Writes the file.</summary>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    /// <exception cref="IOException">The file changed since it was read, or its access keeps changing.</exception>
    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        for (var start = 0; start < MaxStarts; start++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await TryReplaceAsync(cancellationToken).ConfigureAwait(false))
                return;
        }

        throw Changed();
    }

    /// <summary>Writes a temporary file and moves it over the file.</summary>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns><see langword="false"/> when the access of the file changed meanwhile: the write must start over.</returns>
    /// <exception cref="IOException">The file changed since it was read.</exception>
    private Task<bool> TryReplaceAsync(CancellationToken cancellationToken)
    {
        var temporaryPath = Path.Join(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".tmp");
        return OperatingSystem.IsWindows()
            ? TryReplaceOnWindowsAsync(temporaryPath, cancellationToken)
            : TryReplaceOnUnixAsync(temporaryPath, cancellationToken);
    }

    /// <summary>Writes a temporary file and moves it over the file, on Linux or macOS.</summary>
    /// <param name="temporaryPath">The temporary file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns><see langword="false"/> when the access of the file changed meanwhile.</returns>
    /// <exception cref="IOException">The file changed since it was read.</exception>
    [UnsupportedOSPlatform("windows")]
    private async Task<bool> TryReplaceOnUnixAsync(string temporaryPath, CancellationToken cancellationToken)
    {
        var replaced = keepAccess ? await UnixReplacementAccess.OfAsync(path, cancellationToken).ConfigureAwait(false) : null;
        ThrowIfGone(replaced is not null);

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (replaced is not null)
            options.UnixCreateMode = UnixReplacementAccess.OwnerOnly;
        var stream = new FileStream(temporaryPath, options);
        await using (stream.ConfigureAwait(false))
            return await OrDeleteAsync(temporaryPath, WriteAndMoveAsync, () => UnixReplacementAccess.TakeBack(path, stream.SafeFileHandle)).ConfigureAwait(false);

        async Task<bool> WriteAndMoveAsync()
        {
            // An entry that the folder passes on: on Linux the mode keeps it closed, on macOS it holds whatever the mode is.
            if (OperatingSystem.IsMacOS() && replaced is not null)
                UnixAccessLists.RemoveOnMac(path, stream.SafeFileHandle);
            await ReportCreatedAsync(temporaryPath).ConfigureAwait(false);
            await FillAsync(stream, cancellationToken).ConfigureAwait(false);

            return await IsUnchangedAsync().ConfigureAwait(false)
                && (replaced is not { } access || await access.TryGiveAsync(path, temporaryPath, stream.SafeFileHandle, cancellationToken).ConfigureAwait(false))
                && await TryMoveAsync(temporaryPath, IsUnchangedAsync, cancellationToken).ConfigureAwait(false);
        }

        async Task<bool> IsUnchangedAsync()
            => !keepAccess || await UnixReplacementAccess.OfAsync(path, cancellationToken).ConfigureAwait(false) == replaced;
    }

    /// <summary>Writes a temporary file and moves it over the file, on Windows.</summary>
    /// <param name="temporaryPath">The temporary file.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns><see langword="false"/> when the access rules of the file changed meanwhile.</returns>
    /// <exception cref="IOException">The file changed since it was read.</exception>
    /// <exception cref="UnauthorizedAccessException">The access rules of the file cannot be kept.</exception>
    [SupportedOSPlatform("windows")]
    private async Task<bool> TryReplaceOnWindowsAsync(string temporaryPath, CancellationToken cancellationToken)
    {
        var access = new WindowsReplacementAccess(path, temporaryPath, keepAccess);
        if (!access.FileExists && MustExist)
            access = await FileLookup.FindAsync(() => Task.FromResult(AccessWhenThere(temporaryPath)), FileLookup.Looks, cancellationToken).ConfigureAwait(false) ?? access;
        ThrowIfGone(access.FileExists);

        var stream = access.Create();
        await using (stream.ConfigureAwait(false))
            return await OrDeleteAsync(temporaryPath, WriteAndMoveAsync, () => access.TakeBack(stream)).ConfigureAwait(false);

        async Task<bool> WriteAndMoveAsync()
        {
            await ReportCreatedAsync(temporaryPath).ConfigureAwait(false);

            // The folder's rules can let someone in whom the file does not. Who may delete the temporary file can move it away
            // too, and then has what is written to it.
            if (access.HasRulesOfFolder && !access.TryGive(stream))
                return false;
            await FillAsync(stream, cancellationToken).ConfigureAwait(false);
            if (!keepAccess)
                await stream.DisposeAsync().ConfigureAwait(false);

            return access.TryGive(stream)
                && await TryMoveAsync(temporaryPath, () => Task.FromResult(access.IsUnchanged(stream)), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the access rules of the file on Windows when it is there.</summary>
    /// <param name="temporaryPath">The temporary file.</param>
    /// <returns>The rules, or <see langword="null"/> without a file.</returns>
    [SupportedOSPlatform("windows")]
    private WindowsReplacementAccess? AccessWhenThere(string temporaryPath)
        => new WindowsReplacementAccess(path, temporaryPath, keepAccess) is { FileExists: true } access ? access : null;

    /// <summary>Runs an attempt to replace the file, and deletes its temporary file unless that replaced the file.</summary>
    /// <param name="temporaryPath">The temporary file.</param>
    /// <param name="attempt">The attempt: returns <see langword="false"/> when the write must start over.</param>
    /// <param name="takeBack">Takes the access back that the temporary file got.</param>
    /// <returns>What the attempt returned.</returns>
    /// <exception cref="IOException">The attempt failed, or the temporary file cannot be deleted: starting over would leave
    /// one more each time.</exception>
    private static async Task<bool> OrDeleteAsync(string temporaryPath, Func<Task<bool>> attempt, Action takeBack)
    {
        bool replaced;
        try
        {
            replaced = await attempt().ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await DeleteAsync(temporaryPath, takeBack).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Why the attempt failed says more than that its temporary file is still there.
            }

            throw;
        }

        if (!replaced)
            await DeleteAsync(temporaryPath, takeBack).ConfigureAwait(false);
        return replaced;
    }

    /// <summary>Deletes a temporary file, trying again while another process, such as a virus scanner, holds it. Only when its
    /// access does not let its user delete it, that is taken back first: the delete can work while a change of the access does
    /// not, as on a file share that knows its user by another name.</summary>
    /// <param name="temporaryPath">The temporary file.</param>
    /// <param name="takeBack">Takes the access back that it got.</param>
    /// <returns>A task that completes when it is deleted.</returns>
    /// <exception cref="IOException">It cannot be deleted.</exception>
    private static async Task DeleteAsync(string temporaryPath, Action takeBack)
    {
        if (!File.Exists(temporaryPath))
            return;

        await SnapshotEvaluator.RetryTransientAsync(
            () =>
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (UnauthorizedAccessException)
                {
                    takeBack();
                    File.Delete(temporaryPath);
                }
            },
            temporaryPath,
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Tells a test that a temporary file is created.</summary>
    /// <param name="temporaryPath">The temporary file.</param>
    /// <returns>A task that completes when the test has done what it does then.</returns>
    private Task ReportCreatedAsync(string temporaryPath) => created is null ? Task.CompletedTask : created(temporaryPath);

    /// <summary>Writes the content to the temporary file.</summary>
    /// <param name="stream">The temporary file, open.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that completes when the content is written.</returns>
    private async Task FillAsync(FileStream stream, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves the written temporary file over the file, trying again while another process blocks that. The access and
    /// the content of the file are checked before each attempt: both can change while the move is blocked.</summary>
    /// <param name="temporaryPath">The temporary file.</param>
    /// <param name="isUnchanged">Returns whether the access of the file is still the one that the temporary file has.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns><see langword="false"/> when the access is another one.</returns>
    /// <exception cref="IOException">The file changed since it was read.</exception>
    private async Task<bool> TryMoveAsync(string temporaryPath, Func<Task<bool>> isUnchanged, CancellationToken cancellationToken)
    {
        var unchanged = false;
        var holds = true;
        await SnapshotEvaluator.RetryTransientAsync(
            async () =>
            {
                unchanged = await isUnchanged().ConfigureAwait(false);
                holds = !unchanged || replacing is null || await HoldsAsync(replacing, cancellationToken).ConfigureAwait(false);
                if (unchanged && holds)
                    move(temporaryPath, path);
            },
            path,
            cancellationToken).ConfigureAwait(false);
        return holds ? unchanged : throw Changed();
    }

    /// <summary>Returns whether the file holds the given bytes, and is not a link, which the replace would turn into a file. The
    /// read shares the file with every other use, so that it neither fails on a file that an editor has open nor makes the
    /// editor's save fail.</summary>
    /// <param name="expected">The bytes.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns><see langword="true"/> when it holds exactly these bytes.</returns>
    private async Task<bool> HoldsAsync(byte[] expected, CancellationToken cancellationToken)
        => new FileInfo(path).LinkTarget is null
        && (await BaselineReader.ReadAllBytesOnceAsync(path, cancellationToken).ConfigureAwait(false)).AsSpan().SequenceEqual(expected);

    /// <summary>Refuses a file that was there and is gone, before anything is written: neither the access it had nor that of a
    /// new file is right for its content then, and either can let in someone whom the other kept out.</summary>
    /// <param name="exists">Whether the file exists.</param>
    /// <exception cref="IOException">The file is gone.</exception>
    private void ThrowIfGone(bool exists)
    {
        if (!exists && MustExist)
            throw Changed();
        _existed = exists;
    }

    /// <summary>Returns the exception for a file that changed while accept mode was writing it.</summary>
    /// <returns>The exception.</returns>
    private IOException Changed() => new(string.Format(CultureInfo.InvariantCulture, ChangedMeanwhile, MessageText.EscapeLineBreaks(path)));
}
