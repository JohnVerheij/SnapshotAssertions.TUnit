using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CoreAssertions;
using SnapshotAssertions.Render;
using TUnit.Assertions.Exceptions;

namespace SnapshotAssertions.Tests;

/// <summary>Checks <c>MatchesSnapshot(...)</c> and <c>MatchesSnapshotFile(...)</c> on <c>Assert.That(value)</c> of
/// CoreAssertions, in a test framework that only throws. The tests in MSTest, NUnit and xUnit.net check the real ones.</summary>
[Timeout(15_000)]
internal sealed class SnapshotCheckTests
{
    private static readonly SnapshotOptions IgnoreCase = SnapshotOptions.Default with { Normalizer = static text => text.ToUpperInvariant() };

    /// <summary>A text that matches gives the text back.</summary>
    [Test]
    public async Task MatchesSnapshot_Match_ReturnsTheValue(CancellationToken cancellationToken)
    {
        using var folder = new TemporaryFolder();
        await File.WriteAllTextAsync(folder.Expected, "a\n", cancellationToken);

        var value = await new FakeFramework().That("a\n").MatchesSnapshot().AtPath(folder.Expected);

        await Assert.That(value).IsEqualTo("a\n");
    }

    /// <summary>The whole failure message: what was expected, both paths, the difference, how to accept it, and the call.</summary>
    [Test]
    public async Task MatchesSnapshot_Mismatch_MessageIsPinned(CancellationToken cancellationToken)
    {
        using var folder = new TemporaryFolder();
        await File.WriteAllTextAsync(folder.Expected, "a\nb\n", cancellationToken);

        var message = await FailureOfAsync(async () => await new FakeFramework().That("a\nc\n").MatchesSnapshotFile(folder.Expected).Because("it is public"));

        await Assert.That(message).IsEqualTo(
            "Expected to match the snapshot baseline, because it is public\n"
            + "but the snapshot did not match the baseline.\n"
            + $"  Expected: {folder.Expected}\n"
            + $"  Actual:   {folder.Actual}\n"
            + "\n"
            + " a\n"
            + "-b\n"
            + "+c\n"
            + "\n"
            + "To accept the change, copy the actual file over the expected file\n"
            + "(for an .expected.txt file in the build output's Snapshots/ folder, over the one at the matching path in the project's Snapshots/ folder),\n"
            + "or set SNAPSHOT_ACCEPT=1 (in a non-CI shell) to accept automatically.\n"
            + "\n"
            + $"at Assert.That(value).MatchesSnapshotFile(\"{folder.Expected}\")");
    }

    /// <summary>Without a name the file is that of the running test. The test is the one that awaits the assertion.</summary>
    [Test]
    public async Task MatchesSnapshot_NoName_IsTheFileOfTheTest(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var framework = new FakeFramework(new RunningTest { FullClassName = "Shop.Tests.NoSuchTests", MethodName = "Ships", MethodArguments = ["nl"] });

        var message = await FailureOfAsync(async () => await framework.That("a").MatchesSnapshot());

        await Assert.That(message).Contains("but the snapshot baseline does not exist.\n");
        await Assert.That(message).Contains(Path.DirectorySeparatorChar + "NoSuchTests.Ships.");
        await Assert.That(message).EndsWith("\n\nat Assert.That(value).MatchesSnapshot()");
        DeleteActual(message);
    }

    /// <summary>The name, the options and the scrubbers count, in each way to write them, and the message shows the call as it
    /// was written.</summary>
    [Test]
    [Arguments(0, ".MatchesSnapshot(\"no-such-snapshot\")")]
    [Arguments(1, ".MatchesSnapshot(\"no-such-snapshot\", options)")]
    [Arguments(2, ".MatchesSnapshot(options).WithName(\"no-such-snapshot\")")]
    [Arguments(3, ".MatchesSnapshot().WithOptions(...).WithScrubber(...).WithName(\"no-such-snapshot\")")]
    public async Task MatchesSnapshot_Name_IsInTheMessage(int form, string call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const string Name = "no-such-snapshot";
        var subject = new FakeFramework().That("a");
        var assertion = form switch
        {
            0 => subject.MatchesSnapshot(Name),
            1 => subject.MatchesSnapshot(Name, IgnoreCase),
            2 => subject.MatchesSnapshot(IgnoreCase).WithName(Name),
            _ => subject.MatchesSnapshot().WithOptions(IgnoreCase).WithScrubber(Scrubbers.Default).WithName(Name),
        };

        await Assert.That(await FailureOfAsync(async () => await assertion)).EndsWith("\n\nat Assert.That(value)" + call);
    }

