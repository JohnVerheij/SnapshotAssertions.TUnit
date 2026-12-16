# Code conventions

Rules for how code is written across the nine assertion-family packages (`LogAssertions.TUnit`,
`SnapshotAssertions.TUnit`, `TimeAssertions.TUnit`, `MathAssertions.TUnit`,
`JsonAssertions.TUnit`, `SseAssertions.TUnit`, `GrpcAssertions.TUnit`,
`TracingAssertions.TUnit`, and `MetricsAssertions.TUnit`). The same file is in each repo: it is a
family template of assertions-ci (`templates/package/CONVENTIONS.md`), so a change is made there
and reaches every repo through `family_sync.py --write`.

## Naming patterns

| Pattern | Purpose | Examples |
|---|---|---|
| `HasX()` | Positive assertion entry point | `HasLogged()`, `HasStatusCode(200)` |
| `HasNotX()` / `IsNotX()` | Negative assertion entry point | `HasNotLogged()`, `IsNotStatusCode(200)` |
| `WithX(...)` | Filter / refinement chained on a parent assertion | `.WithException<T>()`, `.WithPath("/foo")` |
| `IsX()` | Value-shape assertion | `IsOk()`, `IsRecent(TimeSpan)` |
| `AndX()` | Value-returning terminator (returns the matched value) | `AndBody<T>()`, `GetMatch()` |
| `MatchesX(...)` | Comparison against a baseline / snapshot | `MatchesSnapshot()`, `MatchesSnapshotFile(path)` |
| `WithinTimeBudget(TimeSpan)` | Cross-cutting timing budget on any chain (compose via `.And`) | `.And.WithinTimeBudget(TimeSpan.FromMilliseconds(500))` |
| `Dump*(...)` | Non-asserting inspection (writes diagnostic output) | `DumpToTestOutput()`, `DumpTo(TextWriter)` |

## `StringComparison` rule

Every public string-matching API requires the caller to pass `StringComparison` explicitly.
No silent culture defaults. Internal string equality where comparison semantics are unambiguous
(file paths on the platform, line endings) uses `StringComparison.Ordinal`. Meziantou.Analyzer
enforces this via MA0006 / MA0001.

## Async pattern + `CancellationToken` plumbing

