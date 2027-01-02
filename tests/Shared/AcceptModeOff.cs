using System;
using System.Runtime.CompilerServices;

namespace SnapshotAssertions.Samples;

/// <summary>Turns accept mode off before the first test runs. Tests of these projects expect a difference to fail, and with
/// <c>SNAPSHOT_ACCEPT=1</c>, set to accept baselines elsewhere, they would write it into a baseline instead.</summary>
internal static class AcceptModeOff
{
    /// <summary>Clears the variables of accept mode in this process.</summary>
    [ModuleInitializer]
    internal static void Clear()
    {
        Environment.SetEnvironmentVariable(SnapshotAcceptMode.AcceptVariableName, null);
        Environment.SetEnvironmentVariable(SnapshotAcceptMode.AllowInCiVariableName, null);
    }
}