    /// <summary>Options and scrubbers change what is compared, in each way to write them.</summary>
    [Test]
    public async Task MatchesSnapshot_OptionsAndScrubbers_AreUsed(CancellationToken cancellationToken)
    {
        using var folder = new TemporaryFolder();
        await File.WriteAllTextAsync(folder.Expected, "id <guid:0>\n", cancellationToken);
        var framework = new FakeFramework();
        const string Text = "ID 3f2504e0-4f89-41d3-9a0c-0305e82c3301\n";

        await framework.That(Text).MatchesSnapshotFile(folder.Expected, IgnoreCase).WithScrubber(Scrubbers.Default);
        await framework.That(Text).MatchesSnapshot(IgnoreCase).WithScrubber(Scrubbers.Guid).WithScrubber(Scrubbers.Default).AtPath(folder.Expected);
        var message = await FailureOfAsync(async () => await framework.That(Text).MatchesSnapshotFile(folder.Expected).WithScrubber(Scrubbers.Default));

        await Assert.That(message).Contains("-id <guid:0>\n+ID <guid:0>\n");
    }

    /// <summary>A renderer or a function gives the text of any value.</summary>
    [Test]
    public async Task MatchesSnapshot_Renderer_ComparesItsText(CancellationToken cancellationToken)
    {
        using var folder = new TemporaryFolder();
        await File.WriteAllTextAsync(folder.Expected, "42", cancellationToken);
        var framework = new FakeFramework();

        await Assert.That(await framework.That(42).MatchesSnapshot(static value => $"{value}").AtPath(folder.Expected)).IsEqualTo(42);
        await Assert.That(await framework.That(42).MatchesSnapshot(Renderer.For<int>(static value => $"{value}")).AtPath(folder.Expected)).IsEqualTo(42);
        var function = await FailureOfAsync(async () => await framework.That(42).MatchesSnapshot(static _ => "43").AtPath(folder.Expected));
        var renderer = await FailureOfAsync(async () => await framework.That(42).MatchesSnapshot(Renderer.For<int>(static _ => "43")).AtPath(folder.Expected));

        await Assert.That(function).EndsWith("\n\nat Assert.That(value).MatchesSnapshot(render).AtPath(\"" + folder.Expected + "\")");
        await Assert.That(renderer).EndsWith("\n\nat Assert.That(value).MatchesSnapshot(renderer).AtPath(\"" + folder.Expected + "\")");
    }

    /// <summary>A value or a text that is <see langword="null"/> fails the assertion; what a renderer throws comes as it
    /// is.</summary>
    [Test]
    public async Task MatchesSnapshot_NullOrThrowingRenderer(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var framework = new FakeFramework();
        string? text = null;

        var noText = await FailureOfAsync(async () => await framework.That(text).MatchesSnapshot("name"));
        var noValue = await FailureOfAsync(async () => await framework.That<Version>(null).MatchesSnapshot(static version => $"{version}"));
        var noRendered = await FailureOfAsync(async () => await framework.That(1).MatchesSnapshot(static _ => null!));
        var thrown = await Assert.That(async () => await framework.That(1).MatchesSnapshot(static _ => throw new FormatException("bad"))).Throws<FormatException>();

        await Assert.That(noText).IsEqualTo("Expected to match the snapshot baseline\nbut it is null\n\nat Assert.That(value).MatchesSnapshot(\"name\")");
        await Assert.That(noValue).Contains("\nbut it is null\n");
        await Assert.That(noRendered).Contains("\nbut the renderer returned null\n");
        await Assert.That(thrown!.Message).IsEqualTo("bad");
    }

    /// <summary>An option can follow the reason.</summary>
    [Test]
    public async Task Because_BeforeAnOption(CancellationToken cancellationToken)
    {
        using var folder = new TemporaryFolder();
        await File.WriteAllTextAsync(folder.Expected, "b\n", cancellationToken);

        var file = await FailureOfAsync(async () => await new FakeFramework().That("a").MatchesSnapshot().Because("it is public").AtPath(folder.Expected));
        var inline = await FailureOfAsync(async () => await new FakeFramework().That("a").MatchesInlineSnapshot("b").Because("it is public").WithOptions(SnapshotOptions.Default));

        await Assert.That(file).StartsWith("Expected to match the snapshot baseline, because it is public\nbut ").And.EndsWith($"at Assert.That(value).MatchesSnapshot().AtPath(\"{folder.Expected}\")");
        await Assert.That(inline).StartsWith("Expected to match the inline snapshot, because it is public\nbut ").And.EndsWith("at Assert.That(value).MatchesInlineSnapshot(...).WithOptions(...)");
    }

