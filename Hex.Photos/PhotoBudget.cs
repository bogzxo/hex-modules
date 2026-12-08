using Hex.Core.Photos;

namespace Hex.Photos;

internal readonly record struct PhotoCacheKey(string Path, PhotoQuality Quality);

internal sealed class PhotoCacheKeyComparer : IEqualityComparer<PhotoCacheKey>
{
    public static readonly PhotoCacheKeyComparer Instance = new();

    public bool Equals(PhotoCacheKey x, PhotoCacheKey y) =>
        x.Quality == y.Quality && PhotoFolder.PathComparer.Equals(x.Path, y.Path);

    public int GetHashCode(PhotoCacheKey obj) =>
        HashCode.Combine(PhotoFolder.PathComparer.GetHashCode(obj.Path), obj.Quality);
}

internal readonly record struct PhotoWantPlan(
    HashSet<PhotoCacheKey> Wanted,
    List<PhotoJob> Jobs,
    List<string> PriorityOrder);

/// <summary>
/// Pure prefetch and GPU-budget planning for <see cref="PhotoScene"/>: keeps the shown picture within
/// <c>TEXTURE_BUDGET</c>, skips redundant <see cref="PhotoQuality.Full"/> decodes when <see cref="PhotoQuality.Fit"/>
/// already decoded native resolution, falls back to <see cref="PhotoQuality.Fit"/> for neighbours whose full textures
/// would exceed the budget (preventing decode-upload-evict thrashing on 50+ MP folders), and preserves genuine LRU.
/// </summary>
internal static class PhotoBudget
{
    public static long EstimateTextureBytes(int width, int height) =>
        width <= 0 || height <= 0 ? 0 : (long)width * height * 4 * 4 / 3;

    public static long EstimateFullBytes(PhotoFacts facts, int maxSide)
    {
        var (width, height) = PhotoFit.Whole(maxSide).For(facts.Width, facts.Height);
        return EstimateTextureBytes(width, height);
    }

    public static long EstimateFitBytes(PhotoFit quick) =>
        EstimateTextureBytes(Math.Max(64, quick.Width), Math.Max(64, quick.Height));

    /// <summary>
    /// Cache pruning predicate that removes <see cref="PhotoQuality.Fit"/> entries once <see cref="PhotoQuality.Full"/>
    /// is cached for the same path, while keeping untouched LRU entries instead of discarding everything outside the
    /// immediate prefetch window.
    /// </summary>
    public static bool ShouldKeepTexture(PhotoCacheKey key, Func<PhotoCacheKey, bool> contains) =>
        !(key.Quality == PhotoQuality.Fit && contains(new PhotoCacheKey(key.Path, PhotoQuality.Full)));

    /// <summary>
    /// Whether <paramref name="key"/> is wanted either directly or as a small-image <see cref="PhotoQuality.Fit"/>
    /// promotion to <see cref="PhotoQuality.Full"/>.
    /// </summary>
    public static bool IsWantedKey(IReadOnlySet<PhotoCacheKey> wanted, PhotoCacheKey key) =>
        wanted.Contains(key) || (key.Quality == PhotoQuality.Full && wanted.Contains(new PhotoCacheKey(key.Path, PhotoQuality.Fit)));

