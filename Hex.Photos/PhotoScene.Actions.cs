using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;

using Hex.Core;
using Hex.Core.Photos;
using Hex.Shell;

using Horizon.Engine;
using Horizon.Graphics;
using Horizon.Input;
using Horizon.Logging;
using Horizon.Rendering;

using InputKey = Horizon.Input.Key;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Photos;

// What a picture viewer does besides showing: the filmstrip, the information, the slideshow, the folder followed as
// files come and go, and what's done with the picture (copied, deleted to the recycle bin, revealed, opened with
// something else, printed, made the desktop's background), on keys and on the right click's menu.
internal sealed partial class PhotoScene
{
    // The filmstrip's small pictures, a budget of their own so the big ones never push them out
    private const long THUMB_BUDGET = 96L * 1024 * 1024;
    private static readonly PhotoFit ThumbFit = new(128, 128, 0);

    private PhotoStrip strip = null!;
    private PhotoOverlay overlay = null!;
    private PhotoCache<PhotoCacheKey, PhotoTexture> thumbs = null!;
    private readonly PhotoFolderWatch watch = new();
    private readonly List<string> rewritten = [];
    private readonly HashSet<string> deletingPaths = new(PhotoFolder.PathComparer);
    private readonly ConcurrentQueue<(string Path, string? Problem)> deletedResults = new();

    // What other threads have to say (a copy done, a shell verb that failed), said on this one
    private readonly ConcurrentQueue<string> toSay = new();

    private bool infoShown;
    private float slideshowIn = -1.0f;
    private bool slideshowMadeFullscreen;

    private void BuildExtras()
    {
        overlay = room.Add(new PhotoOverlay { Fill = UIFill.Both });
        strip = module.AddComponent(new PhotoStrip
        {
            Anchor = Origin.Bottom,
            Fill = UIFill.Horizontal,
            Size = new Vector2(0.0f, PhotoStrip.HEIGHT),
            OnPick = index =>
            {
                if (folder?.Go(index) == true)
                    Walked();
            },
            OnWalk = Walk,
            Thumb = ThumbOf
        });
        thumbs = new PhotoCache<PhotoCacheKey, PhotoTexture>(THUMB_BUDGET, texture => texture.Bytes, PhotoCacheKeyComparer.Instance)
        {
            Evicted = (_, texture) => Retire(texture)
        };
        watch.Changed = () => Horizon.Engine.GameEngine.Instance?.WindowManager.Wake();
        view.OnContextMenu = ShowMenu;
        infoShown = settings.PhotosInfo;
        PlaceChrome();
    }

    private Texture? ThumbOf(int index) =>
        folder is { } here && index >= 0 && index < here.Count && thumbs.TryGet(ThumbKey(here.Files[index]), out PhotoTexture? small) ? small.Texture : null;

    private static PhotoCacheKey ThumbKey(string path) => new(path, PhotoQuality.Thumb);

    /// <summary>Where the bars are: the title bar and the strip shown or not, the room the picture has between them.</summary>
    private void PlaceChrome()
    {
        bool stripShown = settings.PhotosFilmstrip && !fullscreen && (folder?.Count ?? 0) > 1;
        strip.Visible = stripShown;
        title.Visible = !fullscreen;
        room.Padding = new UIEdges(0, fullscreen ? 0 : TITLE_HEIGHT, 0, stripShown ? PhotoStrip.HEIGHT : 0);
        overlay.BottomInset = 0.0f;
    }

