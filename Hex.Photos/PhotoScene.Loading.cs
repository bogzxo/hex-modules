using System.Collections.Concurrent;
using System.Diagnostics;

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

    private const int MAX_DECODE_RETRIES = 3;

    // Known full-resolution GPU byte weights per path (from decoded Facts or uploaded textures)
    private readonly Dictionary<string, long> knownFullBytes = new(PhotoFolder.PathComparer);

    // Bounded exponential backoff state for transient mid-write decode errors
    private readonly Dictionary<string, (int Attempts, long RetryAt)> decodeRetries = new(PhotoFolder.PathComparer);

    // Current priority order [current, ...neighbours] for budget checks on GPU upload completion
    private List<string> priorityOrder = [];

    // A picture opened (from the command line or the pipe) and not up yet: nothing else is decoded or made a texture meanwhile
    private bool opening;
    private bool settingsWatched;

    // Whether a key has a texture, or one on its way
    private bool Had(PhotoCacheKey key) => textures.Contains(key) || uploading.Contains(key);

    private long? CachedTextureBytes(PhotoCacheKey key) =>
        textures.TryPeek(key, out PhotoTexture? texture) ? texture.Bytes : null;

    private bool IsWaitingRetry(string path) =>
        decodeRetries.TryGetValue(path, out var retry) && retry.RetryAt > 0;

    private bool IsBlocked(string path) =>
        problems.ContainsKey(path) || IsWaitingRetry(path) || deletingPaths.Contains(path);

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
    /// already), all of it, then the neighbours within budget, so a walk to one is a texture swapped. Untouched cached
    /// entries stay in LRU until <see cref="TEXTURE_BUDGET"/> requires eviction.
    /// </summary>
    private void Want()
    {
        wanted.Clear();
        if (folder?.Current is not { } current)
        {
            priorityOrder = [];
            loader.Clear();
            textures.Keep(_ => false);
            thumbs.Keep(_ => false);
            return;
        }

        PhotoFit whole = PhotoFit.Whole(MaxSide);
        // The first picture's first look was asked for before there was a window, at the screen's size: the same job,
        // or it would be thrown away and decoded again for a few pixels' difference
        PhotoFit quick = !firstShown && options.FirstFit is { } first && PhotoFolder.PathComparer.Equals(current, Path.GetFullPath(options.Picture)) ? first : WindowFit();

        bool up = !opening;
        PhotoWantPlan plan = PhotoBudget.PlanWant(
            folder,
            TEXTURE_BUDGET,
            quick,
            whole,
            AHEAD,
            BEHIND,
            up,
            IsBlocked,
            CachedTextureBytes,
            uploading.Contains,
            path => knownFullBytes.TryGetValue(path, out long bytes) ? bytes : null);

        foreach (PhotoCacheKey key in plan.Wanted)
            wanted.Add(key);
        priorityOrder = plan.PriorityOrder;

        WantFrames(current, plan.Jobs);
        if (up)
            WantThumbs(plan.Jobs);
        loader.Want(plan.Jobs);
        // The quick look goes once its picture is had whole; untouched entries remain for genuine LRU eviction
        textures.Keep(key => PhotoBudget.ShouldKeepTexture(key, textures.Contains));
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
                if (File.Exists(job.Path))
                {
                    decodeRetries.TryGetValue(job.Path, out var retryState);
                    if (retryState.Attempts < MAX_DECODE_RETRIES)
                    {
                        int nextAttempts = retryState.Attempts + 1;
                        long delayMs = 150L << (nextAttempts - 1);
                        long retryAt = Stopwatch.GetTimestamp() + (long)(delayMs * (Stopwatch.Frequency / 1000.0));
                        decodeRetries[job.Path] = (nextAttempts, retryAt);
                        Engine.WindowManager.RequestTickIn(delayMs / 1000.0f);
                        continue;
                    }
                }

                decodeRetries.Remove(job.Path);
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

            decodeRetries.Remove(job.Path);
            problems.Remove(job.Path);
            if (job.Quality is PhotoQuality.Fit or PhotoQuality.Full)
                knownFullBytes[job.Path] = PhotoBudget.EstimateFullBytes(decoded.Facts, MaxSide);

            // A first look that came out whole is the whole picture, nothing more to decode for it
            if (job.Quality == PhotoQuality.Fit && decoded.Full)
                job = job with { Quality = PhotoQuality.Full };
            PhotoCacheKey key = Key(job.Path, job.Quality);
            if (!PhotoBudget.IsWantedKey(wanted, key) || !uploading.Add(key))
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
            if (PhotoBudget.IsWantedKey(wanted, key))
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
            if (key.Quality == PhotoQuality.Thumb)
            {
                if (!wanted.Contains(key) || thumbs.Contains(key))
                {
                    Retire(made);
                    continue;
                }
                thumbs.Put(key, made);
                any = true;
                continue;
            }

            if (key.Quality == PhotoQuality.Full)
                knownFullBytes[made.Job.Path] = made.Bytes;

            if (!PhotoBudget.IsWantedKey(wanted, key) || textures.Contains(key))
            {
                Retire(made);
                continue;
            }

            string? current = folder?.Current;
            if (!PhotoBudget.CanFitNeighbour(
                    current,
                    made.Job.Path,
                    made.Bytes,
                    priorityOrder,
                    TEXTURE_BUDGET,
                    CachedTextureBytes,
                    path => knownFullBytes.TryGetValue(path, out long bytes) ? bytes : null))
            {
                Retire(made);
                continue;
            }

            if (key.Quality == PhotoQuality.Full)
                textures.Remove(Key(made.Job.Path, PhotoQuality.Fit));

            if (current is not null && !PhotoFolder.PathComparer.Equals(current, made.Job.Path))
            {
                textures.TryGet(Key(current, PhotoQuality.Full), out _);
                textures.TryGet(Key(current, PhotoQuality.Fit), out _);
            }

            textures.Put(key, made);
            any = true;
        }
        if (any)
            Want();
    }

    private void UpdateDecodeRetries()
    {
        if (decodeRetries.Count == 0)
            return;

        long now = Stopwatch.GetTimestamp();
        bool retryReady = false;
        float soonestSeconds = float.MaxValue;
        foreach (var (path, entry) in decodeRetries.ToArray())
        {
            if (entry.RetryAt <= 0)
                continue;
            if (now >= entry.RetryAt)
            {
                decodeRetries[path] = (entry.Attempts, 0);
                problems.Remove(path);
                retryReady = true;
            }
            else
            {
                float waitSec = (float)((entry.RetryAt - now) / (double)Stopwatch.Frequency);
                if (waitSec < soonestSeconds)
                    soonestSeconds = waitSec;
            }
        }
        if (retryReady)
            Want();
        if (soonestSeconds < float.MaxValue)
            Engine.WindowManager.RequestTickIn(Math.Max(0.02f, soonestSeconds));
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
