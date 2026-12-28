using System.Runtime.InteropServices;
using Skipestro.Contracts;

namespace Skipestro.Worker.Components;

/// <summary>The components every worker has by itself: its operating system and its processor's architecture.</summary>
internal static class WorkerPlatform
{
    public static IReadOnlyList<WorkerComponent> Components { get; } =
    [
        new(System, WorkerComponent.PlatformKind),
        new(RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(), WorkerComponent.PlatformKind),
    ];

    private static string System => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
}
