using System.Diagnostics;
using System.Linq;

namespace Smoke.Consumer;

/// <summary>
/// Runs accept mode as a consumer does, in processes of its own because it is an environment variable: the test executable
/// starts itself for one test, without a baseline, then with <c>SNAPSHOT_ACCEPT</c>, and then again without. No build is in
/// between, so the last run passes only when accept mode also wrote the copy of the baseline in the output directory.
/// </summary>
[Category("ConsumerSurface")]
internal sealed class AcceptModeSmokeTests
{
    /// <summary>The variable that names the snapshot for the started process.</summary>
    private const string NameVariable = "SMOKE_SNAPSHOT_NAME";

    /// <summary>The exit code of Microsoft.Testing.Platform for a run with a failed test.</summary>
    private const int TestFailed = 2;

    /// <summary>A run without a build passes after an accept, for the string and the renderer assertion.</summary>
    [Test]
    [Timeout(90_000)]
    public async Task Accept_ThenARunWithoutABuild_Passes(CancellationToken cancellationToken)
    {
        var name = "AcceptSmoke_" + Guid.NewGuid().ToString("N");
        var projectSnapshots = Path.Combine((AppContext.GetData("SnapshotAssertions.ProjectDirectory") as string)!, "Snapshots");
        var outputSnapshots = Path.Combine(AppContext.BaseDirectory, "Snapshots");
        try
        {
            await Assert.That(await RunAsync(name, accept: false, cancellationToken)).IsEqualTo(TestFailed);
            await Assert.That(await RunAsync(name, accept: true, cancellationToken)).IsEqualTo(0);
            await Assert.That(Directory.GetFiles(projectSnapshots, name + "*")).Count().IsEqualTo(2);
            await Assert.That(await RunAsync(name, accept: false, cancellationToken)).IsEqualTo(0);
        }
        finally
        {
            Clean(projectSnapshots, name);
            Clean(outputSnapshots, name);
        }
    }

    /// <summary>The test that the started process runs. Explicit, so that no other run includes it.</summary>
    [Test]
    [Explicit]
    [Timeout(30_000)]
    public async Task StartedByTheTestAbove(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = Environment.GetEnvironmentVariable(NameVariable)!;
        var content = "accepted\n";
        var value = 1;

        using (Assert.Multiple())
        {
            await Assert.That(content).MatchesSnapshot().WithName(name);
            await Assert.That(value).MatchesSnapshot(static _ => "rendered\n").WithName(name + ".rendered");
        }
    }

    private static async Task<int> RunAsync(string name, bool accept, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--treenode-filter");
        start.ArgumentList.Add($"/*/*/{nameof(AcceptModeSmokeTests)}/{nameof(StartedByTheTestAbove)}");
        start.Environment[NameVariable] = name;
        start.Environment["SNAPSHOT_ACCEPT"] = accept ? "1" : "0";
        start.Environment["SNAPSHOT_ACCEPT_IN_CI"] = accept ? "1" : "0";

        // The report of the started run is no part of this one.
        start.Environment.Remove("GITHUB_ACTIONS");
        start.Environment.Remove("GITHUB_STEP_SUMMARY");

        using var process = Process.Start(start)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            Console.WriteLine(await output + await error);
            return process.ExitCode;
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    private static void Clean(string folder, string name)
    {
        if (!Directory.Exists(folder))
            return;

        foreach (var file in Directory.GetFiles(folder, name + "*"))
            File.Delete(file);
        if (!Directory.EnumerateFileSystemEntries(folder).Any())
            Directory.Delete(folder);
    }
}
