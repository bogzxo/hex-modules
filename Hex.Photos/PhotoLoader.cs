using System.Collections.Concurrent;

using Hex.Core.Photos;

namespace Hex.Photos;

/// <summary>How much of a picture a decode is for: the window's size (the first look, and the neighbours), or all of it.</summary>
internal enum PhotoQuality
{
    Fit,
    Full,
    // The filmstrip's, the picture the file keeps of itself when it has one big enough
    Thumb,
    // Every frame of an animated GIF or WebP, played once the still is up
    Frames
}

/// <summary>One decode asked for: which picture, how big, and which of the two it is.</summary>
internal readonly record struct PhotoJob(string Path, PhotoQuality Quality, PhotoFit Fit);

/// <summary>What a decode came to, the pixels or what went wrong.</summary>
internal sealed record PhotoResult(PhotoJob Job, PhotoDecoded? Decoded, string? Problem, PhotoAnimation? Animation = null);

/// <summary>
/// The pictures decoded off the simulation thread, by a couple of threads of its own, in the order the scene wants them:
/// the picture shown at the window's size first, then all of it, then its neighbours. The scene says what it wants anew
/// whenever that changes (<see cref="Want"/>); what's being decoded and no longer wanted is cancelled between WIC's steps,
/// what's waiting and no longer wanted is never started. Results wait in <see cref="Done"/> for the simulation thread.
/// </summary>
internal sealed class PhotoLoader : IDisposable
{
    /// <summary>The most an animation's frames may weigh before it's shown still, its first frame.</summary>
    public const long FRAMES_CAP = 256L * 1024 * 1024;

    private readonly Lock gate = new();
    private readonly List<PhotoJob> waiting = [];
    private readonly Dictionary<PhotoJob, CancellationTokenSource> running = [];
    private readonly SemaphoreSlim signal = new(0);
    private readonly CancellationTokenSource stop = new();
    private readonly Thread[] workers;
    private int disposed;

    /// <summary>What's been decoded, for the simulation thread, taken with <see cref="TryTake"/>.</summary>
    public ConcurrentQueue<PhotoResult> Done { get; } = new();

    // Jobs whose results wait in Done, not decoded again when they're asked for before they're taken
    private readonly HashSet<PhotoJob> finished = [];

    /// <summary>The next result, its job free to be asked for again from now on.</summary>
    public bool TryTake([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PhotoResult? result)
    {
        if (!Done.TryDequeue(out result))
            return false;
        lock (gate)
            finished.Remove(result.Job);
        return true;
    }

    /// <summary>Told on a worker's thread as a result comes in, to wake the program.</summary>
    public Action? Ready { get; set; }

    public PhotoLoader(int threads = 2)
    {
        workers = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            workers[i] = new Thread(Work) { IsBackground = true, Name = $"Hex Photos decode {i + 1}", Priority = ThreadPriority.AboveNormal };
            workers[i].Start();
        }
    }

    /// <summary>
    /// What's wanted now, in order. Waiting jobs not among them are dropped and running ones cancelled; a running job
    /// that's still wanted goes on.
    /// </summary>
    public void Want(IReadOnlyList<PhotoJob> jobs)
    {
        int releaseCount = 0;
        lock (gate)
        {
            if (disposed != 0)
                return;

            foreach (var (job, cancel) in running)
                if (!Contains(jobs, job))
                    cancel.Cancel();

            waiting.Clear();
            for (int i = 0; i < jobs.Count; i++)
            {
                PhotoJob job = jobs[i];
                if (!running.ContainsKey(job) && !waiting.Contains(job) && !finished.Contains(job))
                    waiting.Add(job);
            }

            releaseCount = Math.Min(waiting.Count, workers.Length);
            for (int i = 0; i < releaseCount; i++)
                signal.Release();
        }
    }

    /// <summary>Nothing wanted, everything running cancelled and queued results cleared (the window hidden).</summary>
    public void Clear()
    {
        Want([]);
        while (Done.TryDequeue(out _)) { }
        lock (gate)
            finished.Clear();
    }

    private static bool Contains(IReadOnlyList<PhotoJob> jobs, PhotoJob job)
    {
        for (int i = 0; i < jobs.Count; i++)
            if (jobs[i] == job)
                return true;
        return false;
    }

