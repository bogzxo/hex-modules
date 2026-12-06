using System.Collections.Concurrent;

using Hex.Core.Photos;

using Horizon.Logging;

namespace Hex.Photos;

internal sealed partial class PhotoScene
{
    // The folder read off the disk on the pool, arranged into the list on this thread
    private readonly ConcurrentQueue<(string Folder, List<string> Files)> scanned = new();

    // Decodes done and on their way to being textures, not to be asked for again meanwhile
    private readonly HashSet<PhotoCacheKey> uploading = new(PhotoCacheKeyComparer.Instance);

    // Decodes held back until the picture asked for is up, see TakeDecoded
    private readonly List<(PhotoJob Job, PhotoDecoded Decoded)> held = [];

    // A picture opened (from the command line or the pipe) and not up yet: nothing else is decoded or made a texture meanwhile
    private bool opening;
    private bool settingsWatched;

    // Whether a key has a texture, or one on its way
    private bool Had(PhotoCacheKey key) => textures.Contains(key) || uploading.Contains(key);

    private void ClearHeld()
    {
        for (int i = 0; i < held.Count; i++)
        {
            var (job, _) = held[i];
            uploading.Remove(Key(job.Path, job.Quality));
        }
        held.Clear();
    }

    private void InvalidateHeldFor(string path)
    {
        for (int i = held.Count - 1; i >= 0; i--)
        {
            var (job, _) = held[i];
            if (PhotoFolder.PathComparer.Equals(job.Path, path))
            {
                uploading.Remove(Key(job.Path, job.Quality));
                held.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Says to the loader what to decode now, in order: the picture shown as a quick look (unless it's had all of it
    /// already), all of it, then the neighbours whole, so a walk to one is a texture swapped. The textures of anything
    /// else are let go of, the cache's budget letting go of the neighbours of a folder of huge ones first.
    /// </summary>
    private void Want()
    {
        wanted.Clear();
        if (folder?.Current is not { } current)
        {
            loader.Clear();
            textures.Keep(_ => false);
            return;
        }

        List<PhotoJob> jobs = [];
        PhotoFit whole = PhotoFit.Whole(MaxSide);
        // The first picture's first look was asked for before there was a window, at the screen's size: the same job,
        // or it would be thrown away and decoded again for a few pixels' difference
        PhotoFit quick = !firstShown && options.FirstFit is { } first && PhotoFolder.PathComparer.Equals(current, Path.GetFullPath(options.Picture)) ? first : WindowFit();
        PhotoCacheKey currentFull = Key(current, PhotoQuality.Full);
        PhotoCacheKey currentQuick = Key(current, PhotoQuality.Fit);
        wanted.Add(currentFull);
        wanted.Add(currentQuick);
        if (!problems.ContainsKey(current) && !Had(currentFull))
        {
            if (!Had(currentQuick))
                jobs.Add(new PhotoJob(current, PhotoQuality.Fit, quick));
            jobs.Add(new PhotoJob(current, PhotoQuality.Full, whole));
        }

        // Nothing but the picture asked for until it's up, its neighbours and the strip's pictures don't share the CPU with it
        bool up = !opening;
        foreach (int index in up ? folder.Around(AHEAD, BEHIND) : [])
        {
            string neighbour = folder.Files[index];
            PhotoCacheKey key = Key(neighbour, PhotoQuality.Full);
            wanted.Add(key);
            if (!problems.ContainsKey(neighbour) && !Had(key))
                jobs.Add(new PhotoJob(neighbour, PhotoQuality.Full, whole));
        }

        WantFrames(current, jobs);
        if (up)
            WantThumbs(jobs);
        loader.Want(jobs);
        // The quick look goes once its picture is had whole
        textures.Keep(key => wanted.Contains(key) && !(key.Quality == PhotoQuality.Fit && textures.Contains(new PhotoCacheKey(key.Path, PhotoQuality.Full))));
    }

    private void TakeScanned()
    {
        while (scanned.TryDequeue(out var scan))
        {
            if (folder is null || !PhotoFolder.PathComparer.Equals(folder.Folder, scan.Folder))
                continue;
            folder.Arrange(scan.Files);
            PlaceChrome();
            Want();
            UpdateTitle();
        }
    }

    private void TakeDecoded()
    {
        while (loader.TryTake(out PhotoResult? result))
        {
            PhotoJob job = result.Job;
            if (job.Quality == PhotoQuality.Frames)
            {
                TakeFrames(result);
                continue;
            }
            if (result.Decoded is not { } decoded)
            {
                // A small picture that couldn't be made is the strip's grey cell, the picture itself says why
                if (job.Quality == PhotoQuality.Thumb)
                    continue;
                problems[job.Path] = result.Problem ?? string.Empty;
                Log.Warning($"[Photos] {Path.GetFileName(job.Path)} couldn't be read, {result.Problem}");
                if (folder?.Current is { } current && PhotoFolder.PathComparer.Equals(current, job.Path))
                {
                    shownPath = current;
                    UpdateTitle();
                    BringUp();
                    if (opening)
                        Opened();
                }
                continue;
            }

            // A first look that came out whole is the whole picture, nothing more to decode for it
            if (job.Quality == PhotoQuality.Fit && decoded.Full)
                job = job with { Quality = PhotoQuality.Full };
            PhotoCacheKey key = Key(job.Path, job.Quality);
            if (!wanted.Contains(key) || !uploading.Add(key))
                continue;

            // Until the picture asked for is up, only its quick look goes to the GPU: the whole of it (a 12 MP texture and
            // its mipmaps) and the neighbours wait a tick, so the first frame with a picture comes as soon as it can
            bool first = folder?.Current is { } shownNext && PhotoFolder.PathComparer.Equals(shownNext, job.Path) && job.Quality == PhotoQuality.Fit;
            if (!first && folder?.Current is { } waiting && !problems.ContainsKey(waiting)
                && !PhotoFolder.PathComparer.Equals(shownPath, waiting) && Had(Key(waiting, PhotoQuality.Fit)))
            {
                held.Add((job, decoded));
                continue;
            }
            gpu!.Upload(job, decoded, settings.PhotosSmooth);
        }
    }

    /// <summary>The held decodes to the GPU once the picture asked for is up (or held ones nobody wants dropped).</summary>
    private void ReleaseHeld()
    {
        if (held.Count == 0)
            return;
        if (folder?.Current is { } current && !problems.ContainsKey(current) && !PhotoFolder.PathComparer.Equals(shownPath, current))
            return;
        for (int i = 0; i < held.Count; i++)
        {
            var (job, decoded) = held[i];
            PhotoCacheKey key = Key(job.Path, job.Quality);
            if (wanted.Contains(key))
                gpu!.Upload(job, decoded, settings.PhotosSmooth);
            else
                uploading.Remove(key);
        }
        held.Clear();
    }

    private void TakeTextures()
    {
        bool any = false;
        while (gpu!.Made.TryDequeue(out PhotoTexture? made))
        {
            PhotoCacheKey key = Key(made.Job.Path, made.Job.Quality);
            uploading.Remove(key);
            PhotoCache<PhotoCacheKey, PhotoTexture> into = made.Job.Quality == PhotoQuality.Thumb ? thumbs : textures;
            if (!wanted.Contains(key) || into.Contains(key))
            {
                Retire(made);
                continue;
            }
            into.Put(key, made);
            any = true;
        }
        if (any)
            Want();
    }

    /// <summary>
    /// The picture opened is up (or couldn't be read): what waited for it starts, the neighbours and the strip decoded,
    /// the folder followed, the settings file watched (once).
    /// </summary>
    private void Opened()
    {
        opening = false;
        if (folder is { } here && !PhotoFolder.PathComparer.Equals(watch.Folder, here.Folder))
            watch.Start(here.Folder);
        if (!settingsWatched)
        {
            settingsWatched = true;
            WatchSettings();
        }
        Want();
    }
}
