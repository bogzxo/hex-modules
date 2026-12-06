using System.Numerics;

using Hex.Core;
using Hex.Core.Photos;
using Hex.Shell;

using Horizon.Graphics;
using Horizon.Logging;
using Horizon.UI;

namespace Hex.Photos;

// Hex Photos testing itself (Hex --photo x --selftest --exit, which Dawn's "photos" suite starts): three pictures made in a
// folder of the test's own, opened, fitted, walked, zoomed, turned, its information shown, and one deleted, to a bin of
// the test's own rather than the recycle bin. Each check said on the console and in photos.log, the exit code 1 if any
// failed.
internal sealed partial class PhotoScene
{
    /// <summary>What a delete does with the file, the recycle bin, or the self test's own folder.</summary>
    internal Action<string> Discard { get; set; } = HexShellActions.Recycle;

    private sealed record Step(string Name, Action Act, Func<bool> Done, Func<bool> Check);

    private HexSelfTestSteps<Step>? selfTestSteps;
    private float stepFor;
    private string testFolder = string.Empty;

    /// <summary>The pictures the test works on, made before the scene opens the first of them.</summary>
    internal static string MakeTestFolder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "hex-photos-selftest-" + Environment.ProcessId);
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(Path.Combine(folder, "bin"));
        string[] colours = ["a", "b", "c"];
        for (int i = 0; i < colours.Length; i++)
        {
            byte[] pixels = new byte[400 * 300 * 4];
            for (int p = 0; p < pixels.Length; p += 4)
            {
                pixels[p] = (byte)(i == 0 ? 220 : 30);
                pixels[p + 1] = (byte)(i == 1 ? 200 : 40);
                pixels[p + 2] = (byte)(i == 2 ? 230 : 50);
                pixels[p + 3] = 255;
            }
            ImageFile.SavePng(Path.Combine(folder, $"photo{i + 1}.png"), pixels, 400, 300);
        }
        return folder;
    }

    /// <summary>
    /// A two-frame GIF (red, then blue, a tenth of a second each, looping) in a folder of its own beside the pictures,
    /// written by hand: every frame one colour, its LZW codes three bits wide with a clear code before the table would grow.
    /// </summary>
    internal static string MakeAnimatedGif(string under)
    {
        string folder = Path.Combine(under, "moving");
        Directory.CreateDirectory(folder);
        const int side = 16;
        using var gif = new MemoryStream();
        gif.Write("GIF89a"u8);
        gif.Write([side, 0, side, 0, 0xF1, 0, 0]); // screen, a global table of four colours
        gif.Write([255, 0, 0, 0, 0, 255, 0, 0, 0, 0, 0, 0]);
        gif.Write([0x21, 0xFF, 11, .. "NETSCAPE2.0"u8, 3, 1, 0, 0, 0]); // loop forever
        foreach (byte colour in (ReadOnlySpan<byte>)[0, 1])
        {
            gif.Write([0x21, 0xF9, 4, 0x04, 10, 0, 0, 0]); // 10 hundredths, leave it
            gif.Write([0x2C, 0, 0, 0, 0, side, 0, side, 0, 0]);
            gif.WriteByte(2); // LZW minimum code size
            // Clear (4), then two pixels, clear again: the table never grows past three bits
            var codes = new List<int>();
            for (int pixel = 0; pixel < side * side; pixel += 2)
                codes.AddRange([4, colour, colour]);
            codes.Add(5);
            var data = new List<byte>();
            int bits = 0, used = 0;
            foreach (int code in codes)
            {
                bits |= code << used;
                used += 3;
                while (used >= 8)
                {
                    data.Add((byte)bits);
                    bits >>= 8;
                    used -= 8;
                }
            }
            if (used > 0)
                data.Add((byte)bits);
            for (int at = 0; at < data.Count; at += 255)
            {
                int count = Math.Min(255, data.Count - at);
                gif.WriteByte((byte)count);
                gif.Write(data.GetRange(at, count).ToArray());
            }
            gif.WriteByte(0);
        }
        gif.WriteByte(0x3B);
        string path = Path.Combine(folder, "moving.gif");
        File.WriteAllBytes(path, gif.ToArray());
        return path;
    }

    private void StartSelfTest()
    {
        testFolder = Path.GetDirectoryName(Path.GetFullPath(options.Picture))!;
        string bin = Path.Combine(testFolder, "bin");
        Discard = path => File.Move(path, Path.Combine(bin, Path.GetFileName(path)));
        float fitted = 0;
        Vector2 beforeResize = default;
        float beforeResizeFit = 0;
        var window = Engine.WindowManager;
        var originalDisplay = window.Display;
        string resizeFolder = Path.Combine(testFolder, "resize");
        Directory.CreateDirectory(resizeFolder);
        string resizePicture = Path.Combine(resizeFolder, "photo.png");
        byte[] resizePixels = new byte[2048 * 1536 * 4];
        Array.Fill(resizePixels, (byte)255);
        ImageFile.SavePng(resizePicture, resizePixels, 2048, 1536);
        HexSettings originalSettings = settings;

        void FollowLook(string mode, string material)
        {
            HexSettings next = settings.Snapshot();
            next.Theme = "solstice";
            next.ThemeMode = mode;
            next.Material = material;
            next.PhotosStage = "theme";
            ApplyFollowedSettings(new(settings, next, ["theme", "theme_mode", "material", "photos_stage"]));
        }

        bool StageMatches(bool dark) => compositor.Skin is { } skin && skin.Palette.IsDark == dark
            && room.Color == StageColor(settings.PhotosStage, false, Appearance.Material,
                HasWindowsBackdrop, AcrylicLook, frame.Fallback, skin.FieldColor);

        bool OverlayMatches() => compositor.Skin is { } skin && overlay.TextColor == (skin.TextColor with { W = 1.0f });

        Step[] plan =
        [
            new("opens the picture, fitted", () => { }, () => view.Picture is { IsValid: true },
                () => folder?.Current?.EndsWith("photo1.png", StringComparison.Ordinal) == true && view.Shown > 0 && !view.Bounds.IsEmpty),
            new("reads the folder in order", () => { }, () => folder?.Count == 3,
                () => folder!.Files.Select(Path.GetFileName).SequenceEqual(["photo1.png", "photo2.png", "photo3.png"])),
            new("stops at the first, nudged", () => Walk(-1), () => true, () => folder!.Index == 0 && nudge != 0),
            new("walks to the next", () => Walk(1), () => PhotoFolder.PathComparer.Equals(shownPath, folder!.Current), () => folder!.Index == 1 && view.Picture is { IsValid: true }),
            new("zooms by the view", () => { fitted = view.Shown; view.ZoomBy(2.0f); }, () => true, () => MathF.Abs(view.Shown - fitted * 2.0f) < 0.01f),
            new("turns the view, the file as it was", () => view.Turn(clockwise: true), () => true, () => MathF.Abs(MathF.Abs(view.RotationRadians) - MathF.PI / 2) < 0.01f),
            new("says what the picture is", () => { if (!infoShown) ToggleInfo(); }, () => overlay.Lines.Count > 0,
                () => overlay.Lines[0] == "photo2.png" && overlay.Lines.Any(line => line.Contains("400 × 300", StringComparison.Ordinal))),
            new("deletes to the bin and shows the next", () => DeleteNow(folder!.Current!), () => PhotoFolder.PathComparer.Equals(shownPath, folder!.Current),
                () => File.Exists(Path.Combine(bin, "photo2.png")) && folder!.Count == 2 && folder.Current!.EndsWith("photo3.png", StringComparison.Ordinal)),
            new("strip and title follow", () => { }, () => true, () => strip.Count == 2 && title.Title.Contains("photo3.png", StringComparison.Ordinal)),
            // At the last picture, the slideshow goes round to the first, full screen; Escape ends both
            new("the slideshow goes round to the first", () => { ToggleSlideshow(); slideshowIn = 0.05f; }, () => folder!.Index == 0,
                () => slideshowIn >= 0.0f && fullscreen && folder!.Current!.EndsWith("photo1.png", StringComparison.Ordinal)),
            new("Escape ends the slideshow and full screen", () => Key(new UIKeyPress(Horizon.Input.Key.Escape, false, false, false, false)), () => true,
                () => slideshowIn < 0.0f && !fullscreen),
            new("an 8-bit picture has no HDR button", () => { }, () => true, () => !view.HdrControlsShown && !view.HdrInspectorOpen),
            new("the stage is glass over Acrylic, opaque on a solid window, black full screen", () => SetFullscreen(true), () => true,
                () => StageColor("theme", false, "acrylic", true, true, 0.0f, compositor.Skin!.FieldColor).W < 1.0f
                    && StageColor("theme", false, "acrylic", true, true, 1.0f, compositor.Skin!.FieldColor).W == 1.0f
                    && StageColor("theme", false, "solid", false, false, 0.0f, compositor.Skin!.FieldColor).W == 1.0f
                    && room.Color == new System.Numerics.Vector4(0.0f, 0.0f, 0.0f, 1.0f)),
            new("leaving full screen gives the stage back", () => SetFullscreen(false), () => true,
                () => room.Color == StageColor(settings.PhotosStage, false, Appearance.Material, HasWindowsBackdrop, AcrylicLook, frame.Fallback, compositor.Skin!.FieldColor)),
            new("dresses the stage with the initial dark palette", () => FollowLook("dark", "acrylic"),
                () => StageMatches(dark: true), () => Appearance.ChosenMaterial == "acrylic" && OverlayMatches()),
            new("redresses the stage and info when the light palette loads", () => FollowLook("light", "acrylic"),
                () => StageMatches(dark: false), () => Appearance.ChosenMaterial == "acrylic" && OverlayMatches()),
            new("redresses the dark stage when the palette and material change together", () => FollowLook("dark", "solid"),
                () => StageMatches(dark: true), () => Appearance.Material == "solid" && OverlayMatches()),
            new("opens a large picture at the original fit", () => { ApplyFollowedSettings(new(settings, originalSettings, [])); Open(resizePicture); },
                () => PhotoFolder.PathComparer.Equals(shownPath, resizePicture) && view is { Zoom: 0, Picture.IsValid: true },
                () =>
                {
                    beforeResize = window.ViewportSize;
                    beforeResizeFit = view.Shown;
                    return camera.ViewSize == beforeResize;
                }),
            new("growing the window refits the picture with enough pixels for the new room",
                () => window.Apply(originalDisplay with { WindowSize = beforeResize + new Vector2(160, 120) }),
                () => window.ViewportSize.X > beforeResize.X && view.Shown > beforeResizeFit && view.PictureScale == 1.0f,
                () => camera.ViewSize == window.ViewportSize
                    && MathF.Abs(view.Bounds.Width - window.ViewportSize.X) < 0.5f
                    && view.Picture is { IsValid: true } texture && texture.Width >= view.Bounds.Width && texture.Height >= view.Bounds.Height),
            new("an animated GIF plays its frames", () => { window.Apply(originalDisplay); Open(MakeAnimatedGif(testFolder)); },
                () => Animating && animationFrame > 0,
                () => animationFrames.Length == 2 && animationDelays.SequenceEqual([100, 100]) && view.Picture == animationFrames[animationFrame])
        ];

        var script = new HexSelfTestSteps<Step>("Photos selftest", static line =>
        {
            Console.WriteLine(line);
            Log.Info(line);
        }, "passed");
        foreach (Step step in plan)
            script.Enqueue(step);
        selfTestSteps = script;
        stepFor = 0.0f;
        if (script.TryCurrent(out Step first, out _))
            first.Act();
    }

    private void UpdateSelfTest(float dt)
    {
        if (selfTestSteps is not { } script || !script.TryCurrent(out Step step, out _))
            return;

        stepFor += dt;
        bool done = step.Done();
        if (!done && stepFor < 8.0f)
        {
            Engine.WindowManager.RequestTickIn(0.05f);
            return;
        }

        if (done)
            script.Check(step.Name, step.Check);
        else
            script.Check(step.Name, false);

        script.Complete();
        stepFor = 0.0f;
        if (script.TryCurrent(out Step next, out _))
        {
            next.Act();
            Engine.WindowManager.RequestTickIn(0.05f);
            return;
        }

        selfTestSteps = null;
        Environment.ExitCode = script.Failed == 0 ? 0 : 1;
        try
        {
            Directory.Delete(testFolder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        if (options.Exit)
            QuitResident();
    }
}
