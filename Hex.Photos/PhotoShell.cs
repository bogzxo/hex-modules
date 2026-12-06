using System.Diagnostics;
using System.Runtime.Versioning;

using Hex.Shell;

namespace Hex.Photos;

/// <summary>Owns the viewer window for the Windows dialogs it opens.</summary>
[SupportedOSPlatform("windows")]
internal static class PhotoShell
{
    internal static string? OpenWith(string path) => HexShellActions.OpenWith(path, WindowOf());

    internal static string? Print(string path) => HexShellActions.Print(path, WindowOf());

    private static nint WindowOf()
    {
        using var process = Process.GetCurrentProcess();
        return process.MainWindowHandle;
    }
}