    /// <summary>The small pictures the strip would show, after everything the picture shown and its neighbours want.</summary>
    private void WantThumbs(List<PhotoJob> jobs)
    {
        if (folder is null || !strip.Visible && !settings.PhotosFilmstrip)
            return;
        strip.Current = folder.Index;
        strip.Count = folder.Count;
        var (first, last) = strip.InSight;
        // Out from the middle, the ones nearest the picture first
        for (int distance = 0; distance <= Math.Max(folder.Index - first, last - folder.Index); distance++)
        {
            foreach (int index in (ReadOnlySpan<int>)[folder.Index + distance, folder.Index - distance])
            {
                if (index < first || index > last || distance == 0 && index != folder.Index)
                    continue;
                string path = folder.Files[index];
                PhotoCacheKey key = ThumbKey(path);
                wanted.Add(key);
                if (!problems.ContainsKey(path) && !Had(key) && !thumbs.Contains(key))
                    jobs.Add(new PhotoJob(path, PhotoQuality.Thumb, ThumbFit));
                if (distance == 0)
                    break;
            }
        }
    }

    /// <summary>After a walk or a pick: decode for the picture walked to, say where it is, a slideshow's clock started again.</summary>
    private void Walked()
    {
        askedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Want();
        UpdateTitle();
        if (slideshowIn >= 0.0f)
            slideshowIn = settings.PhotosSlideshowSeconds;
    }

    private void UpdateExtras(float dt)
    {
        // The keys are the picture's again once a dialog or the menu is gone (a click on the title bar took them too)
        if (!view.IsFocused && module.Dialog is null && !MenuShowing())
            view.Focus();

        while (toSay.TryDequeue(out string? words))
            overlay.Say(words);
        if (overlay.Saying)
            Engine.WindowManager.RequestTickIn(0.25f);

        TakeDeleted();
        UpdateDecodeRetries();

        // The folder as it changes on the disk
        rewritten.Clear();
        if (folder is not null && watch.Apply(folder, rewritten))
        {
            for (int i = 0; i < rewritten.Count; i++)
            {
                string path = rewritten[i];
                textures.Remove(Key(path, PhotoQuality.Full));
                textures.Remove(Key(path, PhotoQuality.Fit));
                thumbs.Remove(ThumbKey(path));
                knownFullBytes.Remove(path);
                decodeRetries.Remove(path);
                problems.Remove(path);
                framesTried.Remove(path);
                InvalidateHeldFor(path);
                if (PhotoFolder.PathComparer.Equals(path, animatedPath))
                    StopAnimation();
                if (PhotoFolder.PathComparer.Equals(path, shownPath))
                {
                    shownPath = null;
                    infoFor = null;
                    view.ImagePath = null;
                }
            }
            var validPaths = new HashSet<string>(folder.Files, PhotoFolder.PathComparer);
            textures.Keep(key => validPaths.Contains(key.Path) && PhotoBudget.ShouldKeepTexture(key, textures.Contains));
            thumbs.Keep(key => validPaths.Contains(key.Path));
            if (folder.Current is null)
            {
                StopAnimation();
                view.Picture = null;
                view.ImagePath = null;
                shownPath = null;
                infoFor = null;
            }
            PlaceChrome();
            Want();
            UpdateTitle();
        }

        SyncHdrDisplay();

        // The slideshow, round to the first after the last
        if (slideshowIn >= 0.0f && folder is not null)
        {
            slideshowIn -= dt;
            if (slideshowIn <= 0.0f)
            {
                if (!folder.Step(1))
                    folder.First();
                Walked();
                slideshowIn = settings.PhotosSlideshowSeconds;
            }
            Engine.WindowManager.RequestTickIn(MathF.Max(0.05f, slideshowIn));
        }

        UpdateInfo();
    }

    // The information's lines for the picture shown, when it's asked for
    private (string Path, PhotoFacts? Facts, int Position, int Count)? infoFor;

    private void UpdateInfo()
    {
        if (!infoShown || folder?.Current is not { } current)
        {
            if (overlay.Lines.Count > 0)
                overlay.Lines = [];
            infoFor = null;
            return;
        }

        PhotoTexture? best = textures.TryGet(Key(current, PhotoQuality.Full), out PhotoTexture? full) ? full
            : textures.TryGet(Key(current, PhotoQuality.Fit), out PhotoTexture? quick) ? quick : null;
        var place = folder.Place;
        var nextKey = (current, best?.Facts, place.Position, place.Of);
        if (infoFor is { } prev
            && PhotoFolder.PathComparer.Equals(prev.Path, nextKey.current)
            && Equals(prev.Facts, nextKey.Facts)
            && prev.Position == nextKey.Position
            && prev.Count == nextKey.Of)
            return;

        infoFor = nextKey;
        overlay.Lines = InfoLines(current, best?.Facts, place);
    }

