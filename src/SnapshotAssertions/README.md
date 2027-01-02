# SnapshotAssertions

[![NuGet](https://img.shields.io/nuget/v/SnapshotAssertions.svg)](https://www.nuget.org/packages/SnapshotAssertions/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4.svg)](https://dotnet.microsoft.com/download/dotnet/10.0)

> **Scope:** Test projects only. Not intended for production code.

> Part of the **[DotNetAssertions](https://dotnetassertions.dev)** family of assertion extensions.

Text snapshots for MSTest, NUnit and xUnit.net v3: `await Assert.That(text).MatchesSnapshot()` compares a text with a file in your project. AOT-compatible, trimmable, no reflection.

> **For TUnit, install [`SnapshotAssertions.TUnit`](https://www.nuget.org/packages/SnapshotAssertions.TUnit/) instead; this package comes with it.**

> **Full documentation:** [github.com/JohnVerheij/SnapshotAssertions.TUnit](https://github.com/JohnVerheij/SnapshotAssertions.TUnit)

---

## Install

Add this package and the one that adds `Assert.That(value)` to your test framework:

| Test framework | Second package | Requires |
|---|---|---|
| MSTest | `CoreAssertions.MSTest` | MSTest 4.5.3 or later |
| NUnit | `CoreAssertions.NUnit` | NUnit 5.1.0 or later |
| xUnit.net v3 | `CoreAssertions.Xunit` | xUnit.net v3 4.0.4 or later |
| xUnit.net v3 with Native AOT | `CoreAssertions.Xunit.Aot` | the `.aot` packages of xUnit.net v3 4.0.4 or later |

```bash
dotnet add package SnapshotAssertions
dotnet add package CoreAssertions.MSTest
```

**Requirements:** .NET 10 or .NET 11, C# 14 or later.

## Quick start

**MSTest:**

```csharp MSTest
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SnapshotAssertions;

namespace Shop.Tests;

[TestClass]
public sealed class InvoiceTests
{
    [TestMethod]
    [DataRow("nl")]
    [DataRow("be")]
    public async Task Invoice_ForEveryCountry(string country)
    {
        await Assert.That(Invoice.For(country)).MatchesSnapshot();
    }
}
```

**NUnit:**

```csharp NUnit
using NUnit.Framework;
using SnapshotAssertions;

namespace Shop.Tests;

public sealed class InvoiceTests
{
    [TestCase("nl")]
    [TestCase("be")]
    public async Task Invoice_ForEveryCountry(string country)
    {
        await Assert.That(Invoice.For(country)).MatchesSnapshot();
    }
}
```

**xUnit.net:**

```csharp Xunit
using SnapshotAssertions;
using Xunit;

namespace Shop.Tests;

public sealed class InvoiceTests
{
    [Theory]
    [InlineData("nl")]
    [InlineData("be")]
    public async Task Invoice_ForEveryCountry(string country)
    {
        await Assert.That(Invoice.For(country)).MatchesSnapshot();
    }
}
```

The baseline of a test is `Snapshots/{TestClass}.{TestMethod}.expected.txt` in the project, with a hash of the arguments for a data row. The build copies the baselines to the test output directory; the project file needs no line for it. When a text differs, the failure message shows the difference, and the actual text is written as `*.actual.txt` to the `Snapshots/` folder of the test output directory (under `bin/`).

**Write or update the baselines** with one run in accept mode, and review the changed files before you commit them:

```bash
SNAPSHOT_ACCEPT=1 dotnet test
```

(PowerShell: `$env:SNAPSHOT_ACCEPT = '1'; dotnet test; Remove-Item Env:SNAPSHOT_ACCEPT`.) Accept mode is refused in CI.

## More assertions

```csharp
// A value, with a function that gives its text
await Assert.That(order).MatchesSnapshot(order => order.RenderState());

// An ID or a time that differs in every run
await Assert.That(serverLog).MatchesSnapshot().WithScrubber(Scrubbers.Default);

// A golden file that the project already has, at any path
await Assert.That(actual).MatchesSnapshotFile(Path.Combine(RepoRoot, "tests", "fixtures", "insert-line.golden.txt"));

// A short text in the test itself; accept mode writes the literal
await Assert.That(OrderSummary.For(order)).MatchesInlineSnapshot("Order(id=42 status=Shipped)");

// The lines between two markers of a document, such as a generated table
await Assert.That(table).MatchesDocumentBlock("../../docs/manual.md", "<!-- versions -->", "<!-- /versions -->");
```

xUnit.net with Native AOT does not give a test the arguments of its data rows. In a test with data rows, `MatchesSnapshot()` without a name throws an `InvalidOperationException` there. Give each row a name: `MatchesSnapshot("Invoice." + country)`.

## What's in this package

- **`SnapshotSubjectExtensions`**: the assertions above, on `Assert.That(value)`. `MatchesSnapshot` and `MatchesSnapshotFile` return a `SnapshotCheck<T>` (`WithName`, `AtPath`, `WithOptions`, `WithScrubber`), `MatchesInlineSnapshot` an `InlineSnapshotCheck` (`WithOptions`, `WithScrubber`), and `MatchesDocumentBlock` a `DocumentBlockCheck`, without options.
- **`SnapshotComparer`**: string-against-string comparison with line-ending, BOM, trailing-whitespace, and trailing-newline options.
- **`SnapshotEvaluator`**: reads the baseline file, compares, and writes the actual file (or, in accept mode, the baseline).
- **`SnapshotFileResolver`**: default file naming from the test class and method names (`Snapshots/{TestClass}.{TestMethod}.expected.txt`) and explicit-path resolution. A baseline is the plain expected text with no header or metadata, so an explicit path can point at an existing golden file with any name and extension.
- **`DocumentBlockEvaluator`** *(v0.11.0+)*: compares a block of lines with the lines between two marker lines of a document (such as a generated table in a Markdown file) and, in accept mode, writes it there, keeping the rest of the document byte for byte; `DocumentBlockResult` and `DocumentBlockOutcome` describe the outcome.
- **`InlineSnapshotEvaluator`** *(v0.12.0+)*: compares content with the expected text of an inline snapshot, a string literal in a C# source file, and, in accept mode, writes the value into that literal, keeping the rest of the file byte for byte. `InlineSnapshotSite` describes the call (file, line, calling member, expected value and its source text, as the compiler's caller attributes record them), and `InlineSnapshotResult` the outcome. Rewrites of one file run one at a time, within a process and across processes.
- **`SnapshotAcceptMode`**: decides whether accept mode is on: `SNAPSHOT_ACCEPT` is `1`, `true` or `yes`, and the process is not in CI (the guard against accepting in a pipeline). `CI` or `TF_BUILD` (Azure Pipelines) set to one of those values counts as CI, unless `SNAPSHOT_ACCEPT_IN_CI` is also one of them; an unset variable or `false` does not count.
- **`SnapshotOptions`**: line-ending, BOM, whitespace, and trailing-newline configuration, plus a caller-supplied `WithNormalizer(Func<string, string>)` pre-comparison transform *(v0.5.0+)*. Line breaks are normalized to LF by default *(v0.12.0+)*, so CRLF, LF and CR compare equal; per-line trailing whitespace and the final newline are compared, and `LineEndingMode = Ordinal` compares line endings where they are the contract.
- **`LineDiffRenderer`**: terminal line-based diff display that finds added and removed lines, with up to three matching lines around each difference *(v0.12.0+)*, truncated to the first 20 differing lines for very large diffs (`LineDiffRenderer.MaxDifferingLines = 20`).
- **`SnapshotScrubber` + `Scrubbers` factory** *(v0.2.0+)*: text-transform pipeline that replaces volatile substrings (GUIDs, ISO 8601 timestamps, Unix-epoch-millis numbers, custom regex matches) with stable indexed tokens before comparison. Built-ins (`Scrubbers.Guid`, `Scrubbers.Iso8601Timestamp`, `Scrubbers.UnixEpochMillis`, plus `Scrubbers.GuidN` and `Scrubbers.ElapsedMs` *(v0.4.0+)*), curated chains (`Scrubbers.Default` for the v0.2.0 three-pattern set, `Scrubbers.Common` *(v0.4.0+)* for the extended five-pattern set), two `Scrubbers.Pattern` overloads for custom regex (flat literal token) plus two `Scrubbers.IndexedPattern` overloads *(v0.5.0+)* for the indexed `<kind:N>` counterpart that keeps recurring matched values correlated, `Scrubbers.NamedNumbers(names, kind)` *(v0.12.0+)* for the number after each of several names and an equals sign (`gc0=3` becomes `gc0=<count>`), and `SnapshotScrubberState` for stable indexed-token assignment across recurring values. `Scrubbers.Combine(params SnapshotScrubber[])` *(v0.3.0+)* assembles an array of scrubbers into a single composite for reusable bundles.
- **`DiffSuggestion` + `DiffSuggestionAnalyzer`** *(v0.4.0+)*: scans a snapshot-mismatch diff for known volatile patterns and surfaces scrubber recommendations. Integrated into `SnapshotResult.Describe()` so failure messages include a top-3-capped "Suggestion(s)" section pointing at applicable built-ins.
- **`SnapshotAssertions.Render.SnapshotRenderer<T>` + `Renderer.For<T>`** *(v0.4.0+)*: abstract base class and inline factory for projecting domain types to canonical strings before snapshot comparison. `MatchesSnapshot(renderer)` takes one.

## Stability

Before 1.0, a minor version can contain breaking changes, each marked **BREAKING** in the CHANGELOG; renaming or removing one of the intended-stable types listed in the [full README](https://github.com/JohnVerheij/SnapshotAssertions.TUnit#stability-intent-pre-10) would need a major version even before 1.0. The exact text format of line-based diff output is **not stable** and may gain extra detail or change formatting in any release.

## License

[MIT](https://github.com/JohnVerheij/SnapshotAssertions.TUnit/blob/main/LICENSE). Copyright (c) 2026 John Verheij.