Every assertion chain is `await`-able end-to-end. No `.Result`, no `.GetAwaiter().GetResult()`,
no sync-over-async. Every async public API accepts `CancellationToken cancellationToken = default`
as its **last** parameter (additive overload where the existing API didn't); defaulting to `default`
keeps existing call-sites unaffected. A wait whose only bound is the token takes it as a required
parameter instead (see [Waiting: event-driven first](#waiting-event-driven-first)). The parameter is always named `cancellationToken` (never `ct`).
A token passed as the last positional argument, `(..., cancellationToken)`, binds with no named argument
and no CS0121 ambiguity, also when the method has other optional parameters before the token:

- **An assertion that TUnit's source generator emits:** the full form keeps every default it has. Each
  shorter form is written by hand in the generated partial class: the token is required,
  `[OverloadResolutionPriority(-1)]` keeps every call that compiled before bound to the full form, and it
  returns the full form's assertion class. Taking the defaults off the full form instead breaks calls that
  name an argument (`MatchesProblemDetails(400, detail: "x")`), and a positional `default` can bind to a
  shorter form and silently drop an asserted field. C# ignores generic constraints when it compares
  signatures (CS0111), so of two shorter forms on different receiver types at most one is generic; the
  other takes the `IAssertionSource<T>` of its own type.
  This needs earlier optional parameters that cannot hold a token. An `object?` or a type parameter can: the
  priority then binds the token to that parameter, and the call runs without it. Such a parameter gets no default;
  where a published method already gives it one, the caller names the token.
- **Any other method:** only the token carries a default in a given overload. Another optional parameter
  is a separate, shorter overload (each token-last), never a second default that overlaps it.

A change of this kind is checked by compiling the call shapes of the published version against it: each call binds
to the same form as before. The CHANGELOG lists what still breaks: a method group whose delegate type the compiler
infers (`var check = Assert.That(x).M;`), and calls that become ambiguous in a project below C# 13, where the
compiler ignores the priority.

For polling, looping, or internal-timeout APIs, the additional rules are:

- Call `cancellationToken.ThrowIfCancellationRequested()` at the top of every poll iteration. Don't wait
  for the next sleep to surface cancellation.
- For sleep / delay between iterations, use `Task.Delay(interval, cancellationToken)` for cancellation
  cleanup. When a `TimeProvider?` is supplied non-null on the API, see the polling-loop
  default-schedule section below for the provider-driven variant.
- For internal-timeout APIs (for example the `timeout` forms of TimeAssertions' `*Eventually`
  assertions), create the internal `CancellationTokenSource(timeout)` and link it with the
  supplied external CT via
  `CancellationTokenSource.CreateLinkedTokenSource(externalCt, internalCts.Token)`. Either
  source firing aborts the operation; consumer-side intent is preserved.

## `TimeProvider` injection convention

Every API that involves waiting, polling, or wall-clock time accepts an optional `TimeProvider`
parameter. When omitted, the default is `TimeProvider.System`. This makes deterministic
fake-time testing (`Microsoft.Extensions.Time.Testing.FakeTimeProvider`) trivial: pass it as
the optional parameter and the assertion uses `timeProvider.GetTimestamp()` /
`timeProvider.GetElapsedTime(...)` for monotonic measurement.

`TimeAssertions.TUnit` is the canonical implementation of this convention. Every sibling
package's timing-related API accepts `TimeProvider` independently; no shared dependency.

## Waiting: event-driven first

A wait on state that the package itself observes is **event-driven**: it re-checks its condition
when that state changes, never on a timer. `TimeAssertions`' "eventually" timer assertions are the
reference: `ObservableTimeProvider` sees every timer creation, change, fire, and disposal, and each
wait re-checks on the change itself. The rules for such a wait:

- Take the change signal before checking the condition, so a change between the check and the await
  is not lost. Complete the signal outside any lock, with continuations that run asynchronously, so
  a waiter never runs on the thread that changed the state.
- Publish a change only once it has taken effect: a waiter that sees the new state may act on it at
  once (for example advance a fake clock).
- The `CancellationToken` is the bound. Where it is the only bound (nothing else ends the wait), it is a
  required parameter, not `= default`, so a call cannot wait forever by omission. An optional
  `TimeSpan timeout` bounds the wait in real time through a
  `CancellationTokenSource(timeout, TimeProvider.System)` linked with the token: a bound, not a poll
  interval.

Polling is for state the package cannot observe; the schedule below applies only there.

## Polling-loop default-schedule agreement

A polling terminator anywhere in the family follows an explicit, fully-pinned schedule. Each
package implements independently (the family rule forbids cross-package code reference); the
convention pins the schedule so consumers see uniform behavior without literal code sharing.

**Schedule.** Exponential schedule: 100ms, 200ms, 400ms, 800ms, then 1000ms cap. Escalates
one step per failed poll. Resets to 100ms on a true poll. Both axes pinned (multiplier and
trigger) so two independent implementations cannot drift in cadence.

**Provider-driven polling sleep.** When the supplied `TimeProvider?` parameter is non-null,
the polling sleep MUST use `Task.Delay(interval, timeProvider, cancellationToken)` (the static `Task.Delay`
overload accepting a `TimeProvider`, available .NET 8+) rather than `Task.Delay(interval,
cancellationToken)`. This is required for `FakeTimeProvider` to drive the polling loop deterministically: a
wall-clock `Task.Delay` ignores `Advance(...)` and the loop never re-evaluates the predicate
when the consumer expected fake-time progression to do so. When `TimeProvider?` is null,
falls back to `Task.Delay(interval, cancellationToken)`. If `Task.Delay(TimeSpan, TimeProvider,
CancellationToken)` doesn't satisfy the polling shape for some future requirement, fall back
to a timer-built wait via `timeProvider.CreateTimer(...)` plus a `TaskCompletionSource`. Same
rule applies to any future polling or timer-driven family API.

## Renderer output format

Family renderers (the `<Thing>Renderer.Render(...)` types and the `ToSnapshotString()`
projections, for example `LogSnapshotRenderer`, `LogContractRenderer`, `PoseRenderer`,
`TimelineRenderer`, and `MeasurementSet.ToSnapshotString()`) emit only the rendered content:
no header line and no format-version marker, so a committed baseline holds nothing but the data.
The output is deterministic: a stable order, LF line endings, and invariant culture.

A change to a renderer's output format changes every consumer's committed baseline, so it is a
breaking change: listed under `BREAKING` in the CHANGELOG, with the migration (review the diff,
then accept the new baselines).

## `[EditorBrowsable(Never)]` on assertion bases

Required-public types (CRTP base classes that exist only to satisfy TUnit's
`[AssertionExtension]` source-generator constraints) are tagged
`[EditorBrowsable(EditorBrowsableState.Never)]` and documented as
"not for external derivation." They appear in the public API surface for binary-compat
reasons but are hidden from IntelliSense.

## Modifiers return the same assertion

A modifier (`WithX(...)` and other calls that refine an assertion) changes the assertion it is called on and
returns `this`. It never builds a new assertion on the same context: TUnit gives the `.And`/`.Or` link to the
assertion built right after it and then clears it, so a second assertion built on that context runs without the
assertion before `.And`/`.Or`. After `.And` that is a false pass, after `.Or` a false failure.

## Namespace strategy

| Type / member | Namespace | Auto-imported? |
|---|---|---|
| Source-generated assertion entry points (`HasLogged()`, `MatchesSnapshot()`, `WithinTimeBudget()`, `IsApproximatelyEqualTo()`, etc.) | `TUnit.Assertions.Extensions` | Yes (TUnit auto-imports) |
| Shorthand entry points | `TUnit.Assertions.Extensions` | Yes (same path) |
| Internal types (matchers, options, builders) | Package's own namespace (`SnapshotAssertions`, `LogAssertions`, `TimeAssertions`, `MathAssertions`, `JsonAssertions`, ...) | No (needs explicit `using`) |
| Text renderer entry points: types whose role is to project a domain object into a deterministic string for `MatchesSnapshot()` | `SnapshotAssertions.Render` | No (needs `using SnapshotAssertions.Render;`) |

### `SnapshotAssertions.Render` for sibling-package renderers

Sibling family packages publish their text renderers under the shared `SnapshotAssertions.Render` namespace in their own assemblies. The shape is namespace-shared, not type-shared: each package owns its renderer types, and the types co-exist by sharing the namespace name across assemblies. Cross-assembly partial classes do not compose, so no package publishes a "renderer hub" static class for siblings to extend.

`SnapshotAssertions` itself reserves the namespace via an internal anchor type. The convention exists to give consumers a single `using SnapshotAssertions.Render;` directive that surfaces renderer entry points from every family package present in the test project.

## Cross-package references rule

No sibling family package may appear as a `PackageReference` in another sibling's
production `.csproj`. Composition patterns are implemented via pure functions returning
standard delegates / types (`Func<T, string>`, `Func<T, bool>`, BCL types) that the
consumer calls into the sibling package at their own call site.

Test projects MAY reference sibling packages to integration-verify the composition
end-to-end. Concretely:

| Project layer | Sibling-package reference allowed? |
|---|---|
| `src/<Family>.csproj` (core production) | NO |
| `src/<Family>.TUnit.csproj` (adapter production) | NO |
| `tests/<Family>.Tests/` (framework-agnostic core tests) | YES - sibling CORE packages only; sibling adapters NOT allowed (would defeat the framework-agnostic positioning) |
| `tests/<Family>.TUnit.Tests/` (adapter tests) | YES - any sibling package (core or adapter) |
| `tests/<Family>.AotConsumer/` (AOT smoke test) | YES - any sibling package |

Pack-time CI validation enforces the production-side rule: the NuGet package's
dependency list (verified at pack time + on nuget.org) must NOT contain any
sibling-family package as a dependency. Test-project sibling references are
conventions, not pack-time enforced, but reviewable in PR.

## Naming invariant

No sibling-package-name prefix may appear in another sibling's public API.

- `Snapshot...` typenames and member names belong to `SnapshotAssertions` only
- `Log...` typenames and member names belong to `LogAssertions` only
- `Math...` typenames and member names belong to `MathAssertions` only
- `Time...` typenames and member names belong to `TimeAssertions` only
- `Json...` typenames and member names belong to `JsonAssertions` only
- `Sse...` typenames and member names belong to `SseAssertions` only
- `Grpc...` typenames and member names belong to `GrpcAssertions` only
- `Tracing...` typenames and member names belong to `TracingAssertions` only
- `Metrics...` typenames and member names belong to `MetricsAssertions` only

Applies to typenames AND method names AND extension method names in the
package's public API surface. The family's verb-naming convention is what's
being protected - extension methods are still public API and follow the
same rule.

Bounded exceptions (strict whitelist):

- BCL types are fine as parameter / return types anywhere (e.g.,
  `JsonTypeInfo<T>` from `System.Text.Json` doesn't trip the rule because
  its leading prefix is `Json*` AND it's BCL-shipped, not family-branded)
- Internal types within a package may use any name if not exposed publicly
- Additional exceptions require explicit `CONVENTIONS.md` entry with
  justification. The whitelist is currently empty; each exception is considered case-by-case and added explicitly.

Composition between packages happens via standard BCL types and delegates
(`Func<T, string>`, `IDisposable`, etc.), never via sibling-branded types
appearing in another package's surface.

Pack-time CI validation enforces this: the package's public API snapshot
must not contain `Snapshot*`, `Log*`, `Math*`, `Time*`, `Json*`, `Sse*`, `Grpc*`,
`Tracing*`, or `Metrics*` as a leading prefix on typenames, method names, or extension
method names exposed publicly (with the strict whitelist above).

## Per-package strict-scope policy

Each family package has an explicit scope statement that bounds what
domain it asserts on. Scope boundaries are enforced by the **Naming
invariant** above (no sibling-prefix leakage) and the **Cross-package
references rule** (no sibling-package `PackageReference` in production).
Each package's README opens with its scope statement under the
test-projects-only blockquote.

| Package | Scope statement |
|---|---|
| `LogAssertions.TUnit` | Captured log records: levels, messages, properties, exception types, ordering. Composed via `Func<LogRecord, bool>` predicates. |
| `SnapshotAssertions.TUnit` | Deterministic text-snapshot matching against committed `.snapshot` files. Format-agnostic; assertion target is the produced string. |
| `TimeAssertions.TUnit` | `TimeProvider`-based timing assertions and the `WithinTimeBudget(TimeSpan)` cross-cutting modifier. Determinism via `FakeTimeProvider`. |
| `MathAssertions.TUnit` | Approximate-numeric and geometric tolerance: `IsApproximatelyEqualTo(value, tolerance)`, pose / vector / matrix tolerance. |
| `JsonAssertions.TUnit` | JSON content assertions over `System.Text.Json`: path / value / shape on `JsonDocument`, HTTP-response JSON, and `JsonSerializerContext`-registered types. |
| `SseAssertions.TUnit` | Server-Sent Events wire-format assertions: event-count, field shape (`event:`, `data:`, `id:`, `retry:`), and stream content validation. |
| `GrpcAssertions.TUnit` | gRPC call outcomes: `RpcException` presence, `StatusCode`, and `Status.Detail`. Transport-level status, not Protobuf message structure. |
| `TracingAssertions.TUnit` | OpenTelemetry distributed-tracing spans (`System.Diagnostics.Activity`): operation name, tags, status, and parent/child and same-trace relationships. Captured via a raw `ActivityListener`, no OpenTelemetry SDK. |
| `MetricsAssertions.TUnit` | `System.Diagnostics.Metrics` instrument measurements: capture and assertions over captured measurements, built on the first-party `MetricCollector` testing primitive. |

The policy goal is "high-quality niche per package", not exhaustive
ecosystem coverage. Domains that fall outside the per-package scope
statements are out of family scope; they are not folded into an existing
package. The roster cap is reviewed before each revision and currently
sits at nine; revisions require a strict-scope-distinct domain (per this
section) and are not driven by adoption-growth reasoning.

## Dependency policy

Family packages depend by default only on the .NET BCL, Microsoft's own MIT-licensed .NET
packages that the asserted domain builds on, TUnit (adapter packages), and their own core
package. Today those Microsoft packages are `Microsoft.Extensions.Diagnostics.Testing`
(LogAssertions, MetricsAssertions), `Microsoft.Extensions.TimeProvider.Testing`
(TimeAssertions), and `System.Numerics.Tensors` (MathAssertions).

A third-party runtime dependency is allowed only when it is **intrinsic** to the asserted
domain (the public surface is typed against the dependency's types, so a home-grown substitute
would not compile against real consumer values), carries a **permissive, MIT-compatible
license**, and is **disclosed** in the package README and `SECURITY.md`. `GrpcAssertions.TUnit`
is the first and only package to take one: the Apache-2.0 `Grpc.Core.Api` (`RpcException` /
`StatusCode` / `Status`). The other eight have no third-party runtime dependency.

Every dependency, TUnit included, declares the version the package is built and tested against
as its minimum; Renovate raises it, and the CHANGELOG names each raised minimum under `Changed`.

## Core+adapter packaging rule

Family packages choose one of two shapes at v0.0.1, documented in each
package's README:

| Package | Shape |
|---|---|
| `LogAssertions.TUnit` | core (`LogAssertions`) + adapter (`LogAssertions.TUnit`) |
| `SnapshotAssertions.TUnit` | core (`SnapshotAssertions`) + adapter (`SnapshotAssertions.TUnit`) |
| `TimeAssertions.TUnit` | core (`TimeAssertions`) + adapter (`TimeAssertions.TUnit`) |
| `MathAssertions.TUnit` | core (`MathAssertions`) + adapter (`MathAssertions.TUnit`) |
| `JsonAssertions.TUnit` | single-package (only `JsonAssertions.TUnit`) |
| `SseAssertions.TUnit` | core (`SseAssertions`) + adapter (`SseAssertions.TUnit`) |
| `GrpcAssertions.TUnit` | core (`GrpcAssertions`) + adapter (`GrpcAssertions.TUnit`) |
| `TracingAssertions.TUnit` | core (`TracingAssertions`) + adapter (`TracingAssertions.TUnit`) |
| `MetricsAssertions.TUnit` | core (`MetricsAssertions`) + adapter (`MetricsAssertions.TUnit`) |

**Core+adapter** ships the framework-agnostic primitives (parsers,
comparison enums, failure-message factories, deterministic renderers) in
a sibling `<Package>` core nupkg, and the TUnit-coupled assertion
methods + `[GenerateAssertion]` entry points in `<Package>.TUnit`. Eight
of nine packages take this shape because the core primitives have value
outside the TUnit adapter (consumer-level composition, sibling-test
reuse, framework-agnostic test reuse).

**Single-package** ships only `<Package>.TUnit` with no separate core.
`JsonAssertions.TUnit` is the sole single-package member: the bare `JsonAssertions` ID was already taken on nuget.org (by an unrelated package), so a separate core could not use the matching name. A split would also have produced a near-empty core, since `System.Text.Json` already provides the deterministic primitives.

The choice is per-package and is reviewed at v0.0.1; once shipped, the
shape is fixed. A single-package member adding a separate core later
would be a major-version bump and a CHANGELOG `### BREAKING` callout.

## No reflection policy

Family packages use no runtime reflection in the assertion path. The only acceptable
reflection-based code is convenience overloads (e.g. JSON deserialization for non-AOT
scenarios), which must be explicitly annotated with `[RequiresUnreferencedCode]` and
`[RequiresDynamicCode]` so AOT consumers see the warning at the call site.

`Microsoft.CodeAnalysis.BannedApiAnalyzers` enforces this at build time via a per-repo
`BannedSymbols.txt` listing reflection APIs.

## Test-projects-only scope

Every README in every family repo opens with the blockquote:

```markdown
> **Scope:** Test projects only. Not intended for production code.
```

This is binding across:
- The repo-level root `README.md`
- Each per-package `src/<Package>/README.md` (the one packed into the `.nupkg` and shown
  on nuget.org)

Every README places the scope statement near the top, directly below the CI/badge block.
The DotNetAssertions family note (the `> Part of the **[DotNetAssertions]**...` blockquote)
sits directly below that scope statement, never above it.

## TFM policy

Family packages target **every .NET version in Microsoft support**, never an end-of-life one. A
target framework is added once that .NET release is out and the package's dependencies support it,
and dropped in the package's next release after its end-of-life date.

| Window (approximate dates) | Target frameworks |
|---|---|
| .NET 10 LTS and .NET 11 STS in support (Nov 2026 to Nov 2027) | `net10.0;net11.0` |
| .NET 12 LTS released (Nov 2027 to Nov 2028) | `net10.0;net11.0;net12.0` |
| .NET 10 and .NET 11 out of support, .NET 13 released (from Nov 2028) | `net12.0;net13.0` |

Every project of a repository (packages, tests, the smoke test that consumes the packed package)
lists the same target frameworks, so each suite and the Native AOT gate run once per framework. A
Roslyn component (a source generator or analyzer that ships inside a package,
`<IsRoslynComponent>true</IsRoslynComponent>`) targets `netstandard2.0` instead: the C# compiler
loads it from there.
The .NET badge and the requirements line of every README name the same .NET versions. Family lint
checks both.

Adding a target framework is additive: it makes the release a minor version before 1.0, never a
patch. Dependencies that ship a version per .NET release (the `Microsoft.Extensions.*` packages,
for example) take the version of their own release for each target framework, through
per-framework `ItemGroup`s in `Directory.Packages.props`. Package CI fails when a runtime, ASP.NET
Core or extensions package that reaches consumers comes from a newer .NET release than its target
framework. The gate knows such a package by its name (`System.*`, `Microsoft.Extensions.*` and the
like) and by the repository its `.nuspec` names (dotnet/dotnet, dotnet/runtime, dotnet/aspnetcore
or dotnet/extensions); a package whose `.nuspec` names no repository is not checked. Consumers who
need an older target framework pin an older package version. Wide multi-targeting that includes
versions out of support (for example `net8;net9;net10`) is not used.

## Verify is not promoted

The family does NOT promote [Verify](https://github.com/VerifyTests/Verify) in any
documentation, plan, README, or example. Rendering helpers (e.g. `ToSnapshotString()`)
produce framework-agnostic strings; the canonical example pipes to
`Assert.That(s).MatchesSnapshot()` (using `SnapshotAssertions.TUnit`), never to
`await Verify(s)`.

Verify is acceptable in consumer code that needs object-graph diffing (its core
competency); the family coexists with Verify but does not actively recommend or push
consumers toward it. The reason: `SnapshotAssertions.TUnit` exists specifically to
provide a coverage-friendly, AOT-first text-snapshot tool that avoids the Verify+MTP
coverage interaction on Linux runners, and promoting Verify in family documentation
would directly contradict that founding rationale.

## CHANGELOG conventions

Each repo's `CHANGELOG.md` follows [Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/).
The rules below codify what that means in practice across the family.

**Content rules:**

1. **User-facing only.** A CHANGELOG entry describes what changed for consumers: API
   additions or changes, behavioral changes, bug fixes a consumer can hit, dependency bumps
   with a transitive effect. Internal refactors with no behavioral change, test-only
   tweaks, and dev-dependency bumps with no transitive effect belong in commit messages,
   not the CHANGELOG.
2. **Only the six Keep a Changelog headers.** `Added`, `Changed`, `Deprecated`, `Removed`,
   `Fixed`, `Security`. No `Notes` / `Documentation` / `Tests` / `Quality` sections; doc
   changes that affect consumers go under `Changed`, and test / coverage changes do not
   belong in the CHANGELOG at all (rule 1).
3. **Standard header order within each version section.** `Added` -> `Changed` -> `Deprecated`
   -> `Removed` -> `Fixed` -> `Security`. Within a header, list entries by significance, not
   alphabetically.

**Stylistic rules:**

4. Past-tense active voice, one change per bullet: "Added X", "Fixed Y", "Changed Z" - not
   "X has been added" or "Will be removed in 2.0".
5. Lead each bullet with the affected API in `code` formatting: ``HasJsonProperty`` now
   returns ``AssertionResult`` instead of ``bool``. ...
6. Mark breaking changes prominently: either a `### BREAKING` callout at the top of the
   version section, or a `**BREAKING:**` prefix on the affected bullet.
7. Don't edit published version sections. A shipped `## [0.1.0]` section is a historical
   record; corrections go in a newer section.
8. ISO 8601 dates: `YYYY-MM-DD`.
9. `## [Unreleased]` is always present at the top of the file. At release time, rename it
   to the version section and add a new `## [Unreleased]` above it.
10. Keep the reference-link footer (`[unreleased]: ...` / `[x.y.z]: ...`) in lockstep with
    every version bump.
11. Version header carries a short factual summary after the date: `## [x.y.z] - YYYY-MM-DD: summary`. Factual (what changed), not promotional; it becomes the first line of the auto-extracted release notes.
12. Every added public API and every source-breaking change gets its own bullet, including
    an edge case that affects only some callers (a call through a class name, a named
    argument, direct construction of a generated assertion class). A consumer upgrading must
    find every change that can break their build in the release notes, not only in the diff.
13. A released version is never published again. A packaging or release-notes error ships as
    a new patch version; the published package and its GitHub release stay as they are.

## `PackageReleaseNotes` auto-extract from CHANGELOG

Each repo ships an identical `Directory.Build.targets` at the repo root that auto-populates
`<PackageReleaseNotes>` at pack time from the matching `## [<Version>]` section in
`CHANGELOG.md`. nuget.org's Release Notes tab is driven by `<PackageReleaseNotes>` (not by
shipping `CHANGELOG.md` in the nupkg) so this is the mechanism that surfaces the per-version
notes on nuget.org.

The mechanism is a `RoslynCodeTaskFactory` inline C# task that runs `BeforeTargets="GenerateNuspec"`:
it reads `CHANGELOG.md`, matches `^## \[<Version>\]`, captures the body up to the next
`## [` or end-of-file, prepends a `View the rendered release notes: <url>` line pointing at
the matching GitHub Release, and overrides `PackageReleaseNotes` when a section is found.
When no matching section is found, the task emits an MSBuild Warning and the csproj fallback
is preserved.

The prepended URL exists because nuget.org renders the Release Notes tab as plaintext-with-line-breaks
rather than rendered markdown ([NuGet/NuGetGallery#8889](https://github.com/NuGet/NuGetGallery/issues/8889)
is the open feature request; the linked issue is the source of truth for current status). The
prepended URL gives consumers a one-click route to the rendered-markdown version of the same
notes on GitHub.

Every csproj's `<PackageReleaseNotes>` carries this fallback for the no-match case:

```xml
<PackageReleaseNotes>$(RepositoryUrl)/releases/tag/v$(Version)</PackageReleaseNotes>
```

`$(RepositoryUrl)` is set in `Directory.Build.props`; nuget.org auto-links the URL, so a
consumer one-clicks through to the corresponding GitHub Release (release notes are
auto-generated there via the release workflow). This handles both bare-package csprojs and
adapter-package csprojs in repos that have two.

Two caveats consumers should know:

- nuget.org renders the Release Notes tab as plaintext-with-line-breaks, not as rendered
  markdown. Bullets show as literal `- foo`; headers as literal `### foo`. URLs auto-link,
  blank lines preserve. Still vastly better than "See CHANGELOG.md" but not pretty.
- Only future releases benefit. nupkgs on nuget.org are immutable; an already-shipped
  release continues to display the original `<PackageReleaseNotes>` value forever.

## PackageTags conventions

Each package's `<PackageTags>` follows a fixed order so tags read consistently across the family and can be linted:

- **Adapter packages** (`*.TUnit`): `tunit;assertions;testing;<domain tags...>;dotnet;aot`
- **Core packages** (framework-agnostic): `assertions;testing;<domain tags...>;dotnet;aot` - no `tunit`, since the core does not depend on TUnit.

The spine leads, package-specific domain tags follow in significance order, and `dotnet;aot` closes. A core package may carry extra domain tags its adapter omits. Enforced by `.github/family-lint.py` (the `Family Lint` workflow), which also validates `CHANGELOG.md` against the CHANGELOG conventions above.
