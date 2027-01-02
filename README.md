# SnapshotAssertions.TUnit

[![CI](https://github.com/JohnVerheij/SnapshotAssertions.TUnit/actions/workflows/ci.yml/badge.svg)](https://github.com/JohnVerheij/SnapshotAssertions.TUnit/actions/workflows/ci.yml)
[![CodeQL](https://github.com/JohnVerheij/SnapshotAssertions.TUnit/actions/workflows/codeql.yml/badge.svg)](https://github.com/JohnVerheij/SnapshotAssertions.TUnit/actions/workflows/codeql.yml)
[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/JohnVerheij/SnapshotAssertions.TUnit/badge)](https://scorecard.dev/viewer/?uri=github.com/JohnVerheij/SnapshotAssertions.TUnit)
[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/16142/badge)](https://www.bestpractices.dev/projects/16142)
[![codecov](https://codecov.io/gh/JohnVerheij/SnapshotAssertions.TUnit/branch/main/graph/badge.svg)](https://codecov.io/gh/JohnVerheij/SnapshotAssertions.TUnit)
[![NuGet](https://img.shields.io/nuget/v/SnapshotAssertions.TUnit.svg)](https://www.nuget.org/packages/SnapshotAssertions.TUnit/)
[![Downloads](https://img.shields.io/nuget/dt/SnapshotAssertions.TUnit.svg)](https://www.nuget.org/packages/SnapshotAssertions.TUnit/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4.svg)](https://dotnet.microsoft.com/download/dotnet/10.0)

Text snapshots for .NET tests:

```csharp
await Assert.That(text).MatchesSnapshot();
```

compares a text with a file in your project. The same assertion works in TUnit, MSTest, NUnit and xUnit.net v3. AOT-compatible, trimmable, no runtime reflection. Coexists with [Verify](https://github.com/VerifyTests/Verify): does not replace it for object-graph diffing.

> **Scope:** Test projects only. Not intended for production code.

> Part of the **[DotNetAssertions](https://dotnetassertions.dev)** family of assertion extensions.

---

## Table of contents

- [Why this package](#why-this-package)
- [Install](#install)
- [Package layout](#package-layout)
- [Namespaces (and a `GlobalUsings.cs` recommendation)](#namespaces-and-a-globalusingscs-recommendation)
- [Quick start](#quick-start)
- [In MSTest, NUnit and xUnit.net](#in-mstest-nunit-and-xunitnet)
- [Snapshot file conventions](#snapshot-file-conventions)
- [Project setup (`csproj` wiring)](#project-setup-csproj-wiring)
- [Using existing golden files](#using-existing-golden-files)
- [Entry points](#entry-points)
  - [Source-generated entry](#source-generated-entry)
  - [Chain methods](#chain-methods)
  - [Shorthand entry-point extensions](#shorthand-entry-point-extensions)
  - [Inline snapshot entry](#inline-snapshot-entry)
- [Comparison options](#comparison-options)
  - [`SnapshotLineEndingMode`](#snapshotlineendingmode)
  - [`SnapshotBomHandling`](#snapshotbomhandling)
  - [`SnapshotTrailingWhitespace`](#snapshottrailingwhitespace)
  - [`SnapshotTrailingNewline`](#snapshottrailingnewline)
  - [Constructing customized options](#constructing-customized-options)
- [Scrubbers (volatile value handling)](#scrubbers-volatile-value-handling)
  - [Built-in scrubbers](#built-in-scrubbers)
  - [The `Scrubbers.Default` preset](#the-scrubbersdefault-preset)
  - [Indexed-token format and recurring-value handling](#indexed-token-format-and-recurring-value-handling)
  - [`Scrubbers.Pattern` for custom regex matches](#scrubberspattern-for-custom-regex-matches)
    - [`Scrubbers.IndexedPattern` when correlation matters](#scrubbersindexedpattern-when-correlation-matters)
  - [`Scrubbers.NamedNumbers` for `name=number` values](#scrubbersnamednumbers-for-namenumber-values)
  - [Composing multiple scrubbers](#composing-multiple-scrubbers)
  - [Custom scrubbers](#custom-scrubbers)
- [Failure diagnostics](#failure-diagnostics)
  - [Mismatched baseline](#mismatched-baseline)
  - [No baseline](#no-baseline)
  - [Inline snapshot without an expected value](#inline-snapshot-without-an-expected-value)
  - [Mismatched inline snapshot](#mismatched-inline-snapshot)
- [Accept-changes workflow](#accept-changes-workflow)
- [Inline snapshots](#inline-snapshots)
  - [When to use an inline snapshot](#when-to-use-an-inline-snapshot)
  - [Writing and accepting an inline snapshot](#writing-and-accepting-an-inline-snapshot)
  - [The literal accept mode writes](#the-literal-accept-mode-writes)
  - [What accept mode refuses](#what-accept-mode-refuses)
  - [Inline snapshot limitations](#inline-snapshot-limitations)
- [Generated blocks in documents](#generated-blocks-in-documents)
- [Cookbook: common patterns](#cookbook-common-patterns)
  - [Snapshotting serialized/binary formats via a canonical renderer](#snapshotting-serializedbinary-formats-via-a-canonical-renderer)
- [Comparison with Verify](#comparison-with-verify)
  - [Migrating from Verify.TUnit](#migrating-from-verifytunit)
- [Troubleshooting](#troubleshooting)
- [Design notes](#design-notes)
- [Stability intent (pre-1.0)](#stability-intent-pre-10)
- [Limitations and future work](#limitations-and-future-work)
- [Family compatibility](#family-compatibility)
- [Pair with](#pair-with)
- [Contributing](#contributing)
- [License](#license)

---

## Why this package

For test projects with API-surface snapshot tests (`PublicApiGenerator` -> committed `.expected.txt`), the existing options are:

- **Verify (`Verify.TUnit`)**: feature-rich, but its `Verify.props` forces `<Deterministic>false</Deterministic>` (Verify needs absolute PDB paths to find `.verified.txt` files). On Linux runners that interaction breaks `Microsoft.CodeCoverage`'s instrumentation pipeline and produces an empty 178-byte cobertura skeleton, which Codecov rejects as "Unusable". The interaction is documented at [TUnit#4149](https://github.com/thomhurst/TUnit/discussions/4149).
- **Hand-rolled file compare**: `PublicApiGenerator` + `File.ReadAllText` + `string.Equals`. Works, but every project re-invents the same 30-50 lines of accept-flow / file-naming / diff-display scaffolding.

This package covers the **text-snapshot 80% case** (string -> file comparison) without the coverage friction or the per-project boilerplate. Object-graph diffing and IDE-integrated diff display remain explicitly out of scope; use Verify when you need those. Built-in scrubbing of dynamic content (GUIDs, ISO 8601 timestamps, Unix-epoch-millis numbers, custom regex patterns) ships in v0.2.0+: see [Scrubbers](#scrubbers-volatile-value-handling).

A baseline is the plain expected text and nothing else: no header, no metadata, no storage format of its own. By default it lives in `Snapshots/{TestClassName}.{TestMethodName}.expected.txt`, and with `MatchesSnapshotFile(path)` it is any file you choose, so existing golden files work as they are: see [Using existing golden files](#using-existing-golden-files).

A short expected text can stay in the test itself: `MatchesInlineSnapshot("...")` compares with a string literal in the call, and accept mode writes the literal there. See [Inline snapshots](#inline-snapshots).

## Install

Add the packages of your test framework:

| Test framework | Packages | Requires |
|---|---|---|
| TUnit | `SnapshotAssertions.TUnit` | TUnit 1.96.0 or later |
| MSTest | `SnapshotAssertions` and `CoreAssertions.MSTest` | MSTest 4.5.3 or later, C# 14 or later |
| NUnit | `SnapshotAssertions` and `CoreAssertions.NUnit` | NUnit 5.1.0 or later, C# 14 or later |
| xUnit.net v3 | `SnapshotAssertions` and `CoreAssertions.Xunit` | xUnit.net v3 4.0.4 or later, C# 14 or later |
| xUnit.net v3 with Native AOT | `SnapshotAssertions` and `CoreAssertions.Xunit.Aot` | the `.aot` packages of xUnit.net v3 4.0.4 or later, C# 14 or later |

```bash
# TUnit
dotnet add package SnapshotAssertions.TUnit

# MSTest, for example
dotnet add package SnapshotAssertions
dotnet add package CoreAssertions.MSTest
```

**Requirements:** .NET 10 or .NET 11, and the version of the test framework in the table. `SnapshotAssertions` and `SnapshotAssertions.TUnit` are AOT-compatible and trimmable, and use no runtime reflection in the assertion path. For a test project published with Native AOT, xUnit.net needs its `.aot` packages, and NUnit runs through NUnitLite.

## Package layout

This repo ships **two** NuGet packages:

| Package | Purpose | Depends on |
|---|---|---|
| [`SnapshotAssertions`](https://www.nuget.org/packages/SnapshotAssertions/) | The assertions for MSTest, NUnit and xUnit.net: `MatchesSnapshot()`, `MatchesSnapshotFile()`, `MatchesDocumentBlock()`, `MatchesInlineSnapshot()`. And what every framework shares: `SnapshotComparer`, `SnapshotEvaluator`, `SnapshotFileResolver`, `SnapshotAcceptMode`, `LineDiffRenderer`, `DocumentBlockEvaluator`, `InlineSnapshotEvaluator`, options types | `CoreAssertions`, which has no dependencies |
| [`SnapshotAssertions.TUnit`](https://www.nuget.org/packages/SnapshotAssertions.TUnit/) | The assertions for TUnit: `MatchesSnapshot()`, `MatchesSnapshotFile()` and shorthands, `MatchesDocumentBlock()`, `MatchesInlineSnapshot()` | `SnapshotAssertions` + `CoreAssertions` + `TUnit.Assertions` + `TUnit.Core` |

In TUnit you install `SnapshotAssertions.TUnit`; the other two come transitively. In MSTest, NUnit and xUnit.net you install `SnapshotAssertions`, and the package of [CoreAssertions](https://www.nuget.org/packages/CoreAssertions/) that adds `Assert.That(value)` to your test framework.

## Namespaces (and a `GlobalUsings.cs` recommendation)

The two packages place types in two namespaces with deliberately-different scopes:

| Type / member | Namespace | Auto-imported? |
|---|---|---|
| In TUnit: `MatchesSnapshot()`, `MatchesSnapshotFile()` (source-generated entries + shorthand extensions), `MatchesDocumentBlock()`, `MatchesInlineSnapshot()` | `TUnit.Assertions.Extensions` | **Yes**: TUnit auto-imports |
| In MSTest, NUnit and xUnit.net: the same assertions, and the types they return: `SnapshotCheck<T>`, `InlineSnapshotCheck` and `DocumentBlockCheck` | `SnapshotAssertions` | **No**: needs `using SnapshotAssertions;` |
| `SnapshotOptions`, `SnapshotLineEndingMode`, `SnapshotBomHandling`, `SnapshotTrailingWhitespace`, `SnapshotTrailingNewline` | `SnapshotAssertions` | **No**: needs `using SnapshotAssertions;` |
| `SnapshotComparer`, `SnapshotEvaluator`, `SnapshotFileResolver`, `SnapshotAcceptMode`, `LineDiffRenderer`, `SnapshotResult`, `SnapshotPaths`, `SnapshotException`, `DocumentBlockEvaluator`, `DocumentBlockResult`, `InlineSnapshotEvaluator`, `InlineSnapshotSite`, `InlineSnapshotResult` | `SnapshotAssertions` | **No**: same path |
| `SnapshotAssertion` (CRTP-style assertion class), `InlineSnapshotAssertion` and `DocumentBlockAssertion` (the assertions that `MatchesInlineSnapshot()` and `MatchesDocumentBlock()` return) | `SnapshotAssertions.TUnit` | **No**: only needed for explicit-import / advanced scenarios |

**Practical consequence:** in TUnit, test files that *only* call `Assert.That(text).MatchesSnapshot()` or `Assert.That(text).MatchesInlineSnapshot(...)` need no `using` from this package. Files that pass `SnapshotOptions` or call helpers like `SnapshotFileResolver.GetDefaultSnapshotsDirectory(...)` need `using SnapshotAssertions;`, and so does every test file with a snapshot in MSTest, NUnit and xUnit.net.

**Recommended:** put it into a `GlobalUsings.cs` in your test project so every test file sees it without ceremony. The samples in this README expect it:

```csharp
// tests/MyApp.Tests/GlobalUsings.cs
global using SnapshotAssertions;
```

This eliminates the IDE0005 ("unnecessary using") chatter that otherwise appears in test files that don't directly use `SnapshotOptions` but live alongside ones that do.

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

That is the entire test. The baseline is read from
`Snapshots/{TestClassName}.{TestMethodName}.expected.txt` in the test binary's output directory
(`AppContext.BaseDirectory`), where the build copies it from the project's `Snapshots/` folder. On mismatch,
`*.actual.txt` is written next to it and the assertion failure message includes both paths plus a
line-based diff, and a `Project baseline:` line with the path to the baseline in the project's `Snapshots/` folder.

The attribute `[Test]` is that of TUnit and NUnit. In MSTest it is `[TestMethod]`, in xUnit.net `[Fact]`.

## In MSTest, NUnit and xUnit.net

[CoreAssertions](https://www.nuget.org/packages/CoreAssertions/) adds `Assert.That(value)` to the `Assert` of your test
framework, and `using SnapshotAssertions;` brings the assertions of this package.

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

Each country has a baseline of its own, with the same name in every framework, as
`Snapshots/InvoiceTests.Invoice_ForEveryCountry.18436534.expected.txt` for `"nl"`. A baseline still matches when its test
moves to another test framework; [the few exceptions](#cookbook-common-patterns) are under "Data rows".

The rest of this README holds for every framework. This is what differs from TUnit:

- **The types.** `MatchesSnapshot()` and `MatchesSnapshotFile()` return a `SnapshotCheck<T>`, `MatchesInlineSnapshot()` an
  `InlineSnapshotCheck`, and `MatchesDocumentBlock()` a `DocumentBlockCheck`, with the same chain methods as in TUnit.
- **The value.** `Assert.That` takes the value itself, not a delegate that gives it.
- **The failure message** starts with `Expected to match the snapshot baseline` and
  `but the snapshot did not match the baseline.`, and ends with the source text of the call. MSTest writes its own line
  `Assertion failed.` before it.
- **A renderer that throws** ends the test with that exception, with its own stack trace.
- **xUnit.net with Native AOT** does not give a test the arguments of its data rows, so `MatchesSnapshot()` cannot name a
  baseline per row and throws an `InvalidOperationException` that says so. Give each row a name:

```csharp Xunit.Aot
[Theory]
[InlineData("nl")]
[InlineData("be")]
public async Task Invoice_ForEveryCountry(string country)
{
    await Assert.That(Invoice.For(country)).MatchesSnapshot("Invoice." + country);
}
```

In every framework, `.Because("...")` puts a reason in the failure message, and `.And` adds
another assertion on the same value. In C#, a missing `await` is a compile error. F# and Visual Basic don't have that check,
so a test without the `await` passes there, and they don't have the extensions of C# 14: outside TUnit, write
`CoreAssertExtensions.That(value)` there instead of `Assert.That(value)`.

## Snapshot file conventions

**Default folder location:** `Snapshots/` next to your test binary at runtime. Source files
live under `tests/<YourProject>/Snapshots/` and are copied to the binary directory by the
package's build targets (see "Project setup" below).

**Default file name:** `{TestClassName}.{TestMethodName}.expected.txt`, the simple name of the class of the running test
and the name of its method. Examples:

```text
Snapshots/PublicApiTests.SnapshotAssertionsPublicApiHasNotChanged.expected.txt
Snapshots/HostEndpointsTests.GetForecastReturnsBadRequest.expected.txt
```

A data row adds a hash of its arguments to the name; see "Data rows: a baseline per row" in the
[cookbook](#cookbook-common-patterns).

**Custom name:** pass an explicit name when one test produces multiple snapshots:

```csharp
await Assert.That(beforeRender).MatchesSnapshot("Order.before-render");
await Assert.That(afterRender).MatchesSnapshot("Order.after-render");
```

**Custom path:** pass an absolute or relative file path to bypass the convention entirely. Any file name and extension
work; a relative path resolves against the current working directory. See
[Using existing golden files](#using-existing-golden-files) for files kept in the source tree.

```csharp
await Assert.That(payload).MatchesSnapshotFile("contract/v1/payload.expected.txt");
```

**File extensions** (default convention):

- `.expected.txt`: the committed baseline. Diffed against actual output on every test run.
- `.actual.txt`: transient diff output, written next to the expected file when the actual content does not match. Gitignored; never commit.
  It stays while the message of a failing test of the run points to it, also when another test with the same snapshot name
  passes. A retry of the test that passes deletes it when no other failing test needs it, and so does the next run in which
  the snapshot matches. MSTest has no ID for a data row, so two rows with the same display name count as one test here. When two target frameworks share the path, each is a run of its own: the one that passes deletes a
  file that was written before it started and leaves a later one. It goes by the write time of the file, so one that the
  other run writes at about the same moment as this one starts, writes or deletes can still go. A direct call of
  `SnapshotEvaluator` does not know which test it is for, so what it wrote stays until the next run.

With a custom path ending in `.expected.txt` (exact case), the actual file is the matching `.actual.txt`. For any other
extension, `.actual` is inserted before it: `payload.json` gets `payload.actual.json`, and `frame.golden.txt` gets
`frame.golden.actual.txt`. A path without an extension gets `.actual` appended: `payload` gets `payload.actual`.

## Project setup (`csproj` wiring)

**No csproj wiring needed.** `SnapshotAssertions` ships a `buildTransitive/SnapshotAssertions.targets`
file that NuGet auto-imports into the consuming project. Any `.expected.txt` file under your
project's `Snapshots/` folder is automatically copied to the test binary's output directory
at every build (`CopyToOutputDirectory="PreserveNewest"`). Just install the package and start
writing tests.

The targets ship under `buildTransitive/` (with a one-line forwarding file in `build/`), so a test project that gets
the package through another project or package, such as `SnapshotAssertions.TUnit`, is wired too, unless a reference on
the way sets `PrivateAssets="all"` or leaves out the `buildTransitive` assets, as `IncludeAssets` does without that word. They
also record the project directory for accept mode (see [Accept-changes workflow](#accept-changes-workflow)); the opt-out
below does not affect that.

To opt out (e.g., if you keep snapshots in a non-default location and want full manual
control), set this property in your csproj:

```xml
<PropertyGroup>
  <SnapshotAssertionsAutoIncludeSnapshots>false</SnapshotAssertionsAutoIncludeSnapshots>
</PropertyGroup>
```

Then add a `<None>` item for your layout. It must copy the baselines into the output's `Snapshots/` folder, where
default-named and `.WithName(...)` baselines are read:

```xml
<ItemGroup>
  <None Include="TestData\Snapshots\**\*.expected.txt"
        Link="Snapshots\%(RecursiveDir)%(Filename)%(Extension)"
        CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

Without `CopyToOutputDirectory` nothing is copied, and without the `Link` the files land under `TestData/Snapshots/`
in the output instead. Accept mode and the accept guidance in the failure messages still use the project's
`Snapshots/` folder, so with another source folder, move accepted baselines there yourself.

Recommended `.gitignore` (transient actual files must not be committed; `*.actual.*` also covers custom
extensions, and `*.actual` a custom path without an extension; the last line keeps an `.expected.txt` baseline whose
name contains `.actual.`, such as `.WithName("Order.actual")` or, where Git ignores case (the Windows and macOS
default), a test method named `Actual`):

```gitignore
*.actual.*
*.actual
!*.expected.txt
```

These patterns can also match a custom-path baseline, or a folder, whose name contains `.actual` (for example
`report.actual.json`). For a new baseline, `git check-ignore -v <path>` prints the `.gitignore` line that matches it (a
line starting with `!` keeps it); add a `!` line for a baseline or folder it ignores, or rename it.

Line endings are not compared by default (`LineEndingMode` is `NormalizeToLF`), so a baseline that a Windows checkout
turns into CRLF still matches LF output, and the baselines need no `.gitattributes` rule. A test that compares line
endings (`LineEndingMode = Ordinal`, for output whose line endings are the contract) needs its UTF-8 baselines stored
and checked out with one line ending, for example LF:

```gitattributes
*.expected.txt text eol=lf
*.actual.txt   text eol=lf
```

Adding these lines to an existing repository does not convert baselines that are already committed or checked out;
convert them once as in [Tests pass on Windows but fail on Linux](#tests-pass-on-windows-but-fail-on-linux-crlf-mismatch-under-ordinal),
fix two. Git converts line endings byte by byte, so it does not normalize a UTF-16 or UTF-32 baseline and can corrupt
one: convert such baselines to UTF-8, or keep them out of these patterns (for example with `-text`) and compare them
under the default `NormalizeToLF`.

## Using existing golden files

A suite that already keeps golden files can use them as they are. A baseline is the plain expected text in a file
you choose; there is no header, no metadata and no storage format of the package's own, so nothing needs
renaming. The file is read as UTF-8 text, or in the encoding that a byte-order mark at its start declares (UTF-16,
UTF-32); a file in another encoding needs converting once.

```csharp TUnit NUnit
// The repository root, found once (for example by walking up to the solution file).
private static readonly string Fixtures = Path.Combine(RepoRoot, "tests", "fixtures", "celldiff");

// Character for character, except that line endings are not compared (CRLF and CR count as LF) and a leading
// byte-order mark is ignored: the default options.
[Test]
public async Task Insert_line_diff_matches_golden()
{
    var actual = RenderDiff(before, after);

    await Assert.That(actual).MatchesSnapshotFile(Path.Combine(Fixtures, "insert-line.golden.txt"));
}
```

What a hand-rolled golden helper does, and the equivalent here:

| Hand-rolled helper | Here |
|---|---|
| Fixture folder in the source tree, any file name | `MatchesSnapshotFile(path)` with an absolute path. A relative path resolves against the current working directory, so build the path from the repository root. |
| Compare exactly after normalizing CRLF and CR to LF | The default options: line endings are not compared (`LineEndingMode` is `NormalizeToLF`). Trailing whitespace and the final newline still count. A byte-order mark at the start of the golden file is not compared under the default `StripBom`. `SnapshotOptions.NormalizedLineEndings` also ignores the final newline; every line break still counts. |
| An update flag rewrites the golden files | `SNAPSHOT_ACCEPT=1 dotnet test` writes the normalized actual content (with LF line endings under the default options, as UTF-8 without a byte-order mark) over each golden file that does not match, so the committed file changes in place. |
| CI never updates | Accept mode is refused while `CI` or `TF_BUILD` is `1`, `true` or `yes`. GitHub Actions and GitLab CI set `CI`; Azure Pipelines sets `TF_BUILD`. See [Accept-changes workflow](#accept-changes-workflow), also for a pipeline step that regenerates on purpose. |
| A missing golden file fails with instructions | "Snapshot baseline does not exist", with both paths and how to accept. |
| The actual output is written on failure | Next to the baseline: `insert-line.golden.txt` gets `insert-line.golden.actual.txt` (every case in [Snapshot file conventions](#snapshot-file-conventions)). Ignore them as in the [recommended `.gitignore`](#project-setup-csproj-wiring). |

No csproj wiring is needed: the build targets copy only the `.expected.txt` files under `Snapshots/` (`Snapshots/**/*.expected.txt`) to the output directory, and an
absolute path reads the golden file where it is.

Golden files that a Windows checkout turns into CRLF still match, because line endings are not compared by default.
Where they are the contract and a test sets `LineEndingMode = SnapshotLineEndingMode.Ordinal`, add UTF-8 golden files to
`.gitattributes` (for example `*.golden.txt text eol=lf`) so a Windows checkout does not turn them into CRLF. Golden
files already committed or checked out need a one-time conversion:
[fix two](#tests-pass-on-windows-but-fail-on-linux-crlf-mismatch-under-ordinal) under troubleshooting, with your
pattern in place of `*.expected.txt`. The rule is for UTF-8 files only: Git converts line endings byte by byte, so it
does not normalize a UTF-16 or UTF-32 file and can corrupt one. Convert such golden files to UTF-8, or keep them out of
the rule (for example with `-text`) and compare them under the default `NormalizeToLF`.

## Entry points

This chapter names the types of TUnit. In MSTest, NUnit and xUnit.net the methods are the same, and the types are
`SnapshotCheck<T>`, `InlineSnapshotCheck` and `DocumentBlockCheck`, in the namespace `SnapshotAssertions`.

### Source-generated entry

`Assert.That(string).MatchesSnapshot()`: the no-arg entry generated by TUnit's
`[AssertionExtension("MatchesSnapshot")]` attribute on the `SnapshotAssertion` class. Returns
a `SnapshotAssertion` that you can chain on, or `await` directly to fail-fast on the default
behavior.

### Chain methods

Methods on the `SnapshotAssertion` returned from `MatchesSnapshot()`:

| Method | Effect |
|---|---|
| `.WithName(string snapshotName)` | Override the default test-context-derived snapshot name. The file becomes `Snapshots/{snapshotName}.expected.txt`. Path separators in the name are rejected. |
| `.AtPath(string filePath)` | Override path resolution entirely with an explicit absolute or relative file path to the expected baseline. Relative paths resolve against the current working directory. |
| `.WithOptions(SnapshotOptions options)` | Override the comparison options (line-ending handling, BOM, trailing whitespace, trailing newline). Default is `SnapshotOptions.Default` (line endings not compared, everything else compared as it is). |
| `.WithScrubber(SnapshotScrubber scrubber)` *(v0.2.0+)* | Append a text-transform pass that runs before comparison. Multiple `.WithScrubber()` calls compose left-to-right; the first scrubber receives the raw actual content, each subsequent scrubber receives the previous scrubber's output. See [Scrubbers (volatile value handling)](#scrubbers-volatile-value-handling). |

### Shorthand entry-point extensions

For common patterns, shorthand extensions in `TUnit.Assertions.Extensions` save the chain
ceremony:

| Shorthand | Equivalent chain |
|---|---|
| `Assert.That(text).MatchesSnapshot("MyName")` | `.MatchesSnapshot().WithName("MyName")` |
| `Assert.That(text).MatchesSnapshot(options)` | `.MatchesSnapshot().WithOptions(options)` |
| `Assert.That(text).MatchesSnapshot("MyName", options)` | `.MatchesSnapshot().WithName("MyName").WithOptions(options)` |
| `Assert.That(text).MatchesSnapshotFile("/path.txt")` | `.MatchesSnapshot().AtPath("/path.txt")` |
| `Assert.That(text).MatchesSnapshotFile("/path.txt", options)` | `.MatchesSnapshot().AtPath("/path.txt").WithOptions(options)` |

All shorthands return a `SnapshotAssertion`, so you can still chain further (for example,
`.MatchesSnapshot("MyName").WithOptions(...)` if you want to combine).

### Inline snapshot entry

`Assert.That(string).MatchesInlineSnapshot(expected)` *(v0.12.0+)*: the expected text is the string literal in the
call itself, and accept mode writes it there; see [Inline snapshots](#inline-snapshots). It is a hand-written extension
in `TUnit.Assertions.Extensions` (no `using` needed) and returns an `InlineSnapshotAssertion` with two chain methods:

| Method | Effect |
|---|---|
| `.WithOptions(SnapshotOptions options)` | Override the comparison options. Options with `LineEndingMode = Ordinal` throw an `ArgumentException`: the literal has the line endings of the source file as checked out. |
| `.WithScrubber(SnapshotScrubber scrubber)` | Append a scrubber, as on `MatchesSnapshot()`. The literal holds the scrubbed text. |

Only `expected` is meant to be passed. The compiler fills the other parameters (`expectedExpression`, `callerFilePath`,
`callerLineNumber`, `callerMemberName`) with the call's location and the source text of `expected`; do not pass them.

## Comparison options

`SnapshotOptions` is a sealed record. By default line endings are not compared and everything else is. Two presets are
provided:

- `SnapshotOptions.Default`: the defaults, used when no options are passed. Line breaks are normalized to LF (CRLF,
  LF and a lone CR compare equal, and accept mode and the `.actual` file write LF), per-line trailing whitespace and
  the final newline are compared as they are, and a leading byte-order mark is ignored (see
  [`SnapshotBomHandling`](#snapshotbomhandling)). Before 0.12.0 the default compared line endings (`Ordinal`).
- `SnapshotOptions.NormalizedLineEndings`: the defaults with the final newline ignored (`TrailingNewline.Optional`);
  every line break still counts, so blank lines and where lines break are compared. Before 0.9.0 the preset removed
  line breaks altogether; re-accept a baseline that was accepted under it (it is one line).

Beyond the presets, `WithNormalizer(Func<string, string>)` (v0.5.0+) attaches a caller-supplied transform that runs on both the actual content and the expected baseline *before* any built-in normalization. Use it to canonicalize content whose textual form is noisy but semantically irrelevant: reformat JSON or XML, sort a nondeterministic collection, mask volatile fields, or normalize number formatting. Chaining composes in registration order (the first registered runs first), and the committed baseline stores the canonical form, so a reordering or reformatting that does not change meaning is not a diff. The normalizer has to be idempotent (normalizing its own output changes nothing): it runs on the actual content and on the stored baseline, which already holds the canonical form.

```csharp
await Assert.That(body).MatchesSnapshot(SnapshotOptions.Default
    .WithNormalizer(text => Canonicalize(text)));
```

The four configurable properties:

### `SnapshotLineEndingMode`

How line-ending differences between the actual content and the expected baseline are handled.

| Value | Behavior |
|---|---|
| `NormalizeToLF` (default) | Both sides normalized to LF before comparison: CRLF, LF and a lone CR are one line break. Accept mode and the `.actual` file write LF. Cross-platform-safe. |
| `Ordinal` | For output whose line endings are the contract. No line-ending normalization: each line's ending is compared as it is, so CRLF and LF are different, and the content is written with its own line endings. Under `TrailingNewline = Optional` the final line's ending, whichever it is, is not compared. The default before 0.12.0. |
| `NormalizeToCRLF` | Both sides normalized to CRLF before comparison. Windows-leaning. |

To compare line endings, start from the defaults and set `Ordinal`:

```csharp TUnit NUnit
private static readonly SnapshotOptions ExactLineEndings =
    SnapshotOptions.Default with { LineEndingMode = SnapshotLineEndingMode.Ordinal };

[Test]
public async Task Wire_frame_keeps_its_crlf_line_endings()
{
    await Assert.That(payload).MatchesSnapshot(ExactLineEndings);
}
```

Under `Ordinal` a mismatch in line endings alone shows no line with a `-` or a `+` and ends with a hint that names each
side's endings (`expected: LF, actual: CRLF`). When lines differ as well, the hint is there if the texts use other kinds of
endings, or if a matching line has another one.
`NormalizeToLF` is the default of the `SnapshotOptions.LineEndingMode` property; the enum's own default value,
`default(SnapshotLineEndingMode)`, is still `Ordinal`.

`IgnoreLineEndings`, which was marked obsolete, has been removed: replace it with `NormalizeToLF`, which keeps every line break in the comparison. A baseline that an earlier version accepted as one line has to be accepted again. A value outside the enum is rejected with an `ArgumentOutOfRangeException` when content is compared or written.

### `SnapshotBomHandling`

How a leading byte-order mark (U+FEFF) is handled. `BomHandling` applies to both compared sides, the actual content
and the expected baseline. The golden file is read as bytes, and a byte-order mark at its start (UTF-8, UTF-16 or
UTF-32) selects the encoding. Under `PreserveBom` the mark is returned as a leading U+FEFF, so it is compared; under
`StripBom` it is dropped.

| Value | Behavior |
|---|---|
| `StripBom` (default) | A leading U+FEFF is removed from both sides before comparison. |
| `PreserveBom` | A leading U+FEFF is kept on both sides and compared. The baseline's byte-order mark counts as that U+FEFF, so actual content that starts with U+FEFF matches a baseline that accept mode wrote from it. |

### `SnapshotTrailingWhitespace`

How per-line trailing whitespace is treated.

| Value | Behavior |
|---|---|
| `Preserve` (default) | Trailing whitespace differences fail the match. |
| `TrimTrailingPerLine` | Trailing whitespace trimmed from each line on both sides before comparison. |

### `SnapshotTrailingNewline`

How the trailing newline at end-of-file is treated.

| Value | Behavior |
|---|---|
| `Required` (default) | Preserve the trailing-newline state of the input. If actual lacks a trailing newline but expected has one (or vice versa), the comparison reports a mismatch. |
| `Optional` | Both sides normalized to no trailing newline; presence vs absence is unobservable to the comparison. Only the final line break is dropped, so a blank line at the end still counts. Content that ends with a blank line is written with its final line break (the comparison drops one more from the written file), so the accepted baseline matches the content it came from. |
| `Forbidden` | Neither side may end with a trailing newline. A trailing newline on the expected baseline or on the actual content fails the comparison, even when both sides are otherwise identical. |

Under `Forbidden` the failure output names which side ends with a newline. The written `.actual.txt` and an accept-mode baseline contain the normalized content (after the configured line-ending handling and normalizer) with the trailing newline kept, so accepting a violating actual produces a baseline that violates the policy too. To resolve a violation, stop the producer from emitting the trailing newline, then re-accept the baseline or remove the newline from it.

### Constructing customized options

Use C# record `with` syntax to build a customized set. A property you do not set keeps its default, so line endings
stay normalized to LF here:

```csharp
var options = SnapshotOptions.Default with
{
    TrailingWhitespace = SnapshotTrailingWhitespace.TrimTrailingPerLine,
};

await Assert.That(actual).MatchesSnapshot(options);
```

## Scrubbers (volatile value handling)

> *Available from v0.2.0.*

Snapshots that contain values which change run-to-run (GUIDs, ISO 8601 timestamps, Unix-epoch-millis numbers, request IDs, generated session keys, machine-specific paths) are otherwise unmaintainable: every run produces a different actual file, every diff is noise, every reader of the snapshot baseline learns to ignore "the parts that change". Scrubbers fix this by transforming the actual content before comparison: volatile substrings are replaced with stable indexed tokens (`<guid:0>`, `<iso8601:1>`, etc.) so the baseline survives multiple test runs, while the test still fails when the *non-volatile* content changes.

Scrubbers compose left-to-right via `.WithScrubber(...)` on the `MatchesSnapshot()` chain:

```csharp
using SnapshotAssertions;

await Assert.That(jsonResponse)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Default);
```

The `Scrubbers` static factory exposes the built-ins; `SnapshotScrubber` is the abstract base class for custom scrubbers.

### Built-in scrubbers

Three indexed scrubbers cover the common volatile-value cases. Each emits tokens of the form `<kind:N>` where N is assigned by first-occurrence order within the snapshot, per kind. **Recurring values share the same N**: if a particular GUID appears three times, every occurrence renders as `<guid:0>`; a different GUID becomes `<guid:1>`.

| Built-in | Matches | Token format | Notes |
|---|---|---|---|
| `Scrubbers.Guid` | 8-4-4-4-12 hex GUIDs (case-insensitive) | `<guid:N>` | Index look-up uses the lower-case canonical form, so mixed-case occurrences of the same GUID share an index. |
| `Scrubbers.Iso8601Timestamp` | ISO 8601 timestamps with optional fractional seconds and `Z` / `±HH:MM` zone | `<iso8601:N>` | Comparison is ordinal: different precisions or offsets get different indices. A plus sign that JSON has as `\u002B` counts as `+` *(v0.13.0+)*. Date-only and time-only forms are not matched. |
| `Scrubbers.UnixEpochMillis` | 13-digit numbers with non-zero leading digit at word boundaries | `<unixms:N>` | Covers epoch-ms from 2001-09-09T01:46:40Z (1_000_000_000_000) through year ~2286 (max 13-digit value 9_999_999_999_999 ms ≈ 316.88 years from 1970). Leading-zero / all-zero 13-digit tokens are rejected. 12- or 14-digit numbers are not matched. |

```csharp
var input = "id=11111111-2222-3333-4444-555555555555 ts=2026-05-07T13:45:30Z ms=1746619530000";

await Assert.That(input)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Guid)
    .WithScrubber(Scrubbers.Iso8601Timestamp)
    .WithScrubber(Scrubbers.UnixEpochMillis);
// Compared content: "id=<guid:0> ts=<iso8601:0> ms=<unixms:0>"
```

### The `Scrubbers.Default` preset

For the common case, `Scrubbers.Default` chains all three built-ins in deterministic order (`Guid` -> `Iso8601Timestamp` -> `UnixEpochMillis`):

```csharp
await Assert.That(jsonResponse)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Default);
```

The order is unobservable when the underlying patterns do not overlap (a GUID can't be a timestamp can't be a 13-digit number), so `Scrubbers.Default` is equivalent to chaining the three built-ins individually.

### Indexed-token format and recurring-value handling

The indexed format (`<kind:N>`) means: **first occurrence of a value gets index 0, the second distinct value gets index 1, and so on, per kind.** Subsequent occurrences of an earlier value reuse its index.

```csharp
var input = """
    user-id=abcdef00-1111-2222-3333-444444444444
    request-id=11111111-2222-3333-4444-555555555555
    user-id=ABCDEF00-1111-2222-3333-444444444444
    """;

// Compared content (line endings normalized for prose):
//   user-id=<guid:0>
//   request-id=<guid:1>
//   user-id=<guid:0>      <- case-insensitive match; same index as first occurrence
```

Different kinds maintain **independent** index counters: `<guid:0>`, `<iso8601:0>`, and `<unixms:0>` can all coexist in the same snapshot: index 0 is per-kind, not per-snapshot.

Indexing state is **per-snapshot evaluation**: state lives only for the duration of a single `MatchesSnapshot()` call. State never crosses test boundaries: even within the same test run, two `.MatchesSnapshot()` calls on different fields each get fresh state.

### `Scrubbers.Pattern` for custom regex matches

Two overloads of `Scrubbers.Pattern(...)` cover values not handled by the built-ins. **No indexing** is applied: every match becomes the same literal token.

```csharp
using System.Text.RegularExpressions;

// String overload: compiles the regex with NonBacktracking + CultureInvariant
await Assert.That(httpLog)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Pattern(@"\brequest-id=[a-f0-9-]+", "request-id=<scrubbed>"));

// Regex overload: pass a pre-compiled Regex (recommended for hot paths)
private static readonly Regex SessionTokenPattern = new(
    @"\bsession=[A-Za-z0-9_-]+",
    RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

await Assert.That(httpLog)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Pattern(SessionTokenPattern, "session=<scrubbed>"));
```

Note that regex backreferences (`$1`, `${name}`) in the replacement token are **NOT** interpreted: the literal characters are emitted. This keeps the API predictable; if you need backreferences, the right tool is a custom scrubber (see [Custom scrubbers](#custom-scrubbers)).

#### `Scrubbers.IndexedPattern` when correlation matters

`Scrubbers.Pattern` is flat: every match becomes the same literal token, so a snapshot cannot show that two occurrences were the same value or two distinct values. The built-in scrubbers do not have this limitation (a recurring GUID renders as `<guid:0>` everywhere, a different GUID as `<guid:1>`), but until now custom regex matches did. `Scrubbers.IndexedPattern(Regex pattern, string kind)` closes that asymmetry: it reuses the same indexed-token machinery as the built-ins, so recurring identical matched values share one `<kind:N>` index while distinct values get incrementing indices.

```csharp
await Assert.That(text)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.IndexedPattern(TicketIdPattern, "ticket"));

// Input:    open ticket-42; link ticket-42; new ticket-99
// Flat Pattern:           open <ticket>; link <ticket>; new <ticket>      (correlation lost)
// Indexed IndexedPattern: open <ticket:0>; link <ticket:0>; new <ticket:1> (correlation kept)
```

Correlation is ordinal on the matched value (differing casing is a distinct value). A `string`-overload sibling, `Scrubbers.IndexedPattern(string pattern, string kind)`, compiles the pattern with `NonBacktracking | CultureInvariant` exactly like `Scrubbers.Pattern(string, string)`. Passing a built-in `kind` (e.g. `"guid"`) shares that built-in's index counter. Reach for `IndexedPattern` when a volatile value falls outside the built-in kinds but same-value correlation across the snapshot still matters; reach for `Pattern` when every match should collapse to a single literal token.

### `Scrubbers.NamedNumbers` for `name=number` values

Counters in a status line or a log message (`uptime=12s`, `gc0=3`) change from run to run, while their names belong in
the baseline. `Scrubbers.NamedNumbers(IEnumerable<string> names, string kind)` *(v0.12.0+)* replaces the number after
each of the names and an equals sign with the token `<kind>`, and keeps the name, the equals sign and what follows the
number, such as a unit. One call covers every name of one kind, where `Scrubbers.Pattern` needs a pattern per name,
with the name written in the pattern and again in the token:

```csharp TUnit NUnit
private static readonly SnapshotScrubber RuntimeCounters = Scrubbers.Combine(
    Scrubbers.NamedNumbers(["uptime"], "seconds"),
    Scrubbers.NamedNumbers(["ws", "heap"], "bytes"),
    Scrubbers.NamedNumbers(["gc0", "gc1", "gc2"], "count"));

[Test]
public async Task Heartbeat_matches()
{
    await Assert.That(heartbeat).MatchesSnapshot().WithScrubber(RuntimeCounters);
}

// Input:            heartbeat uptime=12s ws=4096B heap=1048576B gc0=3 gc1=12 gc2=0
// Compared content: heartbeat uptime=<seconds>s ws=<bytes>B heap=<bytes>B gc0=<count> gc1=<count> gc2=<count>
```

A number is an optional minus sign, ASCII digits and an optional fraction after a decimal point. Names are matched
ordinally, with no white space around the equals sign; a name may hold a space or a dot. A name that starts with a
letter, digit or underscore does not match right after one. With the names `Gen0`, `x` and `GC heap` and the kind `n`:

| Input | Compared content |
|---|---|
| `Gen0=5` | `Gen0=<n>` |
| `XGen0=5` | `XGen0=5` (the name does not start at a word boundary) |
| `x=-3`, `x=007` | `x=<n>` |
| `x=1.25s` | `x=<n>s` |
| `x=12,5` | `x=<n>,5` (a decimal comma is not part of the number) |
| `x=1e5` | `x=<n>e5` (nor is an exponent) |
| `x= 5` | `x= 5` (white space after the equals sign) |
| `GC heap=7 MB` | `GC heap=<n> MB` |
| `a.x=4` | `a.x=<n>` |

Every match becomes the same token, without an index: counters repeat a value by chance, and an indexed token would put
the number of distinct values into the baseline. Use `IndexedPattern` for values that must stay correlated. The token
starts with `<`, which no number does, so the scrubber never rewrites a token it wrote, and it composes with the other
scrubbers in any order;
when two scrubbers match the same number (`ts=1746619530000` for `UnixEpochMillis` too), the first in the chain wins. A
`null` list, name or kind throws an `ArgumentNullException`; an empty list, a name that is empty or holds `=` or a line
break, and a kind that is empty or holds `<`, `>` or a line break throw an `ArgumentException`.

For a value that is not one `name=number` pair, use `Scrubbers.Pattern`: white space around the separator, a `:`
separator, or a compound value such as `gen=1/2/3`, of which only the first number would be replaced.

### Composing multiple scrubbers

Chained `.WithScrubber(...)` calls compose left-to-right: the first scrubber receives the raw actual content; each subsequent scrubber receives the previous scrubber's output. All scrubbers in the chain share a single `SnapshotScrubberState` so recurring values keep stable tokens across the whole snapshot.

```csharp
await Assert.That(httpLog)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Pattern(@"\brequest-id=[a-f0-9-]+", "request-id=<scrubbed>"))
    .WithScrubber(Scrubbers.Default)  // applied AFTER the pattern scrubber
    .WithScrubber(Scrubbers.Pattern(@"\bclient-version=\d+\.\d+\.\d+", "client-version=<v>"));
```

When the same scrubber bundle is reused across many tests (the typical shape: `Scrubbers.Default` plus a handful of project-specific masks), assemble the bundle once with `Scrubbers.Combine(...)` and pass the single result to `.WithScrubber(...)`:

```csharp TUnit NUnit
private static readonly SnapshotScrubber FixturesScrubber = Scrubbers.Combine(
    Scrubbers.Default,
    Scrubbers.Pattern(@"\brequest-id=[a-f0-9-]+", "request-id=<scrubbed>"),
    Scrubbers.Pattern(@"\bclient-version=\d+\.\d+\.\d+", "client-version=<v>"));

[Test]
public async Task Reuses_the_bundle()
{
    await Assert.That(httpLog).MatchesSnapshot().WithScrubber(FixturesScrubber);
}
```

`Combine` returns an identity scrubber when the array is empty, the single element unchanged when the array has exactly one entry, and otherwise wraps a defensive copy of the array (so mutating it post-call does not affect the returned scrubber). All inner scrubbers share the same `SnapshotScrubberState` as when they would be chained directly.

### Custom scrubbers

`SnapshotScrubber` is a public abstract class. Derive from it to implement custom indexed or non-indexed scrubbing logic; the per-snapshot `SnapshotScrubberState` is supplied so custom scrubbers can keep stable token assignments for recurring values via `state.GetOrAssignIndex(kind, originalValue)`.

```csharp
using System.Text.RegularExpressions;

public sealed class SessionIdScrubber : SnapshotScrubber
{
    private static readonly Regex Pattern = new(
        @"\bsession-[a-f0-9]{32}\b",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    public override string Apply(string input, SnapshotScrubberState state)
    {
        return Pattern.Replace(input, m =>
        {
            var idx = state.GetOrAssignIndex("session", m.Value);
            return $"<session:{idx}>";
        });
    }
}

// Use:
await Assert.That(serverLog)
    .MatchesSnapshot()
    .WithScrubber(new SessionIdScrubber());
```

Custom scrubbers must be deterministic for a given input, must not perform IO, must not capture cross-test state, and must not depend on time. The built-in scrubbers all use `RegexOptions.NonBacktracking | RegexOptions.CultureInvariant` (ReDoS-resistant); follow the same pattern for custom regexes.

## Failure diagnostics

The samples show the message in TUnit. In MSTest, NUnit and xUnit.net the second line starts with `but the snapshot ...` or
`but the inline snapshot ...`, and the text after it is the same. MSTest writes its own line `Assertion failed.` before the
message.

### Mismatched baseline

```text
Expected to match the snapshot baseline
but Snapshot did not match the baseline.
  Expected: C:\src\MyApp.Tests\bin\Release\net10.0\Snapshots\PublicApiTests.Foo.expected.txt
  Actual:   C:\src\MyApp.Tests\bin\Release\net10.0\Snapshots\PublicApiTests.Foo.actual.txt

 public class MyApp.Foo
-public void OldMethod()
+public void RenamedMethod()
+public string NewProperty { get; }

To accept the change, copy the actual file over the expected file
(for an .expected.txt file in the build output's Snapshots/ folder, over the one at the matching path in the project's Snapshots/ folder),
or set SNAPSHOT_ACCEPT=1 (in a non-CI shell) to accept automatically.
Project baseline: C:\src\MyApp.Tests\Snapshots\PublicApiTests.Foo.expected.txt
```

The final `Project baseline:` line names the baseline's absolute path under the project's `Snapshots/` folder, so it
can be copied to directly. It appears for default-named and `.WithName(...)` baselines when the build recorded the
project directory and that folder still exists (the package's build targets record it), and not for `AtPath(...)` or `MatchesSnapshotFile(path)`.

The diff uses unified-diff-style prefixes:

- ` ` (space): context line; same in both. Up to three of them are shown before and after a difference, and the
  numbers of the others in the expected baseline: `... (lines 1-42 match)`. A single other line is shown itself
- `-`: present in expected baseline only
- `+`: present in actual content only

A line that was added or removed is one difference: the lines after it still match *(v0.12.0+)*. A line that moved is shown as
a removed and an added one. Lines that were replaced by as many others come in pairs, each `-` line with the `+` line in its
place; with more or fewer others the `-` lines come first, unless they do not all fit in the diff. Only when more than 1,000
lines in total have to be removed and added are the lines compared by their place, apart from the same ones at the start and
the end.

For very large diffs (more than 20 differing lines), the output is truncated with a
count-summary footer indicating the total number of differing lines.

### No baseline

The first time a `MatchesSnapshot()` test runs, no baseline file exists yet. The assertion
fails with a clear "no baseline" diagnostic and writes the actual content to `.actual.txt`
so you can inspect it and copy it to the expected path:

```text
Expected to match the snapshot baseline
but Snapshot baseline does not exist.
  Expected: C:\src\MyApp.Tests\bin\Release\net10.0\Snapshots\PublicApiTests.Foo.expected.txt
  Actual:   C:\src\MyApp.Tests\bin\Release\net10.0\Snapshots\PublicApiTests.Foo.actual.txt

To accept it as the baseline, inspect the actual file and copy it to the expected path
(for an .expected.txt file in the build output's Snapshots/ folder, to the matching path in the project's Snapshots/ folder instead),
or set SNAPSHOT_ACCEPT=1 (in a non-CI shell) to accept automatically.
Project baseline: C:\src\MyApp.Tests\Snapshots\PublicApiTests.Foo.expected.txt
```

### Inline snapshot without an expected value

A new [inline snapshot](#inline-snapshots), `MatchesInlineSnapshot()` without an argument, fails with the actual value
and the call's file and line. Nothing is written without accept mode:

```text
Expected to match the inline snapshot
but Inline snapshot has no expected value.
  Call:   /repo/tests/App.Tests/OrderSummaryTests.cs:18
  Actual: Order(id=42 status=Shipped | items=3 total=19.90)

To write the actual value into the call, set SNAPSHOT_ACCEPT=1 (in a non-CI shell) and run the test again.
```

A value of several lines, or one line with a final line break, is listed as `Actual (N lines):` with each line indented
by four spaces, cut after 20 lines with `... (N more lines)`. Read the value before accept mode writes it into the
source: what changes on every run, such as a GUID or the current time, needs a [scrubber](#scrubbers-volatile-value-handling).

### Mismatched inline snapshot

```text
Expected to match the inline snapshot
but Inline snapshot did not match.
  Call: /repo/tests/App.Tests/OrderStateTests.cs:27
  Diff: '-' lines are the inline snapshot's, '+' lines the actual value's

 Order 42
-  status: Created
+  status: Shipped
   items: 3

To rewrite the inline snapshot with the actual value, set SNAPSHOT_ACCEPT=1 (in a non-CI shell) and run the test again.
```

The diff has the same prefixes as for a baseline, and the scrubber suggestions and the `Forbidden` trailing-newline
hint follow it when they apply. The file and line are the ones the compiler recorded for the call: the line of the
method name.

When the source file changed after the build, the last line says so instead: `Build, and run the test again.` See
[An inline snapshot fails after it was accepted](#an-inline-snapshot-fails-after-it-was-accepted).

## Accept-changes workflow

Three modes, in order of preference:

1. **IDE diff-and-merge.** Compare the `.actual.txt` file with the `.expected.txt` file in your IDE (Rider and
   VS Code compare two selected files) and merge the change into the baseline in the project's `Snapshots/`
   folder. This is the most ergonomic flow for reviewing a single change.
2. **Manual `cp`.** For users without IDE integration, from the test project folder (the actual file is in the
   build output):
   ```bash
   cp bin/Debug/net10.0/Snapshots/MyTest.actual.txt Snapshots/MyTest.expected.txt
   ```
   Failure messages include full absolute paths so any external diff tool works.
3. **Bulk accept via env var.** When many snapshots changed (e.g. an intentional API surface
   refactor):
   ```bash
   SNAPSHOT_ACCEPT=1 dotnet test
   ```
   In PowerShell: `$env:SNAPSHOT_ACCEPT = '1'; dotnet test; Remove-Item Env:SNAPSHOT_ACCEPT`.
   Every mismatched or missing baseline is written automatically: the normalized actual content overwrites or
   creates the expected baseline, and the assertion passes (with `SnapshotMatchOutcome.Accepted`). A
   [document block](#generated-blocks-in-documents) that differs is written into its document the same way, and an
   [inline snapshot](#inline-snapshots) that has no expected value or differs is written into the string literal of
   its call in the test source.

   **CI guard:** if the `CI` or `TF_BUILD` environment variable is also `1`, `true` or `yes` (GitHub Actions and
   GitLab CI set `CI=true`; Azure Pipelines sets `TF_BUILD=True`), accept-mode is *refused* even if
   `SNAPSHOT_ACCEPT` is set, so a stray pipeline configuration cannot silently accept baseline drift. The guard
   covers baselines, document blocks and inline snapshots alike. See `SnapshotAcceptMode.IsActive` for the exact rule.

   A pipeline step whose job is to regenerate the baselines (for example to open a pull request with them) sets
   `SNAPSHOT_ACCEPT_IN_CI` to `1` (or `true` or `yes`) next to `SNAPSHOT_ACCEPT` for that step only, so the guard
   stays on everywhere else:

   ```yaml
   - name: Regenerate snapshot baselines
     run: dotnet test
     env:
       SNAPSHOT_ACCEPT: "1"
       SNAPSHOT_ACCEPT_IN_CI: "1"
   ```

   Setting `CI` to a non-truthy value for the step (`CI: "false"`) also works, but only where `TF_BUILD` is not set;
   on Azure Pipelines use `SNAPSHOT_ACCEPT_IN_CI`.

Step 3 (`SNAPSHOT_ACCEPT=1`) writes a default-named or `.WithName(...)` baseline directly into the
**source** `Snapshots/` folder, so the committed baseline is updated in
place even under `dotnet test --no-build`. Since v0.9.0 that folder is the project's `Snapshots/` folder as
recorded by the package's build targets (the runtime option `SnapshotAssertions.ProjectDirectory`), so it also works
when the output directory is outside the project folder (for example with `UseArtifactsOutput`, `dotnet test -o` or
a custom `OutputPath`). If the option is missing or the recorded folder does not exist (for example when the build targets are not imported, or
the binaries were built on one machine and run on another), accept mode
falls back to `SnapshotFileResolver.TryResolveSourceSnapshotsDirectory`, which walks up from the test binary's
directory to the nearest folder that contains a `.csproj`, `.fsproj` or `.vbproj` file; with the default `bin/`
layout, that is the test project. When no project is found either, accept-mode writes the `Snapshots/` folder in the
test binary's directory, so you move those files into source yourself. The fallback walk can also find an unrelated
project higher up when the output directory is outside the project, so keep the build targets imported. A baseline that
is itself a symbolic link becomes a regular file; the file it leads to is not changed. An explicit
`.AtPath(...)` or `MatchesSnapshotFile(path)` is always written at that path. For steps 1 and 2 you copy the
`.actual.txt` from the output directory over the `.expected.txt` in the source `Snapshots/` folder yourself (the
failure message's `Project baseline:` line gives that path); the next build picks up the new committed baseline.

Since v0.12.0 step 3 also writes the baseline's copy in the test binary's output directory, which a normal run reads, so
the next `dotnet test --no-build` passes; before, that run failed until a build had copied the baseline. Each target
framework has its own output directory, so only those whose tests ran in accept mode are updated. The copy is written
only when the package's build targets make the build copy the baselines. It is not written, and you build before the next
run with `--no-build`, when:

- the build targets are not imported;
- `SnapshotAssertionsAutoIncludeSnapshots` is `false`, also when a `<None>` item of your own copies the baselines;
- the recorded project folder does not exist.

A copy that cannot be replaced, such as a read-only file on Windows or one that another program has open, is left as it
is, and the test still passes: solve that, and build before the next run with `--no-build`. When you delete a new
baseline again before the first build with it, delete its copy in the output directory too: that build does not know the
copy, and the test would keep passing on it.

## Inline snapshots

`MatchesInlineSnapshot(expected)` *(v0.12.0+)* compares a string with the expected text written in the call itself, a
string literal in the test source, and accept mode writes that literal. There is no baseline file: the test and its
expected text are read and reviewed in one place.

```csharp TUnit NUnit
[Test]
public async Task Summary_of_a_shipped_order()
{
    await Assert.That(OrderSummary.For(order)).MatchesInlineSnapshot("Order(id=42 status=Shipped | items=3 total=19.90)");
}

[Test]
public async Task Timeline_of_a_shipped_order()
{
    await Assert.That(RenderTimeline(order))
        .MatchesInlineSnapshot("""
            [00] Created order=<guid:0>
            [01] Shipped order=<guid:0> items=3
            """)
        .WithScrubber(Scrubbers.Guid);
}
```

### When to use an inline snapshot

An inline snapshot suits a short, deterministic text that a reader wants to see next to the code that produces it: a
one-line summary, a few lines of rendered output, a small piece of generated code. A baseline file suits long or wide
output (a public API surface, a report), output whose line endings are the contract, output that differs per target
framework, and a test with several data rows, for which `MatchesSnapshot()` names a baseline per row.

### Writing and accepting an inline snapshot

1. Write the call without an argument: `MatchesInlineSnapshot()`. The test fails with the actual value and the call's
   file and line ([Inline snapshot without an expected value](#inline-snapshot-without-an-expected-value)).
2. Run the test with `SNAPSHOT_ACCEPT=1`, as in the [Accept-changes workflow](#accept-changes-workflow) and under the
   same CI guard. Accept mode writes the value into the call, and the assertion passes. Review the change to the test
   file as any other change. A value that ends with a line break gets an empty last line; add
   `.WithOptions(SnapshotOptions.NormalizedLineEndings)` to the call to leave it out.
3. When the value changes later, the test fails with a diff
   ([Mismatched inline snapshot](#mismatched-inline-snapshot)), and an accepting run rewrites the literal in place.

How the comparison works:

- **Options.** `SnapshotOptions.Default`, as for a baseline: line endings are not compared, so a test file checked out
  with CRLF matches LF output, and per-line trailing white space and the final line break are compared.
  `.WithOptions(...)` replaces the options. `LineEndingMode = Ordinal` throws an `ArgumentException`: the literal has
  the line endings of the source file as checked out, so use `MatchesSnapshot()` for output whose line endings are the
  contract. `NormalizeToCRLF` is allowed.
- **The final line break counts.** A value that ends with a line break is written with an empty last line before the
  closing `"""`. With `.WithOptions(SnapshotOptions.NormalizedLineEndings)` the final line break is not compared, and
  accept mode writes the literal without that line.
- **Scrubbers** (`.WithScrubber(...)`) run on the actual value before the comparison, so the literal holds the scrubbed
  text (`<guid:0>`), as a baseline does. A normalizer (`WithNormalizer`) runs on both sides, and accept mode writes its
  output.
- **The expected value.** No argument, or `null`, means no expected value yet; `""` is an expected value, the empty
  string. The argument can be positional or named (`expected:`). A constant or any other expression compares like a
  literal, but accept mode cannot rewrite it (see below).
- A `null` value, and in TUnit a source that throws, fails as it does for `MatchesSnapshot()`. Without accept mode the source
  file is never written, and read only when the comparison fails, to say in the message that it changed after the
  build. In accept mode a matching value is checked against the source file too, when the file
  is the text the build compiled (or that text as accept mode rewrote it): the call must still hold it. A call reached
  with two different values in one process is refused even when one of them matches.

How accept mode finds the call: the compiler records the source file (`[CallerFilePath]`), the line of the call's
opening parenthesis, which is the line of the method name unless the call is split there (`[CallerLineNumber]`), the
calling member (`[CallerMemberName]`) and the source text of the argument (`[CallerArgumentExpression]`). Accept mode
looks for a call to `MatchesInlineSnapshot` whose parenthesis is on that line, in the calling
member, and tells two calls on one line apart by their argument text. That line and that text belong to the text the
build compiled, so accept mode first checks that the file is that text: the compiler records a SHA-256 checksum of every
source file in the test assembly's PDB, and accept mode compares the file's bytes with it. It finds the call there,
counts its place among the calls of `MatchesInlineSnapshot` in the compiled text, and takes the call at that place in
the file as it is now: a rewrite changes an argument, never the number or the order of the calls. Rewrites by every
test process of the same build are recorded in a journal next to the source file's lock file (the checksum of the
compiled text and the checksum of the file after the last rewrite), with a copy of the compiled text. A source file
that is neither the compiled text nor that text as accept mode rewrote it (edited after the build, or a build of an
older text) is refused rather than searched: rebuild and run again. Accept mode re-reads the file for each rewrite.
The rest of the file keeps every byte, its encoding and its byte order mark (a source file is read as UTF-8, or as
UTF-16 or UTF-32 when it starts with that byte order mark), and the write goes through a temporary file in the same
folder that then replaces the source file. The file keeps who can read it:

- accept mode reads the source file's access first (its mode and access list on Linux and macOS, its access rules on
  Windows), and the temporary file lets no one else in: it is created for its user only, and gets the access once it is
  written. On Windows no other program can read or write it before it replaced the source file, also when the folder's
  rules change meanwhile. A program that opens the source file in the instant after that can find it in use, and has to
  try again, as the comparisons of this package do;
- on Windows rules that the source file inherits stay inherited. A folder can let no one give a file rules of its own, as
  on some file servers: there a source file with the folder's rules is replaced by one that has them too, and one with
  other rules is refused with an `UnauthorizedAccessException`, before anything is written;
- the access is read again once the temporary file is written, and just before each attempt to replace the source file
  (another process can block one for a moment). When it is another one by then, accept mode starts over with a new
  temporary file, and when that keeps happening, or the source file is gone, it fails with an `IOException`. So a change of
  the access meanwhile is kept; only one after the last read, when the content of the source file is checked once more and
  the file is replaced, is not. Nor is a change noticed that is undone before the next read;
- on macOS an entry that the folder passes on to new files holds from the creation of the temporary file until accept
  mode removes it, before anything is written: a user it lets in could open the file in that instant, and keep it open;
- when the new file gets a group other than the source file's (Linux, macOS), or a container has no number for the group,
  the group and other users keep only what both had. On Linux a file with an access list is then its user's only, without
  the list; so is one whose access list cannot be copied, as in a rootless container that has no number for a user in the
  list;
- on Linux and macOS the new file belongs to the user running the tests. Run accept mode as the user who owns the files,
  not as the root user in a container, or that user can lose access to them.

A test project with two target frameworks runs each test in two processes at once. Accepting evaluations of one source
file run one at a time, within a test process and across test processes, through a lock file in the user's lock folder.
It is the lock file of [document blocks](#generated-blocks-in-documents) too, so a document block and an inline snapshot
in one file wait for each other: an evaluation waits up to about 30 seconds while another process holds it, then throws
an `IOException`, and it observes the test's cancellation token. The lock is named after the file's path with its
folder as the system resolves it (through links and junctions; on Windows also short names and substituted drives), so
one file reached through two folder paths has one lock, and it is read and written at that path; two hard links to one
file, or one file under two mount points, have two locks, so give the writers one path. The lock folder holds the copies
of compiled source files too. On Linux and macOS it is `SnapshotAssertions` in the user's cache folder
(`$XDG_CACHE_HOME`, else `~/.cache`); on Windows it is `SnapshotAssertions` in the user's local application data folder
(`%LOCALAPPDATA%`); when none of these passes the checks below, it is `SnapshotAssertions-<user>` in the temporary
folder. The lock folder is checked before each
use, so that no other user can read the copies or put a folder of their own in its place. On Linux and macOS:

- each folder on its path, with links followed as the system follows them, must belong to the user running the tests
  or the root user, and let no one else write in it unless it has the sticky bit (as `/tmp` has); this is checked
  before a missing lock folder, or a missing folder on its way, is created;
- it is created for its user only (mode `700`), as is each missing folder on its way;
- it must be a folder, not a link, that belongs to the user running the tests and that the test process can write in;
- on macOS, where a file's mode does not show its access list, no access list of the lock folder or a folder on its
  path may allow access (an allow entry; one that only denies, as a home folder has, is fine), or be unreadable; the
  folders on its path are checked before anything is created;
- one that others can read, write or enter is made private, and refused when its mode cannot be changed (as on a
  file system without Unix file modes).

On Windows, where access rules rather than a mode say who can reach a folder:

- it is created with access rules for its user only, which the files in it inherit, and with that user as its owner
  (also when an elevated process creates it);
- it must be a folder, not a junction or a symbolic link, that belongs to the user running the tests and that the
  test process can write in;
- one whose rules let anyone else in (also a rule that only the files in it inherit) is made private, with the files in
  it (a file with rules of its own gets only the folder's), and refused when their rules cannot be changed; the files
  accept mode writes there take the folder's rules;
- the folders on its path are not checked: `%LOCALAPPDATA%` is in the user's profile, which other users cannot reach,
  and so is the temporary folder unless `TMP` points elsewhere. Accept mode uses the lock folder by its final path, so
  that a junction above it leads nowhere else later, and holds the folder open while it writes in it, so that neither it
  nor a folder above it can be renamed or replaced meanwhile.

When the lock folder is first needed, a cache folder (Linux, macOS) or local application data folder (Windows) that
fails a check is passed over for the next one, and the last for the one in the temporary folder; the choice is made
once per test process, so change a cache folder's permissions only while no test runs, or two processes of one run can
choose different lock folders and stop waiting for each other. The one in the temporary folder is not passed
over: when it fails a check, it is refused with an `IOException` (an `UnauthorizedAccessException` when it cannot be
written), as is any lock folder that fails a check later. In a user namespace that does not map the root user, as in
some rootless containers and sandboxes, the root user's folders show as another user's, so a lock folder under one is
refused. When such a folder is below `/`, point `XDG_CACHE_HOME` (or `TMPDIR`) to a folder whose path the namespace
maps. When `/` itself shows as another user's, every path passes through it, so no folder passes: the namespace has to
map the owner of `/` (the root user). A process of an earlier version takes its locks in the temporary folder, so it
does not wait for one of this version: stop the accepting runs of the old version before those of the new one. A call
that the other process already rewrote with the same value is up to date: the assertion passes without a write. The
lock files, journals and copies stay in the lock folder for the next run; delete the folder when no test runs to clean
it up.

A build that maps source paths (`ContinuousIntegrationBuild=true`, or a `PathMap`) records them as, for example,
`/_/tests/App.Tests/OrderTests.cs`. Accept mode looks for the rest of such a path under the folders above the test
binary, nearest first, which finds it with the default `bin/` layout and with `UseArtifactsOutput`. It rewrites the first
one it finds: a copy of the test file at that path in a nearer folder, such as one that the build puts next to the test
binary, is then rewritten instead of the source file.

### The literal accept mode writes

| Value | Written as |
|---|---|
| One line without `"` or `\` | A regular literal: `"Order(id=42)"`, and `""` for the empty string. |
| One line with `"` or `\` that neither starts nor ends with `"` | A single-line raw literal: `"""a "b" \c"""`. |
| Several lines, or one line that starts or ends with `"` | A multi-line raw literal, as below. |
| A value with a line that ends with white space (a white-space-only line too), a control character other than a tab, U+2028 or U+2029, a format character (such as a byte order mark or a zero-width or bidirectional control), a space other than U+0020 (such as a no-break or narrow no-break space, which looks like a space), a lone surrogate, or only line breaks | One regular literal with escapes, whatever the rows above say: `"a  \nb"`, `"x\u200By"`. It uses `\\`, `\"`, `\0`, `\a`, `\b`, `\f`, `\n`, `\r`, `\t` and `\v`, `\uXXXX` for the other characters, and `\UXXXXXXXX` for a format character outside the Basic Multilingual Plane (such as a tag character). |

The last row protects the value: editors remove trailing white space inside a raw literal, C# reads U+2028 and U+2029
there as line breaks, and an invisible character would hide part of the value from the reviewer.

A multi-line raw literal:

- The opening `"""` takes the argument's place (right after `(` when the call has no argument). The content lines and
  the closing `"""` are indented one step past the line of the method name: one tab when that line's indentation holds
  a tab, otherwise four spaces. A rewrite of a multi-line raw literal keeps the indentation of its closing `"""`, so a
  layout of your own stays.
- Empty lines are written empty, without indentation. A final line break is an empty last line.
- The delimiter has three quotes, or one more than the longest run of quotes in the value.
- The lines are separated by the line break of the call's line, so a file checked out with CRLF stays CRLF.

### What accept mode refuses

Accept mode refuses what it cannot do safely: it writes nothing and throws an `InvalidOperationException` that names
the file and what to do, when:

- **The argument is not a string literal or `null`:** an interpolated or concatenated string, a constant, or the
  parameter of a helper method that passes the expected text on. Write a regular, verbatim or raw literal, or leave the
  argument out.
- **The file is not the text the build compiled,** nor that text as accept mode rewrote it (edited after the build, or
  a build of an older text). Rebuild and run with `SNAPSHOT_ACCEPT=1` again. Without a usable compiled checksum (no
  portable PDB, SHA-1, or two PDBs that disagree) accept mode cannot tell, and refuses too, naming the reason.
- **The call is in a form accept mode cannot read,** such as the method called as a static method
  (`MatchesInlineSnapshotExtensions.MatchesInlineSnapshot(source, "...")`): write the expected value by hand.
- **The file does not read as C# throughout:** accept mode reads every line, also the text of an `#if` branch that
  this build leaves out, so an unclosed quote there is refused too, naming the line.
- **The call holds another value:** another test process of this build, such as the run of another target framework,
  or an earlier accepting run without a rebuild, wrote a different value into it. Content that differs per target
  framework or per data row cannot be one inline snapshot: give each value its own call, or use
  `MatchesSnapshot()`, which names a baseline per row and can take a name per framework. When an earlier accepting run
  wrote it, rebuild and run again.
- **Two calls on the line hold the same expected value:** put each call on its own line.
- **The recorded line cannot tell the call apart:** the file has a `#line` directive that renumbers its lines (the
  compiler records the renumbered line), or an interpolated string on the call's line holds `MatchesInlineSnapshot`
  (accept mode does not look into an interpolation hole). Move the call out of the interpolated string, or write the
  expected value by hand.
- **One call is reached with two different values in one test process:** a test with several data rows, a
  loop, or a helper shared by tests. An inline snapshot holds one value: give each value its own call, or use `MatchesSnapshot()`.
- **The source file is not found:** a path that starts with `/_/` was not found under the folders above the test
  binary. Accept mode needs a build of the sources on the machine that runs the tests.
- **The file is not a C# source file** (`.cs`), or it cannot be read as C# (for example an unterminated string literal
  or comment): rewrite the expected value by hand.

These are errors in the test, not failed comparisons, so they propagate as their own exception when the assertion is
awaited, as file problems do. A source file that is a symbolic link throws an `IOException` (a rewrite would turn the
link into a file), one that is not valid text in its encoding an `InvalidDataException`, and one that cannot be
replaced, such as a read-only file on Windows, an `IOException` or an `UnauthorizedAccessException`. Without accept mode none of
these checks runs: a call reached with two different values simply fails for the value that differs.

### Inline snapshot limitations

- **C# only.** Accept mode rewrites `.cs` files. Raw literals need C# 11 or later; .NET 10 projects default to C# 14.
- **A portable PDB with SHA-256 checksums.** Accept mode reads the compiled checksum of the source file from the PDBs of
  the assemblies loaded from the test assembly's folder: for each, the PDB file next to it whose ID the assembly
  records (a PDB file of another build is passed over), else the PDB embedded in it. That needs `DebugType` `portable`
  (the default) or `embedded`, and the default `ChecksumAlgorithm` (SHA-256). The test assembly's own PDB speaks for
  the files it compiled, and no other PDB stands in for it; the PDBs of the libraries it loaded speak for theirs (an
  inline snapshot in a shared helper library), when the test assembly has a portable PDB of its own. The test assembly
  is the process's entry assembly, as Microsoft.Testing.Platform runs a test project as its own application. Under a host
  whose entry assembly is another program, accept mode reads the PDB of that program first, and refuses when it has none;
  it works under VSTest's `testhost`. Without one (`DebugType` `none`, a Windows PDB, SHA-1, or
  a native or single-file test host without a portable PDB) it refuses to rewrite, naming the reason; matching values
  still pass. Two library PDBs that record different checksums for a file (two libraries that compile one linked file
  from different texts) are refused too; for a file of the test assembly, its own PDB decides.
- **No helper methods.** A method of your own that takes the expected text and passes it to `MatchesInlineSnapshot`
  compares, but accept mode cannot rewrite it: the argument at the call is a parameter, not a literal.
- **One value per call.** A row, loop iteration or target framework with a value of its own needs a call or a baseline
  file of its own. Accept mode refuses most such cases in the run, but when the target framework whose value matches
  the literal runs before the one with another value, that one writes its value and both pass; the next run without
  accept mode then fails for the first. A matching value leaves no record: a record could not tell the other target
  framework of this run from a later run, and would refuse the next accepting run after a change of the code under
  test.
- **A document block in the same file.** A document block and an inline snapshot in one C# file wait for each other,
  but once accept mode wrote the block, the file is neither the compiled text nor that text as accept mode rewrote it,
  so its inline snapshots are refused until the next build: build and run again.
- **Save before accepting.** Accept mode rewrites the test file on disk. Save the files open in your editor before an
  accepting run, and let the editor reload them afterwards: an editor that saves an older copy over the file undoes
  the rewrite, and a file edited after the build is refused until the next build. A save while accept mode writes the
  file is refused with an `IOException` rather than overwritten: accept mode reads the file again just before it
  replaces it, so only a save in that very instant is not seen.
- **One spelling per file.** On a file system that ignores case, two spellings of a source file's path share its lock
  but not its journal, so the second is refused until the next build: reach each file through one spelling.
- **A run stopped while writing.** A process stopped between rewriting a source file and recording the rewrite in its
  journal leaves the file rewritten but unknown to the journal, so the next accepting run refuses it: review the
  change, then rebuild.

Outside a test, `InlineSnapshotEvaluator.EvaluateAsync(actualContent, site, options)` in the core package does the same
(an overload with a `bool acceptMode` decides accept mode instead of the environment). An `InlineSnapshotSite` carries
the call: `MethodName`, `FilePath`, `LineNumber`, `MemberName`, `Expected` and `ExpectedExpression`, which
`MatchesInlineSnapshot` fills from its caller attributes. The content is passed after any scrubbers, and
`InlineSnapshotResult` (`Outcome`, `IsPass`, `Describe()`) gives the outcome and the failure text.

## Generated blocks in documents

Some documents hold a block that is generated from code or data: a table of supported versions in a README, the
environment variables a manual lists, a register rendered as Markdown. `MatchesDocumentBlock(documentPath,
beginMarker, endMarker)` compares such a block with the lines between two marker lines of the document, and accept
mode writes it there, so the document stays in step with its source and each change to it is reviewed like any other.

```csharp TUnit NUnit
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

The document carries the two marker lines, and the block between them:

```markdown
## Supported versions

<!-- Generated by a test: run the tests with SNAPSHOT_ACCEPT=1 to update. -->

| .NET | Supported |
| --- | --- |
| 11.0 | yes |
| 10.0 | yes |

<!-- End of the generated block. -->
```

- **Path.** A path that is not fully qualified resolves against the test project's directory, which the package's
  build targets record; a fully qualified path is used as it is. Without a recorded directory (the build targets are
  not imported, or the recorded directory no longer exists, as when the binaries run on another machine), such a path
  throws an `InvalidOperationException`; pass a fully qualified path there.
- **Markers.** A marker is a whole line of the document, compared ordinally (not trimmed). The begin marker must be
  on exactly one line; the block ends at the first end marker line after it, so several blocks can share one end
  marker. A marker must not be empty or hold a line break, and the two must differ.
- **Lines.** Each line of the string ends with `\n` or `\r\n`; the last line break is optional, and `""` is a block
  of no lines. Empty lines at the start and end of the block count. The document's line breaks are not compared, so a
  document checked out with CRLF matches a block built with LF. A line of the block that is a marker line, that ends
  with a carriage return no line feed follows, or that holds a lone surrogate (half of a UTF-16 pair, which no
  encoding can write) throws an `ArgumentException`: written into the document, it could not be read back as it was.
- **A Markdown table between the markers.** With HTML comment markers (`<!-- ... -->`, as above), GitHub renders a
  table that starts right after the begin marker and ends right before the end marker; the empty lines in the example
  are for the reader. With other marker lines, such as plain text or a `[//]: # (...)` comment, start and end the block
  with an empty line: without them GitHub renders the end marker as one more row of the table, and a `[//]: #` begin
  marker as text.
- **Mismatch.** The assertion fails with the document's path and the line of the first difference (`path:line`) and a
  line diff, `-` for the document's lines and `+` for the block's. Nothing is written next to the document.
- **Accept mode.** With `SNAPSHOT_ACCEPT=1` (and the same CI guard as for baselines), a block that differs is written
  between the markers and the assertion passes. The rest of the document keeps every byte, its encoding and its byte
  order mark; the block's lines get the line break of the begin marker's line. The write goes through a temporary
  file in the document's folder and replaces the file, and the document keeps who can read it as a rewritten source file
  does: its mode and access list (Linux, macOS) or access rules (Windows). A document that is saved while accept mode
  writes it is refused with an `IOException` rather than overwritten; only a save in the very instant of the replacement
  is not seen. A document that is itself a symbolic link is compared, but accept mode throws an `IOException` for it
  rather than turn the link into a file: pass the path of the file it leads to. Accepting evaluations of one document
  run one at a time, within a test process and across test processes (such as the `net10.0` and `net11.0` runs of one `dotnet test`), through a
  lock file in the user's lock folder (`SnapshotAssertions` in the user's cache folder on Linux and macOS, and in the
  local application data folder on Windows; see
  [inline snapshots](#writing-and-accepting-an-inline-snapshot) for the details),
  which inline snapshots in the same file share; an evaluation waits up to about 30 seconds while
  another process holds it, then throws an `IOException`, and it observes the test's cancellation token. The lock file
  stays for the next evaluation.
- **No block, no write.** A document that does not exist, that has no begin marker line, that has it on more than one
  line, or that has no end marker line after it fails the assertion, in accept mode too: add the marker lines first.
- **Encoding.** A document is read as UTF-8, or as UTF-16 or UTF-32 when it starts with that byte order mark. One that
  is not valid text in its encoding throws an `InvalidDataException`, because a rewrite would change bytes outside the
  block.

Outside a test, `DocumentBlockEvaluator.EvaluateAsync(actualBlock, documentPath, beginMarker, endMarker)` in the core
package does the same (an overload with a `bool acceptMode` decides accept mode instead of the environment), and
`DocumentBlockResult.Describe()` gives the failure text.

## Cookbook: common patterns

**Pin a public API surface (the headline use case):**

```csharp TUnit
using PublicApiGenerator;

[Test]
public async Task Public_api_surface_matches_baseline()
{
    var assembly = typeof(MyLib.Foo).Assembly;
    var actual = ApiGenerator.GeneratePublicApi(assembly);

    await Assert.That(actual).MatchesSnapshot();
}
```

**Pin a rendered-text artifact (e.g., audit log, generated SQL, formatted report):**

```csharp TUnit NUnit
[Test]
public async Task Order_audit_log_matches()
{
    var order = new Order { /* ... */ };
    var auditLog = AuditLogRenderer.Render(order);

    await Assert.That(auditLog).MatchesSnapshot();
}
```

**Multiple snapshots in one test:**

```csharp TUnit NUnit
[Test]
public async Task Order_lifecycle_states_match()
{
    var order = new Order { /* ... */ };
    await Assert.That(order.RenderState()).MatchesSnapshot("Order.created");

    order.Confirm();
    await Assert.That(order.RenderState()).MatchesSnapshot("Order.confirmed");

    order.Ship();
    await Assert.That(order.RenderState()).MatchesSnapshot("Order.shipped");
}
```

**Keep a short expected text in the test (inline snapshot):**

```csharp TUnit NUnit
[Test]
public async Task Status_line_of_a_shipped_order()
{
    await Assert.That(OrderSummary.For(order)).MatchesInlineSnapshot("Order(id=42 status=Shipped | items=3 total=19.90)");
}
```

Start with `MatchesInlineSnapshot()` and run once with `SNAPSHOT_ACCEPT=1` to write the literal; see
[Inline snapshots](#inline-snapshots).

**Cross-platform comparison (LF/CRLF differences not meaningful):** the default since 0.12.0. Line endings are not
compared unless a test sets `LineEndingMode = SnapshotLineEndingMode.Ordinal`; see
[`SnapshotLineEndingMode`](#snapshotlineendingmode).

**Custom comparison rules:**

```csharp
var options = SnapshotOptions.Default with
{
    TrailingWhitespace = SnapshotTrailingWhitespace.TrimTrailingPerLine,
    TrailingNewline = SnapshotTrailingNewline.Optional,
};

await Assert.That(actual).MatchesSnapshot(options);
```

**Use an explicit file path (e.g., shared snapshot across tests):**

```csharp
await Assert.That(actual).MatchesSnapshotFile("Snapshots/Shared/StatusTable.expected.txt");
```

**Data rows: a baseline per row:**

For a test with data rows (`[Arguments]` in TUnit, `[DataRow]` in MSTest, `[TestCase]` in NUnit, `[InlineData]` in xUnit.net, and every other source of rows), the default name ends with a hash of the values of the row (the first 8 hex characters of a SHA-256), so each row has a baseline file of its own. An explicit name (`.WithName(...)`) replaces the whole default name and gets no hash.

```csharp TUnit
[Test]
[Arguments("alpha", 200)]
[Arguments("beta", 404)]
public async Task Response_for_each_route_matches(string route, int statusCode)
{
    var rendered = RenderResponse(route, statusCode);
    await Assert.That(rendered).MatchesSnapshot();
}
```

Baselines committed under `Snapshots/` carry names of the form:

```text
{TestClassName}.{TestMethodName}.{ArgsHash8}.expected.txt
```

The two rows above have the files `Snapshots/Foo.Response_for_each_route_matches.A4253AC1.expected.txt` and
`Snapshots/Foo.Response_for_each_route_matches.51AFACAC.expected.txt`. A test without rows, or a row without values, has no
hash: `{TestClassName}.{TestMethodName}.expected.txt`.

What the hash is made of:

- **The values, in the order of the parameters.** Another value or another order is another hash, and the committed baseline
  then needs its new name. The names of the parameters and the types of the values are not part of it.
- **Numbers, dates and other `IFormattable` values** are formatted with `CultureInfo.InvariantCulture`, so a row has the same
  file name on every machine and in CI. A value of another type gives its own `ToString()`, and that of a record, a tuple or
  a `KeyValuePair` formats a number or a date it holds with the current culture. Such a row can get another file name on a
  machine with another culture: use `.WithName(...)`, or pass the row as a string. In xUnit.net, a string for a `decimal`
  parameter depends on the culture too: see the exceptions below.
- **Collections** (arrays and other enumerables) count element by element, and so do the collections in them, so two rows
  that differ only inside a collection have files of their own.
- **Rows with equal texts share one file.** The texts of the values are joined with `|` without escaping, so `null` and the
  string `"null"` are equal, as are `("a|b", "c")` and `("a", "b|c")`, and two values whose `ToString()` gives the same text.
  In NUnit, so are two rows with the same values and other `TypeArgs`, when each row has a value of its own types, as in
  `[TestCase(1, 2, TypeArgs = [typeof(int)])]` and `[TestCase(1, 2, TypeArgs = [typeof(long)])]`. Give such rows names of
  their own with `.WithName(...)`.
- **The arguments of the test class** (constructor arguments, as with `[Arguments]` on a TUnit class or `[TestFixture(...)]`
  in NUnit) have a hash of their own, before the name of the method:
  `{TestClassName}.{ClassArgsHash8}.{TestMethodName}`, and `.{ArgsHash8}` after it for a data row. Only value-like ones count:
  strings, booleans, characters, `Type` values, numbers and other `IFormattable` values, enums, `null`, and arrays or other
  collections that implement the non-generic `ICollection` (such as `List<T>`) of these. Any other argument, such as a
  `[ClassDataSource]` fixture, a lazy sequence or a `HashSet<T>` (it implements only the generic `ICollection<T>`), is skipped
  without being enumerated, as its `ToString()` is not a stable key. A collection that holds one such element, such as a
  dictionary with entries, is skipped as a whole. A class that is not generic and has no value-like argument keeps the name
  without a class hash. Before 0.9.0 class arguments were not hashed and class rows shared one file: accept those rows again.
- **The type arguments of a generic test class** are hashed with its arguments *(v0.13.0+)*, so `StoreTests<int>` and
  `StoreTests<string>` have files of their own, as in ``StoreTests`1.1A4C5B3F.Loads.expected.txt``.
- **The type arguments of a generic test method** are part of the hash when the row does not show them *(v0.13.0+)*: without
  arguments, with `TypeArgs` in NUnit for a type that no argument has, and with `[GenerateGenericTest]` on the test or its
  class in TUnit. TUnit gives the names of these types without their namespace, so two types with one name share a file: use
  `.WithName(...)` there.

The name of a row is the same in every test framework, with these exceptions:

- **An optional parameter that the row leaves out, and a `params` parameter.** TUnit and MSTest hash the values that the row
  itself has: the default value is not part of the hash, and the values of a `params` parameter count one by one. NUnit and
  xUnit.net hash the default value and the array.
- **A value of another type than its parameter.** NUnit and xUnit.net convert some values first and hash the result, where
  TUnit hashes the value of the row:
  - A string for a `DateTime`, a `DateTimeOffset` or a `Guid` counts as the date or the `Guid` in both, and one for a
    `DateOnly`, a `TimeSpan` or a `Uri` as that value in NUnit.
  - In xUnit.net, `5` for a `DayOfWeek` counts as `Friday`, and `0.1f` for a `double` as `0.10000000149011612`. It reads a
    string for a `decimal` with the culture of the machine: with a Dutch or German culture `"1.50"` is 150, and the file has
    another name there.
  - `1.50` for a `decimal` counts as `1.5`, but in TUnit with source generation as `1.50`.

  Write a value of the parameter's type (`DayOfWeek.Friday`, `0.1`), a number without zeros at its end for a `decimal`
  (`1.5`), or use `.WithName(...)`.
- **A generic test method whose type arguments are part of the hash** has another file name in TUnit than in NUnit.

Your own code gets the same names from the core:
`SnapshotFileResolver.ResolveByTest(snapshotsDirectory, testClassName, testClassArguments, testMethodName, testMethodArguments)`,
or the overload without the arguments of the class.

**Reach for the curated `Scrubbers.Common` chain when the default three patterns are not enough:**

`Scrubbers.Default` covers `Guid` + `Iso8601Timestamp` + `UnixEpochMillis`. v0.4.0 adds `Scrubbers.Common`, a curated chain over five patterns: the three from `Default` plus `GuidN` (32-character `Guid.ToString("N")` format) and `ElapsedMs` (`42ms`, `42.5 ms`, etc.). Ordering is fixed at most-specific-first to avoid double-scrubbing.

```csharp
await Assert.That(actual)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Common);
```

Each new scrubber in `Common` (`GuidN`, `ElapsedMs`) is also exposed as a standalone property; use the standalone form when you want one new pattern without the rest.

**Combine `Scrubbers.Common` with project-specific scrubbers:**

The curated chain composes with custom scrubbers via `Scrubbers.Combine`. Place `Scrubbers.Common` first so domain scrubbers see already-normalized standard tokens; reverse the order if a domain scrubber must run before a standard pattern matches.

```csharp
private static readonly SnapshotScrubber FixturesScrubber = Scrubbers.Combine(
    Scrubbers.Common,
    new OtelTraceIdScrubber(),
    new NumericTokenScrubber("OrderId"));

await Assert.That(httpLog)
    .MatchesSnapshot()
    .WithScrubber(FixturesScrubber);
```

The composed bundle shares a single `SnapshotScrubberState`, so recurring values keep stable tokens across the whole pipeline regardless of which scrubber matched them first.

**Smart-diff suggestions in failure messages (v0.4.0):**

When `MatchesSnapshot()` or `MatchesInlineSnapshot(...)` does not match, the failure message looks for known volatile patterns in what differs and recommends the built-in scrubbers for them. No configuration is required; the suggestions appear between the diff and the accept-flow guidance. Only values that differ count *(v0.12.0+)*. A pattern brings a suggestion when the actual text has a value of it that the expected text does not have, or, when both texts have as many values of it, when one is in the place of another on the lines that differ, such as after the times of `load: 5 ms` and `save: 7 ms` changed places. It brings none when both texts have the same values in the same order, as when only the text around a GUID changed, when lines only moved, or when the actual text has no new value but more or fewer of them. Next to a new value, one that the other text has somewhere else is not in the number:

```text
Snapshot did not match the baseline.
  Expected: /tmp/x.expected.txt
  Actual:   /tmp/x.actual.txt

- "Created 2026-05-07T13:45:30Z with id a1b2c3d4-..."
+ "Created 2026-05-07T13:48:11Z with id f9e8d7c6-..."

Suggestions: 4 values that differ match known volatile patterns.
  - 2 matches for GUID. Consider .WithScrubber(Scrubbers.Guid)
  - 2 matches for ISO 8601 timestamp. Consider .WithScrubber(Scrubbers.Iso8601Timestamp)
  Or use the curated chain: .WithScrubber(Scrubbers.Common)

To accept the change, copy the actual file over the expected file
(for an .expected.txt file in the build output's Snapshots/ folder, over the one at the matching path in the project's Snapshots/ folder),
or set SNAPSHOT_ACCEPT=1 (in a non-CI shell) to accept automatically.
```

Wider diffs that match many patterns get a top-3-by-hit-count list plus a `... and N more pattern type(s) (N hits). Consider .WithScrubber(Scrubbers.Common)` rollup line, so the failure message stays scannable. Consumer-implemented custom scrubbers (subclasses of `SnapshotScrubber`) are not auto-detected by the suggestion engine; only the package's built-in patterns surface as recommendations.

**Render a typed object via `SnapshotRenderer<T>` (v0.4.0):**

For values that are not already strings, project them via a renderer. Two overloads cover the common shapes:

```csharp
using SnapshotAssertions.Render;

// Inline projection via a delegate. Good for one-off canonicalization.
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

The renderer is invoked once per evaluation; its output is fed through any chained scrubbers and then through the standard snapshot pipeline. If the renderer throws, in TUnit the failure message includes the thrown exception name and message (line breaks in the message are shown as `\r` and `\n`); in the other frameworks the test ends with that exception. If the renderer returns `null`, the assertion fails.

**Compose sibling family packages via the delegate overload (v0.4.0):**

A sibling family package (e.g. `LogAssertions.TUnit`) can publish snapshot renderers for its own types as static helper methods, without taking a reference on `SnapshotAssertions` or `SnapshotAssertions.TUnit`. Consumers compose at the test call site:

```csharp no-compile
// Inside LogAssertions.TUnit (no SnapshotAssertions reference required):
namespace LogAssertions.SnapshotRenderers;

public static class LogRecordRenderer
{
    public static string Render(LogRecord record) =>
        $"[{record.LogLevel}] {record.Category}: {record.MessageTemplate}";
}
```

```csharp no-compile
// Consumer test code (depends on both packages independently):
using LogAssertions.SnapshotRenderers;
using SnapshotAssertions;
using SnapshotAssertions.TUnit;

await Assert.That(logRecord)
    .MatchesSnapshot(LogRecordRenderer.Render)
    .WithScrubber(Scrubbers.Common);
```

This pattern keeps the family packages decoupled: each ships independently, with its own release cadence; renderers compose at the consumer's call site without requiring a bridge package or a transitive dependency. Sibling packages that want a configurable / stateful renderer can subclass `SnapshotRenderer<T>` instead; that path adds a reference on the framework-agnostic `SnapshotAssertions` core (no TUnit dep).

**Common renderer subclass shapes:**

Four renderer shapes cover the most-common projection targets. Each subclasses `SnapshotRenderer<T>` and exposes a static `Instance` field so callers re-use a single allocation across tests.

*Pattern 1: protobuf message via canonical JSON.* `Google.Protobuf.JsonFormatter` produces a deterministic field ordering across runs; reuse a static `Settings` instance to avoid per-call allocation. Requires the `Google.Protobuf` package.

```csharp no-compile
using SnapshotAssertions.Render;

internal sealed class ProtobufJsonRenderer<T> : SnapshotRenderer<T>
    where T : IMessage
{
    public static readonly ProtobufJsonRenderer<T> Instance = new();

    private static readonly JsonFormatter Formatter =
        new(JsonFormatter.Settings.Default.WithIndentation("  "));

    public override string Render(T value) => Formatter.Format(value);
}
```

*Pattern 2: `XDocument` canonical XML.* `SaveOptions.None` preserves whitespace as authored; switch to `SaveOptions.DisableFormatting` if the snapshot should be insensitive to inter-element whitespace.

```csharp
using SnapshotAssertions.Render;
using System.Xml.Linq;

internal sealed class XDocumentRenderer : SnapshotRenderer<XDocument>
{
    public static readonly XDocumentRenderer Instance = new();

    public override string Render(XDocument doc) => doc.ToString(SaveOptions.None);
}
```

*Pattern 3: domain value object, field by field.* Lay out the fields in a fixed order so the snapshot diff localizes per-field changes. Use `CultureInfo.InvariantCulture` for any `IFormattable` value to keep the baseline stable across developer machines and CI.

```csharp
using SnapshotAssertions.Render;
using System.Globalization;

internal sealed class OrderRenderer : SnapshotRenderer<Order>
{
    public static readonly OrderRenderer Instance = new();

    public override string Render(Order o) =>
        $"Id: {o.Id}\n" +
        $"Status: {o.Status}\n" +
        $"Total: {o.Total.ToString("F2", CultureInfo.InvariantCulture)}\n" +
        $"Items: [{string.Join(", ", o.Items.Select(i => i.Sku))}]";
}
```

*Pattern 4: domain timeline, one line per event.* For ordered collections, render one canonical line per element. The same shape works for log records, audit-trail rows, state-machine transitions, message envelopes.

```csharp
using SnapshotAssertions.Render;
using System.Globalization;

internal sealed class TimelineRenderer : SnapshotRenderer<IReadOnlyList<TimelineEvent>>
{
    public static readonly TimelineRenderer Instance = new();

    public override string Render(IReadOnlyList<TimelineEvent> events) =>
        string.Join("\n", events.Select(e =>
            $"{e.Timestamp.ToString("o", CultureInfo.InvariantCulture)} [{e.Kind}] {e.Message}"));
}
```

All four patterns work with both the renderer-typed overload (`MatchesSnapshot(OrderRenderer.Instance)`) and the inline factory (`MatchesSnapshot(Renderer.For<Order>(o => ...))`). Use the subclass form for project-wide renderers; the inline factory for one-off canonicalizations.

**Custom-scrubber cookbook (v0.4.0): subclass `SnapshotScrubber` for domain-specific volatile patterns:**

The two new built-in scrubbers (`GuidN`, `ElapsedMs`) cover universally-common patterns. Domain-specific patterns (OpenTelemetry trace IDs, gRPC `RpcException` details, environment-specific paths, monotonic counters with project-specific prefixes) are not shipped as built-ins; consumers implement them by subclassing the already-public `SnapshotScrubber` base class (shipped in v0.2.0). The cookbook below provides four worked examples covering the common subclass shapes.

*Example 1: `OtelTraceIdScrubber`* (context-anchored partial-match replacement). W3C Trace Context payloads are bare lowercase hex with no structural feature distinguishing them from other 32-char hex (canonical GUIDs in N-format, SHA-256 prefixes, etc.). Anchor on the explicit context emitters use in structured logs (`trace_id=`, `traceId=`, `traceparent=00-`), and scrub only the captured hex group; the context prefix is preserved literally in the output.

```csharp
using System.Globalization;
using System.Text.RegularExpressions;

internal sealed partial class OtelTraceIdScrubber : SnapshotScrubber
{
    private static readonly Regex Pattern = OtelTraceIdRegex();

    public override string Apply(string input, SnapshotScrubberState state)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(state);
        return Pattern.Replace(input, m =>
        {
            var key = m.Groups[1].Value.ToLowerInvariant();
            var idx = state.GetOrAssignIndex("trace", key);
            var prefix = m.Value[..(m.Groups[1].Index - m.Index)];
            return prefix + string.Create(CultureInfo.InvariantCulture, $"<trace:{idx}>");
        });
    }

    [GeneratedRegex(
        @"\b(?:trace[_-]?id\s*[:=]\s*|traceparent=00-)([0-9a-f]{32})\b",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex OtelTraceIdRegex();
}
```

*Example 2: `EphemeralPathScrubber`* (cross-OS pattern matching). Match Windows temp paths (`C:\Users\<user>\AppData\Local\Temp\...`), POSIX `/tmp/...` and `/var/tmp/...`, macOS `/var/folders/...`. Same indexed-token shape as the built-ins.

```csharp
using System.Globalization;
using System.Text.RegularExpressions;

internal sealed partial class EphemeralPathScrubber : SnapshotScrubber
{
    private static readonly Regex Pattern = EphemeralPathRegex();

    public override string Apply(string input, SnapshotScrubberState state)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(state);
        return Pattern.Replace(input, m =>
        {
            var idx = state.GetOrAssignIndex("temp-path", m.Value);
            return string.Create(CultureInfo.InvariantCulture, $"<temp-path:{idx}>");
        });
    }

    [GeneratedRegex(
        @"(?:[A-Za-z]:\\Users\\[^\\]+\\AppData\\Local\\Temp\\[^\s""']+|/tmp/[^\s""']+|/var/tmp/[^\s""']+|/var/folders/[^\s""']+)",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex EphemeralPathRegex();
}
```

*Example 3: `PortScrubber`* (simplest indexed-token reference). A 2-to-5-digit number preceded by `:`. The trailing `\b` prevents matching the prefix of a longer numeric token.

```csharp
using System.Globalization;
using System.Text.RegularExpressions;

internal sealed partial class PortScrubber : SnapshotScrubber
{
    private static readonly Regex Pattern = PortRegex();

    public override string Apply(string input, SnapshotScrubberState state)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(state);
        return Pattern.Replace(input, m =>
        {
            var idx = state.GetOrAssignIndex("port", m.Value);
            return string.Create(CultureInfo.InvariantCulture, $"<port:{idx}>");
        });
    }

    [GeneratedRegex(@":\d{2,5}\b", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex PortRegex();
}
```

*Example 4 (parameterized variant): `NumericTokenScrubber`* (constructor-captured prefix, dynamic kind name). Useful for monotonic counters like `CycleId=42`, `SampleId=7`, `OrderId=1001`. The prefix is captured in a constructor field so multiple instances with different prefixes do not share an index space.

```csharp
using System.Globalization;
using System.Text.RegularExpressions;

internal sealed class NumericTokenScrubber : SnapshotScrubber
{
    private readonly Regex _pattern;
    private readonly string _kind;

    public NumericTokenScrubber(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        var escaped = Regex.Escape(prefix);
        _pattern = new Regex(
            $@"\b{escaped}[=:\s]+(\d+)\b",
            RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
        _kind = prefix.ToLowerInvariant();
    }

    public override string Apply(string input, SnapshotScrubberState state)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(state);
        return _pattern.Replace(input, m =>
        {
            var idx = state.GetOrAssignIndex(_kind, m.Groups[1].Value);
            var prefix = m.Value[..(m.Groups[1].Index - m.Index)];
            return prefix + string.Create(CultureInfo.InvariantCulture, $"<{_kind}:{idx}>");
        });
    }
}
```

Two `NumericTokenScrubber` instances with prefixes that differ only in case (e.g. `"CycleId"` and `"cycleid"`) share kind name and therefore share index space because of the `ToLowerInvariant()` normalization; that matches the `Guid` / `GuidN` shared-index pattern in the built-ins. To get distinct index spaces, vary the prefix substantively (different word, not different casing).

Common subclass mechanics across all four examples: use `state.GetOrAssignIndex(kind, value)` for indexed-token state; apply `RegexOptions.NonBacktracking | RegexOptions.CultureInvariant`; word-boundary anchor with `\b` since lookarounds are not available in `NonBacktracking`; produce token strings as `<kind:N>`. To share an index space with a built-in scrubber (e.g. give your custom variant the same `"guid"` kind name as `Scrubbers.Guid`), reuse the kind name verbatim.

### Snapshotting serialized/binary formats via a canonical renderer

A serialized payload (protobuf, XML, MessagePack, or any binary wire format) is not a string, and snapshotting its raw bytes would only ever produce an opaque byte-diff. The package stays string-centric on purpose; it ships no `byte[]` / `.bin` snapshot support, because a byte-diff is exactly the failure mode the renderer-to-text path removes. Instead, decode the payload and render the **decoded wire bytes** canonically through the existing [renderer pattern](#cookbook-common-patterns), one field per line.

The distinction that matters: render the wire bytes, not the logical `ToString()` or a JSON re-encoding. Two different encodings of the same logical object can share one `ToString()` / JSON projection, so a snapshot over that projection is a content test (it pins what the object means), not a wire test (it pins what went on the wire). When the point of the test is the serialized form, project the fields as they were decoded from the bytes.

```csharp
using SnapshotAssertions.Render;
using System.Security.Cryptography;

// Generic shape: decode the wire bytes, then render one field per line in a fixed order.
// 'Envelope' here stands in for a protobuf message, an XDocument, a MessagePack map, etc.
internal sealed class WireEnvelopeRenderer : SnapshotRenderer<Envelope>
{
    public static readonly WireEnvelopeRenderer Instance = new();

    public override string Render(Envelope e) =>
        $"type: {e.TypeName}\n" +
        $"id: {e.Id}\n" +
        $"flags: {e.Flags:X}\n" +
        $"payload-len: {e.Payload.Length}\n" +
        $"payload-sha256: {Convert.ToHexString(SHA256.HashData(e.Payload))}";
}

// Decode the bytes first, then snapshot the canonical text projection.
var envelope = Envelope.Parser.ParseFrom(wireBytes);

await Assert.That(envelope)
    .MatchesSnapshot(WireEnvelopeRenderer.Instance)
    .WithScrubber(Scrubbers.IndexedPattern(CorrelationIdPattern, "corr"));
```

The recipe is format-agnostic: the only per-format work is the decode step (`Parser.ParseFrom`, `XDocument.Parse`, `MessagePackSerializer.Deserialize`, ...) and the field layout. Opaque blobs inside the payload (nested bytes, hashes) render as a fixed-length digest line so a single-byte change still localizes to one line of the diff rather than smearing across a base64 wall. Volatile fields (correlation IDs, timestamps) scrub through the same `WithScrubber(...)` chain as any other snapshot, and `Scrubbers.IndexedPattern` keeps recurring wire IDs correlated across the rendered fields.

## Comparison with Verify

| Capability | `SnapshotAssertions` | Verify |
|---|---|---|
| Text snapshot (string -> file) | ✅ | ✅ |
| Inline snapshots (expected text in the test source) | ✅ | ✅ |
| Object-graph snapshot (any object -> file) | ❌ | ✅ |
| Automatic scrubbing of dynamic content (Guids, dates, IPs) | ⚠️ partial: opt-in via `WithScrubber()` for GUIDs / ISO 8601 / Unix-epoch-millis / custom regex; no IPs or auto-detection | ✅ |
| IDE-integrated diff display | ❌ (relies on file paths in failure message) | ✅ |
| `Microsoft.CodeCoverage` Linux compatibility | ✅ | ❌ ([TUnit#4149](https://github.com/thomhurst/TUnit/discussions/4149)) |
| AOT-compatible | ✅ | ⚠️ (some scenarios) |
| Assertions for TUnit, MSTest, NUnit and xUnit.net v3 | ✅ | ✅ (a package per framework) |
| Coexists in the same project | ✅ | ✅ |

**When to use which:** if you only need text-snapshot assertions and run coverage on Linux,
prefer this package. The opt-in scrubbers (GUIDs, ISO 8601 timestamps, Unix-epoch-millis,
custom regex) cover the common volatile-value cases via `WithScrubber()`: see [Scrubbers](#scrubbers-volatile-value-handling).
If you need object-graph diffing or IDE-integrated diff display, use Verify (and accept the
Linux coverage workaround). For auto-detection of arbitrary dynamic content (e.g. IP addresses,
hostnames, paths) without writing a regex, Verify is also the better fit. The two libraries
do not depend on each other and can coexist in the same project.

### Migrating from Verify.TUnit

Common Verify.TUnit calls and their `SnapshotAssertions.TUnit` equivalents:

| Verify.TUnit | SnapshotAssertions.TUnit |
| --- | --- |
| `await Verifier.Verify(actual)` | `await Assert.That(actual).MatchesSnapshot()` |
| `Verifier.UseDirectory("Snapshots")` | Default - `SnapshotAssertions.TUnit` writes to `Snapshots/` beside the test binary output (`AppContext.BaseDirectory`) automatically; no setup needed (accept-mode resolves back to the source tree). Use `MatchesSnapshotFile("custom/path.expected.txt")` per-call to override the default. |
| `Verifier.AddScrubber(s => ...)` | `await Assert.That(actual).MatchesSnapshot().WithScrubber(Scrubbers.Pattern(regex, "TOKEN"))` |
| Auto-accept via `.received` rename | `SNAPSHOT_ACCEPT=1 dotnet test` (local; refused while `CI` or `TF_BUILD` is `1`, `true` or `yes`, unless `SNAPSHOT_ACCEPT_IN_CI` is one of those values too) |

`Verifier.Verify(actual).IgnoreMember("Id")` has no one-to-one equivalent because Verify ignores members at the object-graph level (pre-serialization) while `SnapshotAssertions` scrubbers run against the rendered string (post-serialization). Two practical replacements:

1. Project the value through a custom `SnapshotRenderer<T>` that omits the field:

```csharp
using SnapshotAssertions.Render;
using System.Globalization;

internal sealed class OrderRendererWithoutId : SnapshotRenderer<Order>
{
    public static readonly OrderRendererWithoutId Instance = new();

    public override string Render(Order o) =>
        $"Status: {o.Status}\nTotal: {o.Total.ToString("F2", CultureInfo.InvariantCulture)}";
}
```

2. Pre-serialize the value, then scrub the serialized form with a regex pattern matching the field's rendered shape:

```csharp
using System.Text.Json;

var json = JsonSerializer.Serialize(order, MyJsonContext.Default.Order);

await Assert.That(json)
    .MatchesSnapshot()
    .WithScrubber(Scrubbers.Pattern(@"""Id"":\s*\d+", @"""Id"": <scrubbed>"));
```

The serialization step is explicit because `MatchesSnapshot()` operates on strings; the regex assumes the JSON-serialized shape of the field. For a one-chain variant, pass the serializer as an inline renderer:

```csharp
using System.Text.Json;

await Assert.That(order)
    .MatchesSnapshot(o => JsonSerializer.Serialize(o, MyJsonContext.Default.Order))
    .WithScrubber(Scrubbers.Pattern(@"""Id"":\s*\d+", @"""Id"": <scrubbed>"));
```

Pattern (1) is cleaner when several tests need the same omission; pattern (2) is the one-liner for ad-hoc cases.

Key differences beyond the call-site mapping:

- Composition first. Scrubbers and renderers compose via `Scrubbers.Combine` and `.WithScrubber(...)` chains rather than registry mutation. No global state.
- Baselines live beside the test binary output (`AppContext.BaseDirectory`) by default; no `UseDirectory` setup unless you want to override.
- AOT-clean by design. There is no reflection-based default renderer. Custom types require an explicit `SnapshotRenderer<T>` or a `Renderer.For<T>(Func<T, string>)` inline factory.

For Verify features not listed here, open a [Discussion](https://github.com/JohnVerheij/SnapshotAssertions.TUnit/discussions) with a concrete use case and either a mapping will be added or the gap will be documented.

## Troubleshooting

### `MatchesSnapshot()` throws an `InvalidOperationException` that no test is running

The default name is that of the running test, which the test framework gives. There is none in the setup of a class or an
assembly, or in code that runs outside a test.

TUnit is different: a hook of a class, an assembly or the session, such as `[Before(Class)]`, mostly runs as a part of one of
the tests. `MatchesSnapshot()` without a name then takes the name of that test, which can be another one in the next run.
Always pass a name in such a hook.

**Fix:** pass an explicit name or path:

```csharp
await Assert.That(actual).MatchesSnapshot("MyExplicitName");
// or:
await Assert.That(actual).MatchesSnapshotFile("/some/path.expected.txt");
```

### Snapshots aren't found when the test runs

Symptom: every test reports "Snapshot baseline does not exist" with an `.actual.txt` file
written next to where the expected file would be.

**Most likely cause:** the baselines are not copied to the test binary's output directory. The package's build
targets copy `Snapshots/**/*.expected.txt` automatically, so check that the files sit under the project's
`Snapshots/` folder and that `SnapshotAssertionsAutoIncludeSnapshots` is not set to `false`; if it is, add the
`<None Include>` from [Project setup](#project-setup-csproj-wiring). A package that arrives through another project
or package is wired too, because the targets ship under `buildTransitive/`, unless the intermediate reference sets
`PrivateAssets="all"` or excludes the build assets.

### Tests pass on Windows but fail on Linux (CRLF mismatch under `Ordinal`)

This happens only in a test that compares line endings (`LineEndingMode = SnapshotLineEndingMode.Ordinal`); by default
they are not compared. Before 0.12.0 `Ordinal` was the default.

Symptom: the snapshot fails with a `did not match` message, but the diff shows no `+`/`-` lines, because the line view does not show line endings. The failure message ends with a hint naming each side's detected endings (for example `expected: CRLF, actual: LF`).

**Cause:** the baseline was checked out or saved with CRLF line endings (a Windows default), but the test produces LF,
or the other way round.

**Fix one (recommended):** when the line endings are not the contract, leave `LineEndingMode` at its default
(`NormalizeToLF`): remove the `Ordinal` setting from the options.

**Fix two:** when the line endings are the contract and the producer always emits LF, add
`*.expected.txt text eol=lf` to `.gitattributes` so committed and checked-out baselines are always LF. Git does not
convert baselines that are already committed or checked out, so convert them once:

```bash
git add .gitattributes
git add --renormalize -- '*.expected.txt'
git commit -m "Store snapshot baselines with LF line endings"
git ls-files -z -- '*.expected.txt' | xargs -0 rm --
git checkout -- '*.expected.txt'
```

`--renormalize` also stages uncommitted edits to those baselines, so commit any that belong elsewhere first.
The last two commands rewrite the checked-out baselines with LF; the next build copies them to the output directory.
A producer that emits the platform's newline would then fail on Windows instead, so use fix one there.
Git converts line endings byte by byte, so convert a UTF-16 or UTF-32 baseline to UTF-8 before running these commands.

`SnapshotOptions.NormalizedLineEndings` also works here when the final newline does not matter either: it is the
default (`NormalizeToLF`) with the final newline ignored, and every line break still counts (see
[Comparison options](#comparison-options)).

### Bootstrapping baselines for a fresh test

The first run of a new `MatchesSnapshot()` test fails with "no baseline" because there's no
committed `.expected.txt` yet. Two ways to bootstrap:

1. Run once. The failure writes `.actual.txt` in the output's `Snapshots/` folder. Copy it to your source
   `Snapshots/` folder, with `.expected.txt` in place of `.actual.txt` in the name, and commit it.
2. Run with `SNAPSHOT_ACCEPT=1 dotnet test` (locally, never in CI). The baseline is written into the
   project's `Snapshots/` folder, normally your source folder, also when the output directory is outside the
   project (see [Accept-changes workflow](#accept-changes-workflow)); commit it.

### CI accidentally accepts a snapshot

This shouldn't happen: accept-mode is refused while `CI` or `TF_BUILD` is `1`, `true` or `yes`, regardless of
`SNAPSHOT_ACCEPT`, unless `SNAPSHOT_ACCEPT_IN_CI` is truthy. If you observe it happening anyway, check:

- Did your CI runner set `CI=true` (or `CI=1` / `CI=yes`) or, on Azure Pipelines, `TF_BUILD=True`? Verify with a
  `printenv CI TF_BUILD` step. Before v0.9.0 only `CI` was read, so Azure Pipelines was not covered.
- Is `SNAPSHOT_ACCEPT_IN_CI` set in the pipeline or a variable group? It lifts the guard on purpose.
- Are you running an older version of the package? `SnapshotAcceptMode.IsActive(string?, string?, string?, string?)`
  with explicit values (`SNAPSHOT_ACCEPT`, `CI`, `TF_BUILD`, `SNAPSHOT_ACCEPT_IN_CI`) is the deterministic test
  surface; the no-arg overload reads the live environment.

### An inline snapshot fails after it was accepted

Symptom: accept mode wrote the value into the call, and a run with `--no-build` still fails, with `The source file
changed after the build ... Build, and run the test again.`

**Cause:** the expected value of an inline snapshot is a string literal, so it is compiled into the test assembly. The
run without a build still has the old one. For a baseline file, accept mode writes the copy in the test output directory
as well ([Accept-changes workflow](#accept-changes-workflow) says when it does not).

**Fix:** build, and run the test again. The message is also there when you edited the file after the build.

### Accept mode refuses to rewrite an inline snapshot

Symptom: an accepting run throws `InvalidOperationException: Accept mode cannot rewrite the inline snapshot at
<file>:<line>: the source file is not the text this build compiled ...`.

**Cause:** the test binary was built from another version of the file: you (or an editor that saved an older copy over a
rewrite) changed it after the build, or the build is older than the file. The line and the argument text the compiler
recorded belong to the compiled text, so accept mode rewrites only that text.

**Fix:** save the open files, rebuild, and run with `SNAPSHOT_ACCEPT=1` again. `dotnet test` without `--no-build`
rebuilds first.

When the message says instead that the call holds another value, written by another test process, the two target
frameworks (or the data rows that run in both) produced different values for one call; when it says the call
is in a form accept mode cannot read, write the value by hand. See [What accept mode refuses](#what-accept-mode-refuses).

## Design notes

- **`MatchesSnapshot()` is post-mortem, not interactive.** It compares actual against the committed baseline and passes or throws; it never prompts or opens a diff window. The IDE provides the interactive diff from the `.expected.txt` / `.actual.txt` files the assertion writes, so the same code path runs identically locally and in CI.
- **The CI guard is on by default and has one explicit opt-out.** Accept-mode is disabled whenever `CI` or `TF_BUILD` is truthy, regardless of `SNAPSHOT_ACCEPT`. Only `SNAPSHOT_ACCEPT_IN_CI=1`, set deliberately for a pipeline step that regenerates baselines, lifts it. An accidental override would mean silent baseline drift in committed history, which is exactly what the guard prevents.
- **Default names use the simple class name** (`{TestClassName}.{TestMethodName}`), not the full namespace, to keep file names short and avoid path-length surprises. Pass an explicit name to disambiguate two same-named test classes. A generic test class adds a hash of its type arguments, so `Foo<int>` and `Foo<string>` have baselines of their own.
- **Target frameworks share baselines.** A test project that targets `net10.0` and `net11.0` runs each test once per framework with the same default name, so both runs read one baseline and write their `.actual.txt` into their own output folder. Accept mode, run for both at once by `dotnet test`, writes the same project file from both processes. That is safe when both frameworks produce the same content (each write is atomic and the content is the same). When the content depends on the framework, the last writer wins and the other framework fails on the next run, so give each framework a name of its own with `.WithName(...)`, one that includes the target framework.
- **No `[CallerFilePath]`-based paths for baseline files.** In TUnit it doesn't propagate through the generated assertion methods (the values point at the generated extension, not your call site), so in every framework baseline paths resolve from the binary directory, where the package's build targets copy the baselines.
- **Inline snapshots use caller information in a hand-written extension.** For TUnit, `MatchesInlineSnapshot` is written by hand rather than generated from `[AssertionExtension]`, so its `[CallerFilePath]`, `[CallerLineNumber]`, `[CallerMemberName]` and `[CallerArgumentExpression]` parameters receive the test's call site. Accept mode finds the literal from them with a small C# scanner (comments, string and character literals, names and brackets), not with the Roslyn compiler, so the package needs no other library for it, and stays trimmable and AOT-compatible.
- **Line endings are not compared by default.** The same output differs in line endings per operating system when it is built with `Environment.NewLine`, and the same baseline differs per checkout when Git converts line endings (`core.autocrlf`). Comparing them made a test fail on one machine and pass on another for a difference that is rarely the point of the test. Trailing whitespace and the final newline are still compared, and `LineEndingMode = Ordinal` compares line endings where they are the contract.

## Stability intent (pre-1.0)

The 0.x series may include breaking changes on minor-version bumps. Concretely:

- The **public types and members** documented above (`SnapshotAssertion`, `SnapshotCheck<T>`, `InlineSnapshotCheck`,
  `DocumentBlockCheck`, the `MatchesSnapshot*` extensions, `SnapshotOptions` and the four enum types,
  `SnapshotComparer`, `SnapshotEvaluator`, `SnapshotFileResolver`, `SnapshotAcceptMode`,
  `LineDiffRenderer`, `SnapshotResult`, `SnapshotMatchOutcome`, `SnapshotPaths`,
  `SnapshotException`, `DocumentBlockAssertion`, `MatchesDocumentBlock`, `DocumentBlockEvaluator`,
  `DocumentBlockResult`, `DocumentBlockOutcome`, `InlineSnapshotAssertion`, `MatchesInlineSnapshot`,
  `InlineSnapshotEvaluator`, `InlineSnapshotSite`, `InlineSnapshotResult`) are **intended-stable**. A rename or removal
  would require a major version bump even pre-1.0.
- The **exact text format of the line-based diff** rendered by `LineDiffRenderer` is **not
  stable**. The format may gain extra detail or change in any release. Pin the *outcome* of
  a `MatchesSnapshot()`, `MatchesDocumentBlock()` or `MatchesInlineSnapshot()` assertion (pass / fail), not the exact
  failure message text.

`PackageValidationBaselineVersion` tracks the previous shipped version; once pinned, any breaking change to the listed surface fails the package-validation build.

## Limitations and future work

### Confirmed roadmap

- **Demand-driven**: JSON-aware snapshot comparison (`MatchesJsonSnapshot()`) with property-order / array-order / ignored-properties options. Originally targeted for 0.3.0; deferred to keep the `JsonSnapshotOptions` shape from being designed against a speculative spec. The bundled `Scrubbers` plus sorted-key serialization handles the typical JSON-snapshot case today. Open a GitHub issue with a concrete example if the current path falls short.
- **Demand-driven**: Verify interop helpers (`ToVerifyString()` adapters), shipped only on request via a GitHub issue with a concrete use case; coexistence is supported today without them.

Out of scope (intentionally: use Verify instead):

- Object-graph diffing
- Image / binary diffing
- IDE plugins
- Cross-process snapshot comparison

## Family compatibility

The nine assertion-family packages: `LogAssertions.TUnit`, `TimeAssertions.TUnit`, `SnapshotAssertions.TUnit`, `MathAssertions.TUnit`, `JsonAssertions.TUnit`, `SseAssertions.TUnit`, `GrpcAssertions.TUnit`, `TracingAssertions.TUnit`, and `MetricsAssertions.TUnit`: release independently and target the same .NET TFM at any moment (every .NET version in Microsoft support, today `net10.0` and `net11.0`; see the [TFM policy in CONVENTIONS.md](CONVENTIONS.md#tfm-policy)). **Mix versions freely.** Each package ships under SemVer with `EnablePackageValidation` strict-mode ApiCompat against its previous baseline, so binary breaks within a version line are caught at pack time.

For per-package release notes:
- [LogAssertions.TUnit CHANGELOG](https://github.com/JohnVerheij/LogAssertions.TUnit/blob/main/CHANGELOG.md)
- [TimeAssertions.TUnit CHANGELOG](https://github.com/JohnVerheij/TimeAssertions.TUnit/blob/main/CHANGELOG.md)
- [SnapshotAssertions.TUnit CHANGELOG](https://github.com/JohnVerheij/SnapshotAssertions.TUnit/blob/main/CHANGELOG.md)
- [MathAssertions.TUnit CHANGELOG](https://github.com/JohnVerheij/MathAssertions.TUnit/blob/main/CHANGELOG.md)
- [JsonAssertions.TUnit CHANGELOG](https://github.com/JohnVerheij/JsonAssertions.TUnit/blob/main/CHANGELOG.md)
- [SseAssertions.TUnit CHANGELOG](https://github.com/JohnVerheij/SseAssertions.TUnit/blob/main/CHANGELOG.md)
- [GrpcAssertions.TUnit CHANGELOG](https://github.com/JohnVerheij/GrpcAssertions.TUnit/blob/main/CHANGELOG.md)
- [TracingAssertions.TUnit CHANGELOG](https://github.com/JohnVerheij/TracingAssertions.TUnit/blob/main/CHANGELOG.md)
- [MetricsAssertions.TUnit CHANGELOG](https://github.com/JohnVerheij/MetricsAssertions.TUnit/blob/main/CHANGELOG.md)

## Pair with

These packages are for TUnit.

- **[`LogAssertions.TUnit`](https://www.nuget.org/packages/LogAssertions.TUnit/)**: fluent
  log assertions over `Microsoft.Extensions.Logging.Testing.FakeLogCollector`. Use
  `MatchesSnapshot()` to pin the rendered output of `LogAssertions`'s `LogAssertionRendering`
  in integration tests.
- **[`TimeAssertions.TUnit`](https://www.nuget.org/packages/TimeAssertions.TUnit/)**:
  assertion-level timing budgets via `.And.WithinTimeBudget(...)` plus `FakeTimeProvider`
  state checks. Compose with `MatchesSnapshot()` when you want both content stability and a
  bounded execution-time guarantee in the same assertion chain.
- **[`MathAssertions.TUnit`](https://www.nuget.org/packages/MathAssertions.TUnit/)**:
  tolerance-aware numeric and geometric assertions over the BCL and `System.Numerics` types.
  Mixes freely with snapshot assertions in multi-assertion tests for numerically-rich
  rendered artifacts.
- **[`JsonAssertions.TUnit`](https://www.nuget.org/packages/JsonAssertions.TUnit/)**:
  fluent JSON assertions over `System.Text.Json`, HTTP response bodies (including RFC 7807
  ProblemDetails), and source-generated `JsonSerializerContext` registration.
- **[`SseAssertions.TUnit`](https://www.nuget.org/packages/SseAssertions.TUnit/)**:
  Server-Sent Events (SSE) wire-format assertions: event-count, field shape (`event:`,
  `data:`, `id:`, `retry:`), and stream content validation.
- **[`GrpcAssertions.TUnit`](https://www.nuget.org/packages/GrpcAssertions.TUnit/)**: fluent
  gRPC outcome assertions (`ThrowsGrpcException` with `StatusCode` shorthands and detail
  refinements) plus the `GrpcCallBuilder` test-double helper.
- **[`TracingAssertions.TUnit`](https://www.nuget.org/packages/TracingAssertions.TUnit/)**: fluent OpenTelemetry distributed-tracing (`Activity` / span) assertions: operation name, tags, status, and parent/child and same-trace relationships, captured via a raw `ActivityListener` with no OpenTelemetry SDK dependency.
- **[`MetricsAssertions.TUnit`](https://www.nuget.org/packages/MetricsAssertions.TUnit/)**: fluent assertions over `System.Diagnostics.Metrics` instruments (counters, histograms, gauges), built on `MetricCollector`.

## Contributing

Issues and pull requests welcome. Before opening a PR:

- Run `dotnet build` and `dotnet test` locally; the CI pipeline enforces the same quality bar (zero warnings as errors, 90% line / 90% branch coverage minimum).
- Match the existing code style (`.editorconfig` is authoritative; `dotnet format` covers formatting).
- For new assertions, include a test for both the happy path and a representative failure case so the failure-message rendering is verified.

For larger ideas (new entry points, breaking changes, cross-cutting refactors), open a [Discussion](https://github.com/JohnVerheij/SnapshotAssertions.TUnit/discussions) first to align on direction before investing implementation time.

See [CONTRIBUTING.md](CONTRIBUTING.md) for the full PR review checklist and API design principles, and [CONVENTIONS.md](CONVENTIONS.md) for the family-wide code conventions shared across `LogAssertions.TUnit`, `SnapshotAssertions.TUnit`, `TimeAssertions.TUnit`, `MathAssertions.TUnit`, `JsonAssertions.TUnit`, and `SseAssertions.TUnit`.

## License

[MIT](LICENSE). Copyright (c) 2026 John Verheij.
