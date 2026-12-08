using Hex.Core;
using Hex.Core.Photos;
using Hex.Shell;

using Horizon.Logging;

namespace Hex.Photos;

// Hex Photos staying running between pictures, when Hex's persistent_process setting says the program stays running:
// the window's x puts it to sleep (window hidden, textures and decodes let go of, the memory given back, see
// WindowManager.Sleep) and the next picture opened from Explorer comes down its pipe (horizon-hex-photos-<user>, its own,
// never Dawn's) and shows in the window it already has, the device and the code warm. The setting turned off while it
// sleeps and it leaves. Only the Hex Photos that has the pipe sleeps, one started with --window closes for real.
internal sealed partial class PhotoScene
{
    // Let the render thread retire the textures before suspending presentation.
    private const float SLEEP_WAIT = 1.0f;

    private HexResident? resident;
    private bool bringPending;

    internal bool Asleep => resident?.Asleep == true;
    private bool FallingAsleep => resident?.FallingAsleep == true;

    internal static bool Stays(bool persistentProcess, bool modulePhotos, string? persistentVariable) =>
        modulePhotos && HexResident.WantsToStay(persistentProcess, persistentVariable);

    private void StartResident()
    {
        resident = new HexResident(Engine.WindowManager, PhotoLaunch.Pipe,
            new HexResidentPolicy(DropResidentResources, () => gpu is { Retiring: 0 }, SLEEP_WAIT,
                () => Log.Info("[Photos] Asleep until the next picture."),
                moduleEnabled => Log.Info(moduleEnabled ? "[Photos] Hex no longer stays running, leaving." : "[Photos] The Photos module is off, leaving.")),
            "Hex Photos pipe");
        resident.OnVerb("photo", ReceivePicture);
        resident.OnVerb(PhotoLaunch.SHOW, ReceiveShow);
        resident.ApplySettings(settings.PersistentProcess, settings.ModulePhotos);
        if (!options.SelfTest && HexHost.Pipes)
            resident.Start();
    }

    private void ReceivePicture(string line)
    {
        if (PhotoLaunch.PictureOf(line) is not { } picture)
            return;

        resident!.Resume();
        Open(picture);
        bringPending = true;
    }

    private void ReceiveShow(string line)
    {
        if (line == PhotoLaunch.SHOW && !Asleep)
            Engine.WindowManager.BringToFront();
    }

    private void UpdateResident(float dt) => resident?.Tick(dt);

    private void DropResidentResources()
    {
        StopSlideshow();
        StopAnimation();
        framesTried.Clear();
        if (fullscreen)
            SetFullscreen(false);
        loader.Clear();
        view.Picture = null;
        view.ImagePath = null;
        textures.Clear();
        thumbs.Clear();
        watch.Stop();
        overlay.Lines = [];
        infoFor = null;
        folder = null;
        shownPath = null;
        problems.Clear();
        knownFullBytes.Clear();
        decodeRetries.Clear();
        priorityOrder.Clear();
        deletingPaths.Clear();
        wanted.Clear();
        uploading.Clear();
        held.Clear();
        nudge = 0.0f;
        view.VisualOffset = default;
        bringPending = false;
    }

    /// <summary>The window in front once the picture asked for is on it (a woken Hex Photos shows nothing before that).</summary>
    private void BringUp()
    {
        if (!bringPending)
            return;
        bringPending = false;
        Engine.WindowManager.BringToFront();
    }

    private void SettingsChanged(HexSettings was)
    {
        if (was.PhotosFilmstrip != settings.PhotosFilmstrip)
        {
            PlaceChrome();
            Want();
        }
        if (was.PhotosInfo != settings.PhotosInfo)
        {
            infoShown = settings.PhotosInfo;
            infoFor = null;
        }
        resident?.ApplySettings(settings.PersistentProcess, settings.ModulePhotos);
    }

    // --exit leaves half a second after the first picture is shown, for timing a start.
    private float exitIn = -1.0f;

    private void UpdateExit(float dt)
    {
        if (exitIn < 0.0f)
            return;
        exitIn -= dt;
        if (exitIn > 0.0f)
        {
            Engine.WindowManager.RequestTickIn(exitIn);
            return;
        }
        exitIn = -1.0f;
        QuitResident();
    }

    private void QuitResident() => resident!.Quit();

    /// <summary>Everything let go of as the program ends: the pipe, the decodes, the textures' hook.</summary>
    internal void Stop()
    {
        resident?.Dispose();
        settingsFollow?.Dispose();
        settingsFollow = null;
        StopAnimation();
        textures.Clear();
        thumbs.Clear();
        ClearHeld();
        StopExtras();
        StopLook();
        loader.Clear();
        gpu?.Dispose();
        gpu = null;
    }
}