    /// <summary>What the information says of a picture: its name, its size and kind, when it was taken, with what, where it is in the folder.</summary>
    internal static string[] InfoLines(string path, PhotoFacts? facts, (int Position, int Of) place)
    {
        List<string> lines = [Path.GetFileName(path)];
        long bytes = 0;
        DateTime written = default;
        try
        {
            var file = new FileInfo(path);
            bytes = file.Length;
            written = file.LastWriteTime;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        string size = bytes >= 1024 * 1024 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.0} MB") : $"{Math.Max(1, bytes / 1024)} KB";
        if (facts is not null)
        {
            double megapixels = facts.Width * (double)facts.Height / 1_000_000.0;
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"{facts.Width} × {facts.Height}  ({megapixels:0.#} MP)  ·  {facts.Format}  ·  {size}"));
            if (facts.Frames > 1)
                lines.Add(HexText.Get("photos_viewer.frames", ("count", facts.Frames.ToString(CultureInfo.InvariantCulture))));
            if (facts.Taken is { } taken)
                lines.Add(HexText.Get("photos_viewer.taken", ("date", taken.ToString("d MMM yyyy  HH:mm", CultureInfo.InvariantCulture))));
            if (facts.Camera is { Length: > 0 } camera)
                lines.Add(camera);
        }
        else
        {
            lines.Add(size);
        }
        if (written != default)
            lines.Add(HexText.Get("photos_viewer.modified", ("date", written.ToString("d MMM yyyy  HH:mm", CultureInfo.InvariantCulture))));
        lines.Add(HexText.Get("photos_viewer.place", ("position", place.Position.ToString(CultureInfo.InvariantCulture)), ("count", place.Of.ToString(CultureInfo.InvariantCulture))));
        return [.. lines];
    }

    private void ToggleInfo()
    {
        infoShown = !infoShown;
        infoFor = null;
        Engine.WindowManager.NoteChange();
    }

    private void ToggleSlideshow()
    {
        if (slideshowIn >= 0.0f)
        {
            StopSlideshow();
            return;
        }
        if (folder is not { Count: > 1 })
            return;
        slideshowIn = settings.PhotosSlideshowSeconds;
        slideshowMadeFullscreen = !fullscreen;
        if (!fullscreen)
            SetFullscreen(true);
        overlay.Say(HexText.Get("photos_viewer.slideshow_on"));
    }

    private void StopSlideshow()
    {
        slideshowIn = -1.0f;
        if (slideshowMadeFullscreen && fullscreen)
            SetFullscreen(false);
        slideshowMadeFullscreen = false;
    }

    // The picture's whole pixels as a PNG on the clipboard, decoded again off this thread (the textures are the GPU's)
    private void CopyPicture()
    {
        if (folder?.Current is not { } path)
            return;
        _ = Task.Run(() =>
        {
            string words;
            try
            {
                if (PhotoDecoder.TryDecode(path, PhotoFit.Whole(16384), out PhotoDecoded? decoded, out string? problem) && decoded is not null
                    && ClipboardPicture.WritePng(ImageFile.EncodePng(decoded.Pixels.Rgba, decoded.Pixels.Width, decoded.Pixels.Height)))
                    words = HexText.Get("photos_viewer.copied");
                else
                    words = HexText.Get("photos_viewer.not_copied", ("problem", problem ?? string.Empty));
            }
            catch (Exception e)
            {
                words = HexText.Get("photos_viewer.not_copied", ("problem", e.Message));
            }
            toSay.Enqueue(words);
            Horizon.Engine.GameEngine.Instance?.WindowManager.Wake();
        });
    }

    private void CopyPath()
    {
        if (folder?.Current is not { } path)
            return;
        UIClipboard.Copy(path);
        overlay.Say(HexText.Get("photos_viewer.copied_path"));
    }

    /// <summary>The picture to the recycle bin, asked about first when the settings say so.</summary>
    private void Delete()
    {
        if (folder?.Current is not { } path)
            return;
        if (!settings.PhotosConfirmDelete)
        {
            DeleteNow(path);
            return;
        }

        Log.Info($"[Photos] Asking before {Path.GetFileName(path)} goes to the recycle bin.");
        UIDialog.Show(module, HexText.Get("photos_viewer.delete_title"),
            HexText.Get("photos_viewer.delete_message", ("name", Path.GetFileName(path))),
            new DialogChoice(HexText.Get("photos_viewer.delete"), () => DeleteNow(path), Risky: true),
            new DialogChoice(HexText.Get("photos_viewer.cancel")));
    }

    private void DeleteNow(string path)
    {
        if (!deletingPaths.Add(path))
            return;

        if (PhotoFolder.PathComparer.Equals(path, shownPath))
        {
            shownPath = null;
            infoFor = null;
            view.ImagePath = null;
        }

        Action<string> discard = Discard;
        _ = Task.Run(() =>
        {
            string? problem = null;
            try
            {
                discard(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problem = e.Message;
            }
            deletedResults.Enqueue((path, problem));
            GameEngine.Instance?.WindowManager.Wake();
        });
    }

    private void TakeDeleted()
    {
        while (deletedResults.TryDequeue(out var result))
        {
            string path = result.Path;
            deletingPaths.Remove(path);
            if (result.Problem is not null)
            {
                overlay.Say(HexText.Get("photos_viewer.not_deleted", ("problem", result.Problem)));
                continue;
            }

            Log.Info($"[Photos] {path} went to the recycle bin.");
            textures.Remove(Key(path, PhotoQuality.Full));
            textures.Remove(Key(path, PhotoQuality.Fit));
            thumbs.Remove(ThumbKey(path));
            knownFullBytes.Remove(path);
            decodeRetries.Remove(path);
            problems.Remove(path);
            framesTried.Remove(path);
            InvalidateHeldFor(path);
            if (PhotoFolder.PathComparer.Equals(path, animatedPath))
                StopAnimation();
            if (folder is null || !folder.Removed(path))
                continue;
            overlay.Say(HexText.Get("photos_viewer.deleted", ("name", Path.GetFileName(path))));
            if (PhotoFolder.PathComparer.Equals(path, shownPath))
            {
                shownPath = null;
                infoFor = null;
                view.ImagePath = null;
            }
            if (folder.Current is null)
            {
                // The last picture of the folder went, nothing left to show
                view.Picture = null;
                view.ImagePath = null;
                Leave();
                return;
            }
            PlaceChrome();
            Walked();
        }
    }

    private void SyncHdrDisplay()
    {
        if (view.Inspector.Source is null)
            return;
        var display = Horizon.Core.WindowManager.DisplayColor;
        view.Inspector.DisplayHeadroom = settings.Hdr == "off" ? 1.0f : MathF.Max(1.0f, display.EffectiveHeadroom);
        view.Inspector.SdrWhiteNits = display.SdrWhiteNits;
    }

    // A shell verb on the picture, said when it went wrong
    private void Shell(Func<string, string?> verb, string? done = null)
    {
        if (folder?.Current is not { } path || !OperatingSystem.IsWindows())
            return;
        HexShellActions.RunWindows(() => verb(path), problem =>
        {
            if (problem is not null)
                toSay.Enqueue(HexText.Get("photos_viewer.shell_failed", ("problem", problem)));
            else if (done is not null)
                toSay.Enqueue(done);
            Horizon.Engine.GameEngine.Instance?.WindowManager.Wake();
        });
    }

    private void OpenWith()
    {
        if (OperatingSystem.IsWindows())
            Shell(PhotoShell.OpenWith);
    }

    private void Print()
    {
        if (OperatingSystem.IsWindows() && folder?.Current is { } shown && HexShellActions.HasVerb(Path.GetExtension(shown), "print"))
            Shell(PhotoShell.Print);
    }

    private void Reveal()
    {
        if (folder?.Current is not { } path)
            return;
        if (OperatingSystem.IsWindows())
        {
            Shell(static p => HexShellActions.Reveal(p));
            return;
        }
        _ = Task.Run(() =>
        {
            string? problem;
            try
            {
                problem = HexShellActions.Reveal(path);
            }
            catch (Exception e)
            {
                problem = e.Message;
            }
            if (problem is not null)
            {
                toSay.Enqueue(problem);
                GameEngine.Instance?.WindowManager.Wake();
            }
        });
    }

    private void Wallpaper()
    {
        if (OperatingSystem.IsWindows())
            Shell(HexShellActions.Wallpaper, HexText.Get("photos_viewer.wallpaper_set"));
    }

    /// <summary>The keys of what's done with the picture, the viewer's own walking and zooming aside. True when taken.</summary>
    private bool ActionKey(in UIKeyPress press)
    {
        switch (press.Key)
        {
            case InputKey.C when press.Control && press.Shift:
                CopyPath();
                return true;
            case InputKey.C when press.Control:
                CopyPicture();
                return true;
            case InputKey.Delete:
                Delete();
                return true;
            case InputKey.I when !press.Control && !press.Alt && !press.Shift:
                ToggleInfo();
                return true;
            case InputKey.I when press.Shift && !press.Control && !press.Alt && view.HdrControlsShown:
                return false;
            case InputKey.F5:
                ToggleSlideshow();
                return true;
            case InputKey.E when press.Control:
                Reveal();
                return true;
            case InputKey.P when press.Control:
                Print();
                return true;
            default:
                return false;
        }
    }

    private void ShowMenu(Vector2 point)
    {
        var menu = new Menu("photo");
        menu.Add(HexText.Get("photos_viewer.menu_copy"), CopyPicture, "Ctrl+C", "copy");
        menu.Add(HexText.Get("photos_viewer.menu_copy_path"), CopyPath, "Ctrl+Shift+C");
        menu.AddSeparator();
        menu.Add(HexText.Get("photos_viewer.menu_reveal"), Reveal, "Ctrl+E", "folder-opened");
        if (OperatingSystem.IsWindows())
        {
            menu.Add(HexText.Get("photos_viewer.menu_open_with"), OpenWith);
            // Only where Windows can print the kind (Print Pictures for JPEG and PNG, nothing for a RAW without its app)
            if (folder?.Current is { } shown && HexShellActions.HasVerb(Path.GetExtension(shown), "print"))
                menu.Add(HexText.Get("photos_viewer.menu_print"), Print, "Ctrl+P");
            menu.Add(HexText.Get("photos_viewer.menu_wallpaper"), Wallpaper);
        }
        menu.AddSeparator();
        menu.Add(HexText.Get("photos_viewer.menu_rotate"), () => view.Turn(clockwise: true), "R");
        menu.Add(HexText.Get("photos_viewer.menu_info"), ToggleInfo, "I");
        if (view.HdrControlsShown)
            menu.Add("HDR Inspector", () => { view.HdrInspectorOpen = !view.HdrInspectorOpen; Engine.WindowManager.NoteChange(); }, "Shift+I");
        menu.Add(HexText.Get("photos_viewer.menu_slideshow"), ToggleSlideshow, "F5");
        menu.Add(HexText.Get("photos_viewer.menu_fullscreen"), () => SetFullscreen(!fullscreen), "F11");
        menu.AddSeparator();
        menu.Add(HexText.Get("photos_viewer.menu_delete"), Delete, "Del", "trash", destructive: true);
        ContextMenu.Show(module, point, menu);
    }

    private bool MenuShowing() => module.ActivePopup is ContextMenu { Showing: not null };

    private void StopExtras() => watch.Dispose();
}
