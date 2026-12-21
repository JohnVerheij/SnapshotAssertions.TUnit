using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SnapshotAssertions;
using TUnit.Assertions.Exceptions;
using TUnit.Assertions.Sources;

namespace SnapshotAssertions.TUnit.Tests;

/// <summary>
/// Drives <see cref="InlineSnapshotAssertion"/> the way a user does, with the accept variables set in the real process.
/// Each assertion is built with the site the compiler would record, pointing at a temporary C# file, so a failing or
/// accepted snapshot never touches this repository's sources. The tests change process-wide state, so each one runs alone and
/// restores the variables afterwards.
/// </summary>
[NotInParallel]
[Timeout(15_000)]
internal sealed class InlineAcceptEndToEndTests
{
    private const string Source = "class C\n{\n    void T()\n    {\n        Assert.That(x).MatchesInlineSnapshot(\"old\");\n    }\n}\n";

    private static readonly string[] Variables =
    [
        SnapshotAcceptMode.AcceptVariableName,
        SnapshotAcceptMode.CiVariableName,
        SnapshotAcceptMode.AzurePipelinesVariableName,
        SnapshotAcceptMode.AllowInCiVariableName,
    ];

    private readonly Dictionary<string, string?> _saved = new(StringComparer.Ordinal);
    private string? _directory;

    /// <summary>Remembers the variables and clears them, and creates the temporary folder.</summary>
    /// <param name="ct">The token.</param>
    [Before(Test)]
    public void SetUp(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var name in Variables)
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }

        _directory = Directory.CreateTempSubdirectory("inline-end-to-end-").FullName;
    }

    /// <summary>Restores the variables and removes the temporary folder.</summary>
    /// <param name="ct">The token.</param>
    [After(Test)]
    public void TearDown(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var name in Variables)
            Environment.SetEnvironmentVariable(name, _saved[name]);
        Directory.Delete(_directory!, recursive: true);
    }

    /// <summary>Without accept mode a different value fails with the diff and leaves the file as it is.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task NoAccept_Mismatch_Fails(CancellationToken ct)
    {
        var path = await WriteSourceAsync(ct);

        var exception = await Assert.That(async () => await Inline(Assert.That("new"), "\"old\"", path))
            .Throws<AssertionException>();

        await Assert.That(exception!.Message).Contains("Inline snapshot did not match.").And.Contains("-old").And.Contains("+new");
        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Source);
    }

    /// <summary>With accept mode the value is written into the call, scrubbed, and the assertion passes.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_WritesTheScrubbedValue(CancellationToken ct)
    {
        var path = await WriteSourceAsync(ct);
        Environment.SetEnvironmentVariable(SnapshotAcceptMode.AcceptVariableName, "1");

        await Inline(Assert.That("id=11111111-2222-3333-4444-555555555555"), "\"old\"", path)
            .WithScrubber(Scrubbers.Guid);

        await Assert.That(await File.ReadAllTextAsync(path, ct)).Contains("MatchesInlineSnapshot(\"id=<guid:0>\");");
    }

    /// <summary>In CI accept mode is off unless lifted: the value is not written and the assertion fails.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_InCi_NotWritten(CancellationToken ct)
    {
        var path = await WriteSourceAsync(ct);
        Environment.SetEnvironmentVariable(SnapshotAcceptMode.AcceptVariableName, "1");
        Environment.SetEnvironmentVariable(SnapshotAcceptMode.CiVariableName, "true");

        await Assert.That(async () => await Inline(Assert.That("new"), "\"old\"", path))
            .Throws<AssertionException>();

        await Assert.That(await File.ReadAllTextAsync(path, ct)).IsEqualTo(Source);
    }

    /// <summary>A refusal propagates as its own exception, not as a failed assertion.</summary>
    /// <param name="ct">The test's token.</param>
    [Test]
    public async Task Accept_Refusal_Propagates(CancellationToken ct)
    {
        var path = await WriteSourceAsync(ct);
        Environment.SetEnvironmentVariable(SnapshotAcceptMode.AcceptVariableName, "1");

        var exception = await Assert.That(async () => await Inline(Assert.That("new"), "Constant", path))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("its expected value is Constant, not a string literal");
    }

    /// <summary>Builds the assertion for the call on line 5 of a source file, which holds <c>"old"</c>.</summary>
    /// <param name="source">The value's source.</param>
    /// <param name="expression">The expected expression the compiler would record.</param>
    /// <param name="path">The source file.</param>
    /// <returns>The assertion.</returns>
    private static InlineSnapshotAssertion Inline(ValueAssertion<string> source, string expression, string path)
        => new(source.Context, new InlineSnapshotSite
        {
            MethodName = "MatchesInlineSnapshot",
            FilePath = path,
            LineNumber = 5,
            MemberName = "T",
            Expected = "old",
            ExpectedExpression = expression,
        });

    /// <summary>Writes the temporary source file.</summary>
    /// <param name="ct">The test's token.</param>
    /// <returns>Its path.</returns>
    private async Task<string> WriteSourceAsync(CancellationToken ct)
    {
        var path = Path.Combine(_directory!, "CallTests.cs");
        await File.WriteAllTextAsync(path, Source, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
        CompiledSourceChecksums.Register(path, CompiledSourceChecksums.Of(await File.ReadAllBytesAsync(path, ct)));
        return path;
    }
}
