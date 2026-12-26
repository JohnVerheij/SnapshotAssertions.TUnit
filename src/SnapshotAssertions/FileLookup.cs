using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SnapshotAssertions;

/// <summary>
/// Finds a file that another evaluation can replace at that moment, as when the test processes of two target frameworks
/// accept one baseline. On Windows the file can then be missing for an instant: about one in fifty thousand replacements
/// leaves such a gap, of ten to thirty milliseconds. An evaluation that would fail there on a missing file looks for it again
/// for about a tenth of a second first; one that goes on without the file, as accept mode does for a new baseline, does not
/// wait. Linux and macOS replace a file in one step.
/// </summary>
internal static class FileLookup
{
    /// <summary>The wait in milliseconds between two looks.</summary>
    private const int DelayMilliseconds = 20;

    /// <summary>How often this system needs to look for a file that must be there.</summary>
    internal static int Looks => OperatingSystem.IsWindows() ? 5 : 1;

    /// <summary>Looks for a file until it is there, at most a number of times.</summary>
    /// <typeparam name="T">What the look returns.</typeparam>
    /// <param name="look">Looks for the file: returns <see langword="null"/>, or throws a <see cref="FileNotFoundException"/>
    /// or <see cref="DirectoryNotFoundException"/>, when it is missing.</param>
    /// <param name="looks">How often to look at most: <see cref="Looks"/>, or once when a missing file is no failure.</param>
    /// <param name="cancellationToken">Cancels the wait between two looks.</param>
    /// <returns>What the look returned, or <see langword="null"/> when the file is missing.</returns>
    internal static async Task<T?> FindAsync<T>(Func<Task<T>> look, int looks, CancellationToken cancellationToken)
        where T : class?
    {
        for (var count = 1; count < looks; count++)
        {
            if (await LookAsync(look).ConfigureAwait(false) is { } found)
                return found;

            await Task.Delay(TimeSpan.FromMilliseconds(DelayMilliseconds), TimeProvider.System, cancellationToken).ConfigureAwait(false);
        }

        return await LookAsync(look).ConfigureAwait(false);
    }

    /// <summary>Looks for a file once.</summary>
    /// <typeparam name="T">What the look returns.</typeparam>
    /// <param name="look">Looks for the file.</param>
    /// <returns>What the look returned, or <see langword="null"/> when the file is missing.</returns>
    private static async Task<T?> LookAsync<T>(Func<Task<T>> look)
        where T : class?
    {
        try
        {
            return await look().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