    public static PhotoWantPlan PlanWant(
        PhotoFolder? folder,
        long budget,
        PhotoFit quick,
        PhotoFit whole,
        int ahead,
        int behind,
        bool includeNeighbours,
        Func<string, bool> isBlocked,
        Func<PhotoCacheKey, long?> cachedBytes,
        Func<PhotoCacheKey, bool> isUploading,
        Func<string, long?> knownFullBytes)
    {
        var wanted = new HashSet<PhotoCacheKey>(PhotoCacheKeyComparer.Instance);
        var jobs = new List<PhotoJob>();
        var priorityOrder = new List<string>();

        if (folder?.Current is not { } current)
            return new PhotoWantPlan(wanted, jobs, priorityOrder);

        priorityOrder.Add(current);
        PhotoCacheKey currentFull = new(current, PhotoQuality.Full);
        PhotoCacheKey currentQuick = new(current, PhotoQuality.Fit);
        wanted.Add(currentFull);
        wanted.Add(currentQuick);

        bool haveCurrentFull = cachedBytes(currentFull) is not null || isUploading(currentFull);
        bool haveCurrentQuick = cachedBytes(currentQuick) is not null || isUploading(currentQuick);
        if (!isBlocked(current) && !haveCurrentFull)
        {
            if (!haveCurrentQuick)
                jobs.Add(new PhotoJob(current, PhotoQuality.Fit, quick));
            else
                jobs.Add(new PhotoJob(current, PhotoQuality.Full, whole));
        }

        long budgetUsed = cachedBytes(currentFull)
            ?? knownFullBytes(current)
            ?? cachedBytes(currentQuick)
            ?? 0;

        if (!includeNeighbours || budgetUsed >= budget)
            return new PhotoWantPlan(wanted, jobs, priorityOrder);

        foreach (int index in folder.Around(ahead, behind))
        {
            string neighbour = folder.Files[index];
            if (isBlocked(neighbour))
                continue;

            PhotoCacheKey neighbourFull = new(neighbour, PhotoQuality.Full);
            PhotoCacheKey neighbourQuick = new(neighbour, PhotoQuality.Fit);
            bool haveFull = cachedBytes(neighbourFull) is not null || isUploading(neighbourFull);
            if (haveFull)
            {
                long fullCost = cachedBytes(neighbourFull) ?? knownFullBytes(neighbour) ?? EstimateFitBytes(quick);
                if (budgetUsed + fullCost <= budget)
                {
                    budgetUsed += fullCost;
                    wanted.Add(neighbourFull);
                    priorityOrder.Add(neighbour);
                }
                continue;
            }

            if (knownFullBytes(neighbour) is { } knownBytes && budgetUsed + knownBytes <= budget)
            {
                budgetUsed += knownBytes;
                wanted.Add(neighbourFull);
                wanted.Add(neighbourQuick);
                priorityOrder.Add(neighbour);
                jobs.Add(new PhotoJob(neighbour, PhotoQuality.Full, whole));
                continue;
            }

            long fitCost = cachedBytes(neighbourQuick) ?? EstimateFitBytes(quick);
            if (budgetUsed + fitCost <= budget)
            {
                budgetUsed += fitCost;
                wanted.Add(neighbourQuick);
                priorityOrder.Add(neighbour);
                if (cachedBytes(neighbourQuick) is null && !isUploading(neighbourQuick))
                    jobs.Add(new PhotoJob(neighbour, PhotoQuality.Fit, quick));
            }
        }

        return new PhotoWantPlan(wanted, jobs, priorityOrder);
    }

    /// <summary>
    /// Ensures a newly uploaded neighbour texture will not exceed <paramref name="budget"/> alongside the current
    /// picture and any higher-priority neighbours already cached, preventing eviction thrash loops.
    /// </summary>
    public static bool CanFitNeighbour(
        string? current,
        string candidatePath,
        long candidateBytes,
        IReadOnlyList<string> priorityOrder,
        long budget,
        Func<PhotoCacheKey, long?> cachedBytes,
        Func<string, long?> knownFullBytes)
    {
        if (current is not null && PhotoFolder.PathComparer.Equals(current, candidatePath))
            return true;

        long reserved = 0;
        if (current is not null)
        {
            long? curFull = cachedBytes(new PhotoCacheKey(current, PhotoQuality.Full));
            long? curQuick = cachedBytes(new PhotoCacheKey(current, PhotoQuality.Fit));
            long curExpected = curFull ?? Math.Max(curQuick ?? 0, knownFullBytes(current) ?? 0);
            reserved += curExpected;
        }

        for (int i = 0; i < priorityOrder.Count; i++)
        {
            string entry = priorityOrder[i];
            if (PhotoFolder.PathComparer.Equals(entry, candidatePath))
                break;
            if (current is not null && PhotoFolder.PathComparer.Equals(entry, current))
                continue;

            reserved += cachedBytes(new PhotoCacheKey(entry, PhotoQuality.Full))
                ?? cachedBytes(new PhotoCacheKey(entry, PhotoQuality.Fit))
                ?? 0;
        }

        return reserved + candidateBytes <= budget;
    }
}