    /// <summary>Each assertion stops when the running test is canceled, also when the text matches.</summary>
    [Test]
    public async Task CanceledTest_StopsTheAssertion(CancellationToken cancellationToken)
    {
        using var folder = new TemporaryFolder();
        await File.WriteAllTextAsync(folder.Expected, "begin\na\nend\n", cancellationToken);
        var subject = new FakeFramework(cancellationToken: new CancellationToken(canceled: true)).That("a");
        Func<Task>[] assertions =
        [
            async () => await subject.MatchesSnapshotFile(folder.Expected),
            async () => await subject.MatchesInlineSnapshot("a"),
            async () => await subject.MatchesDocumentBlock(folder.Expected, "begin", "end"),
        ];

        foreach (var assertion in assertions)
            await Assert.That(assertion).Throws<OperationCanceledException>();
    }

    /// <summary>An argument that is <see langword="null"/> is reported at the call.</summary>
    [Test]
    public async Task NullArgument_Throws(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var subject = new FakeFramework().That("a");
        Subject<string> none = null!;
        (Func<Assertion<string>> Call, string Parameter)[] calls =
        [
            (() => none.MatchesSnapshot(), "subject"),
            (() => subject.MatchesSnapshot((string)null!), "snapshotName"),
            (() => subject.MatchesSnapshot((SnapshotOptions)null!), "options"),
            (() => subject.MatchesSnapshot(null!, IgnoreCase), "snapshotName"),
            (() => subject.MatchesSnapshot("name", null!), "options"),
            (() => subject.MatchesSnapshot((SnapshotRenderer<string>)null!), "renderer"),
            (() => subject.MatchesSnapshot((Func<string, string>)null!), "render"),
            (() => subject.MatchesSnapshotFile(null!), "filePath"),
            (() => subject.MatchesSnapshotFile(null!, IgnoreCase), "filePath"),
            (() => subject.MatchesSnapshotFile("path", null!), "options"),
            (() => subject.MatchesSnapshot().WithName(null!), "snapshotName"),
            (() => subject.MatchesSnapshot().AtPath(null!), "filePath"),
            (() => subject.MatchesSnapshot().WithOptions(null!), "options"),
            (() => subject.MatchesSnapshot().WithScrubber(null!), "scrubber"),
            (() => subject.MatchesInlineSnapshot("a").WithOptions(null!), "options"),
            (() => subject.MatchesInlineSnapshot("a").WithScrubber(null!), "scrubber"),
            (() => subject.MatchesDocumentBlock(null!, "b", "e"), "documentPath"),
        ];

        foreach (var (call, parameter) in calls)
        {
            var exception = await Assert.That(call).Throws<ArgumentNullException>();
            await Assert.That(exception!.ParamName).IsEqualTo(parameter);
        }
    }

    /// <summary>Returns the message of an assertion that fails.</summary>
    /// <param name="assertion">Awaits the assertion.</param>
    /// <returns>The message.</returns>
    internal static async Task<string> FailureOfAsync(Func<Task> assertion)
    {
        var exception = await Assert.That(assertion).Throws<AssertionException>();
        return exception!.Message;
    }

    /// <summary>Deletes the actual file that a failure message names.</summary>
    /// <param name="message">The message.</param>
    private static void DeleteActual(string message)
    {
        const string Label = "  Actual:   ";
        var start = message.IndexOf(Label, StringComparison.Ordinal) + Label.Length;
        File.Delete(message.AsSpan(start)[..message.AsSpan(start).IndexOf('\n')].ToString());
    }

    /// <summary>A folder with a baseline, deleted at the end of the test.</summary>
    private sealed class TemporaryFolder : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("snapshot-check-").FullName;

        /// <summary>The path of the baseline.</summary>
        internal string Expected => Path.Combine(_folder, "x.expected.txt");

        /// <summary>The path of the actual file.</summary>
        internal string Actual => Path.Combine(_folder, "x.actual.txt");

        /// <inheritdoc/>
        public void Dispose() => Directory.Delete(_folder, recursive: true);
    }
}
