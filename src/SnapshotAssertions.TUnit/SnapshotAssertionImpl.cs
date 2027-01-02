using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAssertions;
using TUnit.Core;
using AssertionResult = TUnit.Assertions.Core.AssertionResult;

namespace SnapshotAssertions.TUnit;

/// <summary>
/// What <see cref="SnapshotAssertion"/> (string source), <see cref="RenderedSnapshotAssertion{T}"/> (typed source and renderer),
/// <see cref="InlineSnapshotAssertion"/> and <see cref="DocumentBlockAssertion"/> share: the running TUnit test, described for
/// the core, and the result of the core's comparison as TUnit's.
/// </summary>
internal static class SnapshotAssertionImpl
{
    /// <summary>Compares a text with its snapshot file. An <see cref="System.InvalidOperationException"/> of the core (no name
    /// and no running test) and a failure of a file propagate rather than being wrapped as a failed assertion: a misuse is more
    /// useful raw at the call site.</summary>
    /// <param name="content">The actual text.</param>
    /// <param name="scrubbers">The scrubbers to apply first, or <see langword="null"/>.</param>
    /// <param name="options">The comparison options.</param>
    /// <param name="explicitPath">An explicit baseline file path (from <c>.AtPath(...)</c>), or <see langword="null"/>.</param>
    /// <param name="explicitName">An explicit snapshot name (from <c>.WithName(...)</c>), or <see langword="null"/>.</param>
    /// <returns>The TUnit assertion result.</returns>
    internal static async Task<AssertionResult> EvaluateAsync(
        string content,
        IReadOnlyList<SnapshotScrubber>? scrubbers,
        SnapshotOptions options,
        string? explicitPath,
        string? explicitName)
    {
        var test = CurrentTest();
        var snapshot = SnapshotLocator.ResolveInThisProcess(explicitPath, explicitName, test);
        return Result(await SnapshotRun.FindFailureAsync(
            content, scrubbers, options, snapshot, test?.Id, TestCancellationToken()).ConfigureAwait(false));
    }

    /// <summary>Returns the result of a comparison.</summary>
    /// <param name="failure">The description of the difference, or <see langword="null"/> when there is none.</param>
    /// <returns>The TUnit assertion result.</returns>
    internal static AssertionResult Result(string? failure)
        => failure is null ? AssertionResult.Passed : AssertionResult.Failed(failure);

    /// <summary>
    /// The running test's token, so that a test timeout also ends a file wait (a retry on a shared file, or another
    /// process's lock in accept mode); <see cref="CancellationToken.None"/> outside a test.
    /// </summary>
    /// <returns>The token.</returns>
    internal static CancellationToken TestCancellationToken()
        => TestContext.Current?.Execution.CancellationToken ?? CancellationToken.None;

    /// <summary>Describes the running test for the core.</summary>
    /// <returns>The test, or <see langword="null"/> when none is running.</returns>
    internal static RunningTest? CurrentTest()
    {
        if (TestContext.Current is not { } context)
            return null;

        var details = context.Metadata.TestDetails;
        return new RunningTest
        {
            FullClassName = details.ClassType.FullName!,
            ClassTypeArguments = details.ClassType.GenericTypeArguments,
            ClassArguments = details.TestClassArguments,
            MethodName = details.MethodName,
            MethodArguments = MethodArguments(details),
            Id = details.TestId,
        };
    }

    /// <summary>Returns what tells the runs of a test method apart: its arguments, and before them its type arguments when it has
    /// no arguments, or when the test or its class has <see cref="GenerateGenericTestAttribute"/>. Otherwise TUnit chose them
    /// by the arguments.</summary>
    /// <remarks>TUnit gives the type arguments the same way with source generation and with reflection only in the name of the
    /// test (<c>Loads&lt;int&gt;</c>). That has no namespaces, so two types with one name look the same. The attributes of the
    /// test and of its class come in one list, so the attribute of the class counts for each of its generic tests, also for
    /// one whose type arguments follow from its arguments.</remarks>
    /// <param name="details">The test.</param>
    /// <returns>The arguments.</returns>
    private static object?[] MethodArguments(TestDetails details)
    {
        var name = details.TestName;
        var method = details.MethodName;
        var arguments = details.TestMethodArguments;
        var isGeneric = name.Length > method.Length
            && name[method.Length] is '<'
            && name.StartsWith(method, System.StringComparison.Ordinal);
        return isGeneric && (arguments is [] || details.HasAttribute<GenerateGenericTestAttribute>())
            ? [name[method.Length..], .. arguments]
            : arguments;
    }
}
