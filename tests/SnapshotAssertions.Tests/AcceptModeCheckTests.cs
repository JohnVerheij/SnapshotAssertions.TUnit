using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAssertions;

namespace SnapshotAssertions.Tests;

/// <summary>
/// Checks accept mode through the assertions on <c>Assert.That(value)</c> of CoreAssertions, as a user turns it on: with the
/// variables of this process. So each test runs alone and restores them, and every file is a temporary one.
/// </summary>
[NotInParallel]
[Timeout(15_000)]
internal sealed class AcceptModeCheckTests
{
    private static readonly string[] Variables =
    [
        SnapshotAcceptMode.AcceptVariableName,
        SnapshotAcceptMode.CiVariableName,
        SnapshotAcceptMode.AzurePipelinesVariableName,
        SnapshotAcceptMode.AllowInCiVariableName,
    ];

    private readonly Dictionary<string, string?> _saved = new(StringComparer.Ordinal);
    private object? _savedProject;
    private bool _savedCopies;
    private string? _folder;

    /// <summary>Remembers the variables, turns accept mode on, and creates the temporary folder.</summary>
    /// <param name="cancellationToken">The token of the test.</param>
    [Before(Test)]
    public void SetUp(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var name in Variables)
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }

        _savedProject = AppContext.GetData(SnapshotLocator.ProjectDirectoryKey);
        _savedCopies = SnapshotLocator.BuildCopiesBaselines();
        Environment.SetEnvironmentVariable(SnapshotAcceptMode.AcceptVariableName, "1");
        _folder = Directory.CreateTempSubdirectory("accept-mode-check-").FullName;
    }

    /// <summary>Restores the variables and removes the temporary folder.</summary>
    /// <param name="cancellationToken">The token of the test.</param>
    [After(Test)]
    public void TearDown(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var name in Variables)
            Environment.SetEnvironmentVariable(name, _saved[name]);
        AppContext.SetData(SnapshotLocator.ProjectDirectoryKey, _savedProject);
        AppContext.SetSwitch(SnapshotLocator.CopiesBaselinesKey, _savedCopies);
        Directory.Delete(_folder!, recursive: true);
    }

    /// <summary>A snapshot file that is missing or differs is written, scrubbed, and the next run matches it.</summary>
    /// <param name="before">The text of the file before, or <see langword="null"/> for no file.</param>
    /// <param name="cancellationToken">The token of the test.</param>
    [Test]
    [Arguments(null)]
    [Arguments("old\n")]
    public async Task MatchesSnapshot_WritesTheFile(string? before, CancellationToken cancellationToken)
    {
        var path = Path.Combine(_folder!, "order.expected.txt");
        if (before is not null)
            await File.WriteAllTextAsync(path, before, cancellationToken);
        var framework = new FakeFramework();

        await framework.That("id 3f2504e0-4f89-41d3-9a0c-0305e82c3301\n").MatchesSnapshotFile(path).WithScrubber(Scrubbers.Guid);

        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo("id <guid:0>\n");
        Environment.SetEnvironmentVariable(SnapshotAcceptMode.AcceptVariableName, null);
        await framework.That("id 11111111-2222-3333-4444-555555555555\n").MatchesSnapshotFile(path).WithScrubber(Scrubbers.Guid);
    }

    /// <summary>A snapshot with the name of the test, or a name of its own, is written to the project. The output folder, which
    /// the next run reads without a build, gets a copy.</summary>
    /// <param name="name">The name, or <see langword="null"/> for that of the test.</param>
    /// <param name="cancellationToken">The token of the test.</param>
    [Test]
    [Arguments(null)]
    [Arguments("named")]
    public async Task MatchesSnapshot_WithoutAPath_WritesTheFileOfTheProjectAndItsCopy(string? name, CancellationToken cancellationToken)
    {
        // The build records both for a test project. The class has a name of its own, as the copy goes to the real output folder.
        AppContext.SetData(SnapshotLocator.ProjectDirectoryKey, _folder);
        AppContext.SetSwitch(SnapshotLocator.CopiesBaselinesKey, true);
        var className = Path.GetFileName(_folder!).Replace('.', '-');
        var framework = new FakeFramework(new RunningTest { FullClassName = "Shop." + className, MethodName = "Loads" });
        var fileName = (name is null ? className + ".Loads" : className + name) + ".expected.txt";
        var copy = Path.Combine(AppContext.BaseDirectory, "Snapshots", fileName);

        try
        {
            var check = framework.That("order 1\n").MatchesSnapshot();
            await (name is null ? check : check.WithName(className + name));

            await Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder!, "Snapshots", fileName), cancellationToken)).IsEqualTo("order 1\n");
            await Assert.That(await File.ReadAllTextAsync(copy, cancellationToken)).IsEqualTo("order 1\n");
            Environment.SetEnvironmentVariable(SnapshotAcceptMode.AcceptVariableName, null);
            var again = framework.That("order 1\n").MatchesSnapshot();
            await (name is null ? again : again.WithName(className + name));
        }
        finally
        {
            File.Delete(copy);
        }
    }

    /// <summary>The literal in the call is written, scrubbed, and the assertion passes.</summary>
    /// <param name="cancellationToken">The token of the test.</param>
    [Test]
    public async Task MatchesInlineSnapshot_WritesTheLiteral(CancellationToken cancellationToken)
    {
        const string Source = "class C\n{\n    void T() => Assert.That(x).MatchesInlineSnapshot(\"old\");\n}\n";
        var path = Path.Combine(_folder!, "CallTests.cs");
        await File.WriteAllTextAsync(path, Source, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
        CompiledSourceChecksums.Register(path, CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(path, cancellationToken)));

        // The assertion that the compiler makes of the call in the temporary file.
        var site = new InlineSnapshotSite
        {
            MethodName = "MatchesInlineSnapshot",
            FilePath = path,
            LineNumber = 3,
            MemberName = "T",
            Expected = "old",
            ExpectedExpression = "\"old\"",
        };
        await new InlineSnapshotCheck(new FakeFramework().That("id 3f2504e0-4f89-41d3-9a0c-0305e82c3301"), site).WithScrubber(Scrubbers.Guid);

        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo(Source.Replace("old", "id <guid:0>", StringComparison.Ordinal));
    }

    /// <summary>The block between the markers is written, and the rest of the document stays.</summary>
    /// <param name="cancellationToken">The token of the test.</param>
    [Test]
    public async Task MatchesDocumentBlock_WritesTheBlock(CancellationToken cancellationToken)
    {
        var path = Path.Combine(_folder!, "manual.md");
        await File.WriteAllTextAsync(path, "# Orders\n<!-- b -->\nold\n<!-- e -->\nend\n", cancellationToken);

        await new FakeFramework().That("new\n").MatchesDocumentBlock(path, "<!-- b -->", "<!-- e -->");

        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo("# Orders\n<!-- b -->\nnew\n<!-- e -->\nend\n");
        File.Delete(await DocumentBlockEvaluator.LockFilePathAsync(path, cancellationToken));
    }

    /// <summary>In CI nothing is written, and a difference fails.</summary>
    /// <param name="cancellationToken">The token of the test.</param>
    [Test]
    public async Task InCi_NothingIsWritten(CancellationToken cancellationToken)
    {
        var path = Path.Combine(_folder!, "order.expected.txt");
        await File.WriteAllTextAsync(path, "old\n", cancellationToken);
        Environment.SetEnvironmentVariable(SnapshotAcceptMode.CiVariableName, "true");

        var message = await SnapshotCheckTests.FailureOfAsync(async () => await new FakeFramework().That("new\n").MatchesSnapshotFile(path));

        await Assert.That(message).Contains("\n-old\n+new\n");
        await Assert.That(await File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo("old\n");
    }
}
