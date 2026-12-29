using System.Runtime.CompilerServices;

namespace Skipestro.Tests.Shared;

/// <summary>
/// Keeps the pwsh processes of tests off the file they share for a faster start (StartupProfileData in PowerShell's cache). Many of
/// them write it at the same time, and one that reads it broken dies with exit code 134 before it runs anything.
/// </summary>
internal static class PwshStartup
{
    // .NET leaves such files alone on machines with fewer processors than this. Child processes inherit it.
    [ModuleInitializer]
    internal static void LeaveSharedFileAlone() => Environment.SetEnvironmentVariable("DOTNET_MultiCoreJitMinNumCpus", "999");
}