    private void Work()
    {
        while (Volatile.Read(ref disposed) == 0 && !stop.IsCancellationRequested)
        {
            try
            {
                signal.Wait(stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            while (Next() is { } next)
            {
                var (job, cancel) = next;
                PhotoResult? result = null;
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    if (job.Quality == PhotoQuality.Frames)
                    {
                        // No frames (too heavy, not animated after all) is a result too, the still stays and nobody asks again
                        PhotoAnimation? animation = PhotoDecoder.Frames(job.Path, job.Fit, FRAMES_CAP, cancel.Token);
                        result = new PhotoResult(job, null, null, animation);
                        Horizon.Logging.Log.Info($"[Photos] {Path.GetFileName(job.Path)} frames: {animation?.Frames.Count ?? 0} in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms.");
                    }
                    else
                    {
                        PhotoDecoded? decoded = job.Quality == PhotoQuality.Thumb ? Thumbnail(job) : null;
                        string? problem = null;
                        if (decoded is null && !PhotoDecoder.TryDecode(job.Path, job.Fit, out decoded, out problem, cancel.Token))
                            decoded = null;
                        result = new PhotoResult(job, decoded, decoded is null ? problem : null);
                        if (decoded is not null)
                            Horizon.Logging.Log.Info($"[Photos] {Path.GetFileName(job.Path)} decoded ({job.Quality}) at {decoded.Pixels.Width}x{decoded.Pixels.Height} in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms.");
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e)
                {
                    // Whatever a codec throws, the picture is one that couldn't be read, the thread goes on
                    result = new PhotoResult(job, null, e.Message);
                }
                finally
                {
                    lock (gate)
                        running.Remove(job);
                    cancel.Dispose();
                }

                if (result is not null && Volatile.Read(ref disposed) == 0 && !stop.IsCancellationRequested)
                {
                    lock (gate)
                        finished.Add(result.Job);
                    Done.Enqueue(result);
                    Tell();
                }
            }
        }
    }

    // The picture a camera kept inside the file, when it's at least half as big as the strip's cell, a decode otherwise
    private static PhotoDecoded? Thumbnail(PhotoJob job)
    {
        if (PhotoDecoder.Thumbnail(job.Path) is not { } kept || Math.Max(kept.Width, kept.Height) < Math.Max(job.Fit.Width, job.Fit.Height) / 2)
            return null;
        var (width, height) = job.Fit.For(kept.Width, kept.Height);
        PhotoPixels small = PhotoScale.Down(kept, width, height);
        return new PhotoDecoded(small, new PhotoFacts(small.Width, small.Height, PhotoKinds.Label(job.Path)));
    }

    private (PhotoJob Job, CancellationTokenSource Cancel)? Next()
    {
        lock (gate)
        {
            if (waiting.Count == 0 || disposed != 0 || stop.IsCancellationRequested)
                return null;
            PhotoJob job = waiting[0];
            waiting.RemoveAt(0);
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            running[job] = cancel;
            return (job, cancel);
        }
    }

    // Ready told on a worker, never once the loader is let go of, and nothing it throws (a waiter that's gone) out of the thread
    private void Tell()
    {
        if (Volatile.Read(ref disposed) != 0 || stop.IsCancellationRequested || Ready is not { } ready)
            return;
        try
        {
            ready();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>How long Dispose waits for a decode under way to see it's cancelled (WIC checks between its steps).</summary>
    private const int STOP_WAIT_MS = 5000;

    /// <summary>
    /// Everything cancelled, and the workers waited for, so once this returns no decode runs and nobody is told of one
    /// (<see cref="Ready"/>): a caller may let go of what Ready touches straight after.
    /// </summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed != 0)
                return;
            disposed = 1;
            waiting.Clear();
            finished.Clear();
            foreach (var cancel in running.Values)
                cancel.Cancel();
        }

        stop.Cancel();
        Ready = null;
        while (Done.TryDequeue(out _)) { }

        bool allStopped = true;
        // Not from a worker itself (a Ready that disposed it), which would wait on its own thread
        foreach (Thread worker in workers)
        {
            if (worker != Thread.CurrentThread && worker.IsAlive && !worker.Join(STOP_WAIT_MS))
                allStopped = false;
        }

        if (allStopped)
        {
            signal.Dispose();
            stop.Dispose();
        }
    }
}
