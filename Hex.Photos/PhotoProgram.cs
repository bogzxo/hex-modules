using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

using Hex.Core;
using Hex.Core.Photos;
using Hex.Platform;
using Hex.Shell;

using Horizon.UI.Components;

namespace Hex.Photos;

/// <summary>
/// Hex Photos, the picture viewer that Hex.exe is when it's started on a picture: <c>Hex --photo picture</c> (what the
/// ProgID's open command says), or a line of nothing but pictures while the Photos module is on. A Hex Photos running
/// already takes the picture down its pipe and this start leaves; otherwise the picture's decode starts at once, on a
/// thread of its own, while the engine makes the device and the window, and the window comes up on it.
/// </summary>
public static partial class PhotoProgram
{
    private const string ARGUMENT_SELF_TEST = "--selftest", ARGUMENT_EXIT = "--exit", ARGUMENT_SIZE = "--size";

    internal static HexAppSpec App { get; } = new HexAppSpec<PhotoStart>(
        "Hex Photos", HexAppIdentity.Photos, HexIdentity.ICON, new Vector3(0.075f, 0.075f, 0.085f),
        "photos.log", new("photos: main", "photos: engine made", "photos: scene made"),
        Match, Run, Forward, childSelfTest: new("photos",
            "Hex Photos started on its own as Explorer starts it, its own test: opens, fits, walks, zooms, turns, says what the picture is, deletes to a bin of its own",
            static () => ["--photo", Path.Combine(Path.GetTempPath(), "selftest.png"), "--window", "--selftest", "--exit", "--size", "1100x720"],
            "[Photos selftest]", TimeSpan.FromSeconds(60), "photos: Hex Photos ran its own test and every check of it passed",
            PipeVariable: "HEX_PHOTOS_PIPE"));

    private sealed record PhotoStart(PhotoLaunch Launch, HexSettings? Settings, string SettingsPath, bool SelfTest);

    /// <summary>Runs Hex Photos when it owns the command line.</summary>
    public static bool TryRun(string[] args) => App.TryRun(new(args, Environment.ProcessPath), null);

    private static PhotoStart? Match(HexAppArgs args)
    {
        if (args.Arguments.Length == 0 ||
            PhotoLaunch.Parse(args.Arguments, Directory.GetCurrentDirectory(), moduleOn: true) is not { } launch)
            return null;

        // A picture on its own is Hex Photos' only while the module is on, Dawn opens it in a tab otherwise
        string settingsPath = SettingsPath();
        HexSettings? settings = launch.Explicit ? null : ReadSettings(settingsPath);
        if (settings is { ModulePhotos: false })
            return null;

        return new PhotoStart(launch, settings, settingsPath,
            launch.Rest.Contains(ARGUMENT_SELF_TEST, StringComparer.OrdinalIgnoreCase));
    }

    // A running viewer takes the picture before this start can open its log.
    private static bool Forward(PhotoStart start) =>
        !start.Launch.Window && !start.SelfTest &&
        HexInstance.Tell(PhotoLaunch.Pipe, PhotoLaunch.Line(start.Launch.Picture));

    /// <summary>The settings file Dawn and Dusk keep, next to Hex.exe.</summary>
    internal static string SettingsPath() => TerminalFiles.Settings(HexHost.ProgramFolder);

    /// <summary>The settings as they are in the file, read and never written.</summary>
    internal static HexSettings ReadSettings(string path) =>
        new(path, Path.Combine(HexHost.ProgramFolder, HexSettings.FILE));

    private static void Run(PhotoStart start)
    {
        var (launch, settings, settingsPath, selfTest) = start;
        bool exit = launch.Rest.Contains(ARGUMENT_EXIT, StringComparer.OrdinalIgnoreCase);

        Directory.SetCurrentDirectory(HexHost.ProgramFolder);

        // The self test works on pictures of its own, made in a folder of its own, whatever picture it was started on
        if (selfTest)
            launch = launch with { Picture = Path.Combine(PhotoScene.MakeTestFolder(), "photo1.png") };

        // The picture's first look decoded while the device and the window are made, at the screen's size, which is
        // what a maximised window has (the scene asks for the same, so it's not decoded twice)
        using var loader = new PhotoLoader();
        var (screenWidth, screenHeight) = ScreenSize();
        PhotoFit firstFit = PhotoScene.QuickLook(screenWidth, screenHeight - 40, 16384);
        loader.Want([new PhotoJob(launch.Picture, PhotoQuality.Fit, firstFit)]);

        settings ??= ReadSettings(settingsPath);
        Vector2? size = ParseSize(ValueOf(launch.Rest, ARGUMENT_SIZE));
        var options = new PhotoOptions(launch.Picture, selfTest, exit, firstFit);
        HexAppHost.RunWindow(App, new(selfTest, Size: size),
            () => new PhotoScene(options, loader, settings, settingsPath),
            stopScene: static scene => ((PhotoScene)scene).Stop());
    }

    // The primary screen's size in pixels, before there's a window to ask; a usual one where the system can't say
    private static (int Width, int Height) ScreenSize()
    {
        if (OperatingSystem.IsWindows())
        {
            int width = GetSystemMetrics(0), height = GetSystemMetrics(1);
            if (width > 0 && height > 0)
                return (width, height);
        }
        return (1920, 1080);
    }

    private static string? ValueOf(string[] args, string name)
    {
        int index = Array.FindIndex(args, arg => arg.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static Vector2? ParseSize(string? text)
    {
        if (text?.Split('x', 'X') is [var width, var height]
            && float.TryParse(width, CultureInfo.InvariantCulture, out float x)
            && float.TryParse(height, CultureInfo.InvariantCulture, out float y)
            && x >= 320 && y >= 200)
            return new Vector2(x, y);
        return null;
    }

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);
}
