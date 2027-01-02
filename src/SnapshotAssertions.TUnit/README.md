# SnapshotAssertions.TUnit

[![NuGet](https://img.shields.io/nuget/v/SnapshotAssertions.TUnit.svg)](https://www.nuget.org/packages/SnapshotAssertions.TUnit/)
[![Downloads](https://img.shields.io/nuget/dt/SnapshotAssertions.TUnit.svg)](https://www.nuget.org/packages/SnapshotAssertions.TUnit/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4.svg)](https://dotnet.microsoft.com/download/dotnet/10.0)

> **Scope:** Test projects only. Not intended for production code.

> Part of the **[DotNetAssertions](https://dotnetassertions.dev)** family of assertion extensions for TUnit.

TUnit-native text-snapshot assertions on top of TUnit's `[AssertionExtension]` source generator. AOT-compatible, trimmable, no reflection. Coexists with [Verify](https://github.com/VerifyTests/Verify); does not replace it for object-graph cases.

> **Full documentation, full options reference, design notes, and roadmap:** [github.com/JohnVerheij/SnapshotAssertions.TUnit](https://github.com/JohnVerheij/SnapshotAssertions.TUnit)

## Install

```
dotnet add package SnapshotAssertions.TUnit
```

`SnapshotAssertions` (the framework-agnostic core) comes transitively. **Requirements:** TUnit 1.96.0 or later, .NET 10 or .NET 11.

For MSTest, NUnit and xUnit.net, install [`SnapshotAssertions`](https://www.nuget.org/packages/SnapshotAssertions/) with the CoreAssertions package of the test framework.

## Quick start

```csharp TUnit
using SnapshotAssertions;
using PublicApiGenerator;

[Test]
public async Task Public_api_surface_matches_baseline()
{
    var assembly = typeof(MyLib.Foo).Assembly;
    var actual = ApiGenerator.GeneratePublicApi(assembly);

    await Assert.That(actual).MatchesSnapshot();
}
```

The baseline is read from `Snapshots/{TestClassName}.{TestMethodName}.expected.txt` in the test output directory, where the build copies it from the project's `Snapshots/` folder. On mismatch, `*.actual.txt` is written next to it and the assertion failure includes both paths plus a line-based diff, and a `Project baseline:` line with the baseline's path in the project's `Snapshots/` folder.

Line endings are not compared by default *(v0.12.0+)*: CRLF, LF and CR are the same line break, and accept mode writes LF. Where the line endings are the contract, pass `SnapshotOptions.Default with { LineEndingMode = SnapshotLineEndingMode.Ordinal }`.

## Inline snapshots

For a short text, the expected value can stay in the test itself *(v0.12.0+)*:

```csharp TUnit
[Test]
public async Task Summary_of_a_shipped_order()
{
    await Assert.That(OrderSummary.For(order)).MatchesInlineSnapshot("Order(id=42 status=Shipped | items=3 total=19.90)");
}
```

Write `MatchesInlineSnapshot()` without an argument and run the test once with `SNAPSHOT_ACCEPT=1` (under the same CI guard as baselines): accept mode writes the value into the call's string literal in the test source, and later rewrites it in place when the value changes. A one-line value becomes a regular literal (a raw `"""` literal when it holds a quote or backslash), several lines a raw literal indented under the call (a final line break is an empty last line), and a value with characters an editor could change or hide (trailing white space, control and format characters) one escaped literal. Line endings are not compared, so a test file checked out with CRLF matches. `.WithScrubber(...)` and `.WithOptions(...)` work as for `MatchesSnapshot()`, except that options with `LineEndingMode = Ordinal` are refused. Accept mode rewrites only a missing argument, `null` or a string literal, and throws an `InvalidOperationException` for what it cannot do safely: an interpolated or concatenated string or a constant, a file changed since the build, two calls on one line with the same value, one call reached with two different values, or a call that the run of another target framework gave a different value. [Full details on GitHub.](https://github.com/JohnVerheij/SnapshotAssertions.TUnit#inline-snapshots)

## Existing golden files

A baseline is the plain expected text and nothing else: no header, no metadata, no storage format of its own. Golden files a suite already keeps work as they are, at any path and with any extension:

```csharp
await Assert.That(actual).MatchesSnapshotFile(
    Path.Combine(RepoRoot, "tests", "fixtures", "insert-line.golden.txt"));
```

Pass an absolute path (a relative one resolves against the current working directory). The default options turn CRLF and CR line endings into LF and then compare everything else character for character; a byte-order mark is never compared. The file must be UTF-8 or start with a byte-order mark. `SNAPSHOT_ACCEPT=1` rewrites a file that does not match in place, with the normalized content, and a mismatch writes `insert-line.golden.actual.txt` next to it. See [Using existing golden files](https://github.com/JohnVerheij/SnapshotAssertions.TUnit#using-existing-golden-files) for the full mapping from a hand-rolled golden helper.

## Accept-changes workflow

Three modes, in order of preference:

1. **IDE diff-and-merge.** Compare the `.actual.txt` file with the baseline in your IDE (Rider and VS Code compare two selected files) and merge the change into the project's `Snapshots/` folder.
2. **Manual `cp`.** From the test project folder: `cp bin/Debug/net10.0/Snapshots/MyTest.actual.txt Snapshots/MyTest.expected.txt`.
3. **Bulk accept.** `SNAPSHOT_ACCEPT=1 dotnet test` (PowerShell: `$env:SNAPSHOT_ACCEPT = '1'; dotnet test; Remove-Item Env:SNAPSHOT_ACCEPT`). It also writes inline snapshots and document blocks that differ. Accept mode is refused while `CI` or `TF_BUILD` (Azure Pipelines) is `1`, `true` or `yes`, so a slipped pipeline setting does not accept silently; a step that regenerates baselines on purpose sets `SNAPSHOT_ACCEPT_IN_CI=1`.

Bulk accept writes default-named and `.WithName(...)` baselines straight into the **source** `Snapshots/` folder of the test project, so the committed baseline updates in place even under `dotnet test --no-build`. *(v0.12.0+)* The copy in the test output directory is written too, so the next `dotnet test --no-build` passes. The copy is not written without the build targets of the package, with `SnapshotAssertionsAutoIncludeSnapshots` set to `false`, when the recorded project folder does not exist, or when the copy cannot be replaced (a read-only file on Windows, or a file that another program has open). The test still passes then: solve the cause, and build before the next run with `--no-build`. The build targets record the project directory (the runtime option `SnapshotAssertions.ProjectDirectory`), so this also works with `UseArtifactsOutput`, `dotnet test -o`, a custom `OutputPath`, and F# and Visual Basic projects. If the option is missing, accept falls back to the nearest `*.csproj`, `*.fsproj` or `*.vbproj` above the test binary.

Pipelines leave `SNAPSHOT_ACCEPT` unset, so mismatches fail the build; a step that regenerates baselines on purpose is shown in the [full README](https://github.com/JohnVerheij/SnapshotAssertions.TUnit#accept-changes-workflow).

## Generated blocks in documents

Keep a generated block of a document, such as a table in a Markdown file, in step with the code or data it comes from:
`MatchesDocumentBlock` compares the string with the lines between two marker lines, and accept mode
(`SNAPSHOT_ACCEPT=1`) writes it there.

```csharp TUnit
using System.Text;

[Test]
public async Task Manual_lists_the_supported_versions()
{
    string[] supported = ["11.0", "10.0"];
    var block = new StringBuilder();
    block.AppendLine();
    block.AppendLine("| .NET | Supported |");
    block.AppendLine("| --- | --- |");
    foreach (var version in supported)
        block.AppendLine($"| {version} | yes |");
    block.AppendLine();

    await Assert.That(block.ToString()).MatchesDocumentBlock(
        "../../docs/manual.md",
        "<!-- Generated by a test: run the tests with SNAPSHOT_ACCEPT=1 to update. -->",
        "<!-- End of the generated block. -->");
}
```

A relative path resolves against the test project's directory. Each marker is a whole line; the begin marker must be on
exactly one line, and the block ends at the first end marker line after it. The document's line breaks are not
compared. A mismatch fails with `path:line` of the first difference and a line diff, and leaves the document as it is;
accept mode writes only between the markers and keeps every other byte, the encoding and the byte order mark. A
document without the block fails, in accept mode too. [Full details on GitHub.](https://github.com/JohnVerheij/SnapshotAssertions.TUnit#generated-blocks-in-documents)

## Scrubbers

For snapshots that contain volatile values (GUIDs, ISO 8601 timestamps, Unix-epoch-millis numbers, request IDs, etc.), chain `.WithScrubber(...)` calls to replace them with stable indexed tokens before comparison. Recurring values share an index; different kinds maintain independent counters.

```csharp
using SnapshotAssertions;

// Curated default: Guid + Iso8601Timestamp + UnixEpochMillis
await Assert.That(jsonResponse)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Default);

// Extended curated chain (v0.4.0+): adds GuidN + ElapsedMs to the Default set
await Assert.That(diagnostic)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Common);

// Custom regex: replace request-id headers with a literal token
await Assert.That(httpLog)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Pattern(@"\brequest-id=[a-f0-9-]+", "request-id=<scrubbed>"));

// Custom regex with correlation kept (v0.5.0+): recurring values share <kind:N>
await Assert.That(text)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.IndexedPattern(@"\bticket-\d+\b", "ticket"));

// The number after each name and '=' (v0.12.0+): "gc0=3 gc1=12" becomes "gc0=<count> gc1=<count>"
await Assert.That(heartbeat)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.NamedNumbers(["gc0", "gc1", "gc2"], "count"));

// Assemble a reusable bundle once; pass as a single scrubber (v0.3.0+)
private static readonly SnapshotScrubber FixturesScrubber = Scrubbers.Combine(
    Scrubbers.Common,
    Scrubbers.Pattern(@"\brequest-id=[a-f0-9-]+", "request-id=<scrubbed>"));
```

The built-in indexed scrubbers emit `<kind:N>` tokens where N is assigned by first-occurrence order per kind. The same value at every site keeps the same N. `Scrubbers.Pattern(...)` overloads emit a literal token (no indexing); `Scrubbers.IndexedPattern(...)` (v0.5.0+) is the indexed counterpart for custom regex, so recurring matched values keep a shared `<kind:N>` index. `Scrubbers.NamedNumbers(names, kind)` (v0.12.0+) replaces the number after each of the names and an equals sign with one flat `<kind>` token and keeps a unit after it (`uptime=12s` becomes `uptime=<seconds>s`); a number is an optional minus sign, digits and an optional fraction after a decimal point. `Scrubbers.Combine(...)` (v0.3.0+) wraps an array of scrubbers into a single composite so a reused bundle does not have to be re-chained on every assertion. `Scrubbers.Common` (v0.4.0+) is the extended curated chain: `Guid` + `GuidN` + `Iso8601Timestamp` + `UnixEpochMillis` + `ElapsedMs`. Reach for `Common` first; fall back to `Default` for the v0.3.0-and-earlier three-pattern chain only when an existing baseline depends on it.

[Full Scrubbers reference, custom-scrubber recipe, and design notes on GitHub.](https://github.com/JohnVerheij/SnapshotAssertions.TUnit#scrubbers-volatile-value-handling)

## Smart-diff suggestions in failure messages

On a snapshot mismatch, the failure message looks for known volatile patterns in the values that differ and recommends the built-in scrubbers for them. No configuration is required. Wider diffs that match many patterns get a top-3 list plus a `... and N more` rollup, so the failure message stays scannable.

[Smart-diff suggestions reference on GitHub.](https://github.com/JohnVerheij/SnapshotAssertions.TUnit#cookbook-common-patterns)

## Renderer pattern for typed values

For values that are not already strings, project them via a renderer:

```csharp
using SnapshotAssertions.Render;

// Inline delegate projection.
await Assert.That(myProto)
    .MatchesSnapshot(p => Formatter.Format(p))
    .WithScrubber(Scrubbers.Common);

// Reusable subclass for project-wide canonical renderers.
internal sealed class MyProtoRenderer : SnapshotRenderer<MyProto>
{
    public override string Render(MyProto value) => Formatter.Format(value);
}
// ...
await Assert.That(myProto).MatchesSnapshot(new MyProtoRenderer());
```

The two overloads enable sibling family packages (`LogAssertions.TUnit`, `MathAssertions.TUnit`, etc.) to publish renderers for their own types as static helper methods without taking a reference on `SnapshotAssertions`. Consumers compose at the test call site via the delegate overload.

[Renderer pattern reference and sibling-family composition recipe on GitHub.](https://github.com/JohnVerheij/SnapshotAssertions.TUnit#cookbook-common-patterns)

## Parameterized tests (`[Arguments]`)

For parameterized tests, the default file resolver hashes the row's argument values and appends an 8-hex-character suffix to the snapshot file name, so each row gets a distinct baseline:

```csharp TUnit
[Test]
[Arguments("alpha", 200)]
[Arguments("beta", 404)]
public async Task Response_per_route_matches(string route, int statusCode)
{
    await Assert.That(RenderResponse(route, statusCode)).MatchesSnapshot();
}
```

Baselines land at `Snapshots/{TestClassName}.{TestMethodName}.{ArgsHash8}.expected.txt`. The hash is `InvariantCulture`-stable so the same arguments produce the same file across developer machines and CI. Collection arguments are expanded element-by-element (since v0.7.0), so rows that differ only inside an array get distinct files. Class-level `[Arguments]` (constructor arguments) are hashed too (since v0.9.0; re-accept class rows that were accepted earlier), giving `Snapshots/{TestClassName}.{ClassArgsHash8}.{TestMethodName}[.{ArgsHash8}].expected.txt`; only value-like class arguments count (strings, booleans, characters, `Type` values, numbers and other `IFormattable` values, enums, `null`, and arrays or lists of these), so a `[ClassDataSource]` fixture is skipped, and a class that is not generic and has no value-like arguments keeps the name without a class hash. The type arguments of a generic class are hashed too, as are those of a generic method without arguments or with `[GenerateGenericTest]` on the test or its class (since v0.13.0; accept those tests again). [Full details on GitHub.](https://github.com/JohnVerheij/SnapshotAssertions.TUnit#cookbook-common-patterns)

## Why not Verify

Verify is excellent for object-graph diffing, scrubbers, IDE-integrated diff display. It remains the right choice when those features matter. SnapshotAssertions covers the **text-snapshot 80% case** without:

- Verify's `<Deterministic>false</Deterministic>` requirement (which on Linux runners breaks `Microsoft.CodeCoverage`'s instrumentation pipeline; documented at [TUnit#4149](https://github.com/thomhurst/TUnit/discussions/4149))
- The 30-50 lines of per-project file-compare scaffolding consumers otherwise reproduce in every repo

The two libraries can coexist in the same test project; this package does not depend on Verify.

## Family

Part of an assertion family for TUnit:

- [LogAssertions.TUnit](https://github.com/JohnVerheij/LogAssertions.TUnit)
- [TimeAssertions.TUnit](https://github.com/JohnVerheij/TimeAssertions.TUnit)
- [MathAssertions.TUnit](https://github.com/JohnVerheij/MathAssertions.TUnit)
- [JsonAssertions.TUnit](https://github.com/JohnVerheij/JsonAssertions.TUnit)
- [SseAssertions.TUnit](https://github.com/JohnVerheij/SseAssertions.TUnit)
- [GrpcAssertions.TUnit](https://github.com/JohnVerheij/GrpcAssertions.TUnit)
- [MetricsAssertions.TUnit](https://github.com/JohnVerheij/MetricsAssertions.TUnit)
- [TracingAssertions.TUnit](https://github.com/JohnVerheij/TracingAssertions.TUnit)

## License

[MIT](https://github.com/JohnVerheij/SnapshotAssertions.TUnit/blob/main/LICENSE). Copyright (c) 2026 John Verheij.
