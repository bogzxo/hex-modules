using Hex.Core;
using Hex.Core.Modules;

namespace Hex.Photos;

// Hex Photos follows the user settings that Dawn and Dusk write.
internal sealed partial class PhotoScene
{
    private HexSettings settings;
    private readonly string settingsPath;
    private HexSettingsFollower? settingsFollow;

    private void WatchSettings()
    {
        if (options.SelfTest || Path.GetDirectoryName(settingsPath) is not { Length: > 0 } where || !Directory.Exists(where))
            return;

        settingsFollow?.Dispose();
        settingsFollow = null;

        var follower = new HexSettingsFollower(settingsPath, settings, PhotoProgram.ReadSettings);
        if (follower.Start() is { } problem)
        {
            follower.Dispose();
            Horizon.Logging.Log.Warning($"[Photos] The settings aren't followed, {problem}");
            return;
        }

        settingsFollow = follower;
        follower.Changed += ApplyFollowedSettings;
    }

    private void UpdateSettings() => settingsFollow?.Tick();

    private void ApplyFollowedSettings(SettingsChange change)
    {
        settings = change.Current;

        // Pixel art wants every texel sharp, which is a texture of its own kind: made again
        if (change.Previous.Get(PhotosModule.Smooth) != settings.Get(PhotosModule.Smooth))
        {
            textures.Clear();
            view.Picture = null;
            shownPath = null;
            Want();
        }

        ApplyLook();
        SettingsChanged(change.Previous);
    }
}
