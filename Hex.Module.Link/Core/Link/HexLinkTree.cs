using System.Collections.Concurrent;
using System.Text;
using Hex.Core.Git;

namespace Hex.Core;

/// <summary>
/// A file of a workspace folder's tree as a manifest lists it: its wire path, the hash of its bytes (null when it's too
/// big to hash), its size, and for text with one kind of line end (or none) the hash of its text with CR LF made LF
/// (<see cref="Text"/>) and which kind it has (<see cref="Eol"/>, "lf", "crlf" or "none"), so two sides can tell a
/// CRLF checkout from an LF one of the same file without reading either. Both null for binary, mixed or a peer that
/// doesn't say them.
/// </summary>
internal sealed record HexLinkTreeFile(string Path, string? Hash, long Size, string? Text = null, string? Eol = null, bool? Executable = null, bool Unavailable = false)
{
    /// <summary>Past what a link reads, listed without its hash.</summary>
    public bool Big => Hash is null && !Unavailable;
}

/// <summary>
/// A workspace folder's tree, the commit its repository is at (null for none), every file git would carry, and the
/// repository's first commit (<see cref="Root"/>, null outside one or before its first commit), which is what tells two
/// clones of one repository from two repositories that only share a folder name.
/// </summary>
internal sealed record HexLinkManifest(string Folder, string? Head, IReadOnlyList<HexLinkTreeFile> Files, string? Root = null,
    bool Certified = true, IReadOnlyDictionary<string, string?>? NestedHeads = null, bool? CaseSensitive = null,
    string? Checkout = null, HexLinkAuthority? Authority = null, IReadOnlyDictionary<string, HexLinkGitIssue>? GitIssues = null, IReadOnlyList<HexLinkProvisionSkip>? ProvisionIssues = null,
    bool IncludeSystemFiles = false, IReadOnlyList<string>? ExcludedSystemFiles = null, IReadOnlyList<string>? HeldPaths = null);

/// <summary>
/// A file of a watched tree that changed, its new hash (null with <see cref="Deleted"/> when it went, or when it's too
/// big), and its text's hash and line ends as <see cref="HexLinkTreeFile"/> has them.
/// </summary>
internal sealed record HexLinkTreeChange(string Path, string? Hash, bool Deleted = false, string? Text = null, string? Eol = null, string? PreviousPath = null, long Size = 0, bool? Executable = null, bool Unavailable = false, bool? HoldNotice = null);

/// <summary>
/// A workspace folder's tree as the working-tree sync sees it: every file git would carry (tracked, and untracked but
/// not ignored, so never bin or obj), hashed. In a folder that isn't a repository the disk is walked instead, leaving
/// out .git, bin, obj and node_modules. Hashes are kept by length and time written, so the second manifest of a tree
/// that didn't change reads no file. Links (symbolic, junctions) are never followed, a tree only has what's in it.
/// </summary>
internal sealed partial class HexLinkTree
{
    /// <summary>The most files a manifest lists.</summary>
    public const int MOST_FILES = 200_000;

    // Leave room for the envelope and worst-case JSON escaping. Count bytes without serializing a second time.
    internal const int PAGE_BUDGET = 4 * 1024 * 1024;

    internal static int WireCost(string path) => 256 + 6 * path.Length;

    // Folders a tree that isn't a repository never has in it, what builds and packages make
    private static readonly HashSet<string> SKIPPED = new(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj", "node_modules" };

    private readonly ConcurrentDictionary<string, HashStamp> hashes = new(StringComparer.Ordinal);

    private readonly Func<HexExcludes> excludes;
    private HexIgnoreFile? lastLinkRules;
    internal HexLinkIgnore LinkIgnore { get; }
    private volatile bool streamLarge;
    private readonly ConcurrentDictionary<string, string> movedCase = new(StringComparer.OrdinalIgnoreCase);

    public HexLinkTree(HexLinkFolder folder, Func<HexExcludes>? excludes = null, string? cacheDirectory = null, bool streamLarge = false)
    {
        Folder = folder;
        Root = Path.GetFullPath(folder.Path);
        LinkIgnore = HexLinkIgnore.ForRoot(Root);
        this.excludes = excludes ?? (() => HexExcludes.Usual);
        this.streamLarge = streamLarge;
        if (cacheDirectory is not null && !PlatformPaths.IsUnder(cacheDirectory, Root))
        {
            string key = HexLinkFiles.Hash(Encoding.UTF8.GetBytes(Root));
            cacheFile = Path.Combine(cacheDirectory, $"tree-{key}.cache");
        }
    }

    public HexLinkFolder Folder { get; }

    internal const int MaximumHoldNotices = 80;
    internal HexLinkHoldStore? Holds { get; init; }

    /// <summary>The folder's full path here.</summary>
    public string Root { get; }

    /// <summary>Whether the folder is in a git repository, known after the first manifest.</summary>
    public bool InRepository { get; private set; }

    /// <summary>
    /// Every file of the tree with its hash, cached by length and time written. In a repository through
    /// <c>git ls-files -co --exclude-standard -z</c>, otherwise by walking the disk.
    /// </summary>
    public HexLinkManifest Manifest() => Manifest(verify: false);

    internal async Task<HexLinkManifest> ManifestAsync(CancellationToken cancel, bool provision = false)
    {
        await using var lease = await HexLinkPublicationFence.ForRoot(Root).EnterLive(cancel);
        return await Task.Run(() => provision ? ProvisionManifest() : Manifest(), cancel);
    }

    internal HexLinkManifest Manifest(bool verify, bool reuse = true, bool provision = false)
    {
        using var timing = HexLinkSyncTiming.Measure("tree.scan-total");
        lock (scan)
        {
            RequireRoot();
            HexIgnoreFile? linkRules = LinkIgnore.Read();
            long version = Volatile.Read(ref scanVersion), holdRevision = Holds?.Revision ?? 0;
            if (shareFreshScans && reuse && !verify && !provision && lastScan is { } previous &&
                version == lastScanVersion && holdRevision == lastHoldRevision && ReferenceEquals(linkRules, lastLinkRules) &&
                Environment.TickCount64 - scannedAt < 250 && HeadsStamp() == lastHeadsStamp)
                return previous;
            LoadCache();
            HexLinkManifest manifest = Scan(verify, provision, linkRules);
            SaveCache(manifest.Files);
            if (shareFreshScans && !provision)
            {
                lastScan = manifest;
                lastScanVersion = version;
                lastHoldRevision = holdRevision;
                lastLinkRules = linkRules;
                lastHeadsStamp = HeadsStamp();
                scannedAt = Environment.TickCount64;
            }
            return manifest;
        }
    }

    internal HexLinkManifest PrivateManifest(
        Func<IReadOnlyDictionary<string, string?>?, Func<string, bool>> select, CancellationToken cancel, bool verify = false)
    {
        lock (scan)
            return Scan(verify, provision: false, LinkIgnore.Read(), select, cancel);
    }

    private HexLinkManifest Scan(bool verify, bool provision, HexIgnoreFile? linkRules,
        Func<IReadOnlyDictionary<string, string?>?, Func<string, bool>>? select = null, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        RequireRoot();
        string? head = null, root = null;
        List<string>? relative = null;
        var listing = HexLinkSyncTiming.Measure("tree.list-and-git");
        var issues = new Dictionary<string, HexLinkGitIssue>(StringComparer.Ordinal);
        DiskGitLayout? layout = null;
        HashSet<string>? systemFiles = Folder.IncludeSystemFiles ? null : new(StringComparer.Ordinal);
        void OmitSystemFile(string relativeName)
        {
            if (systemFiles is { Count: < HexLinkSystemFiles.MaximumReported } &&
                relativeName.Length <= HexLinkFiles.MOST_PATH - Folder.Name.Length - 1 &&
                Plain(relativeName) && !HasControlChar(relativeName))
                systemFiles.Add(relativeName);
        }
        if (HexLinkGit.Why() is null)
        {
            layout = DiscoverGitLayout(issues, allowIndexReuse: !verify && !provision, systemFiles is null ? null : OmitSystemFile);
            GitResult listed = ListGitWorkingFiles(Root, string.Empty, layout, TimeSpan.FromMinutes(2), out GitResult? headAlreadyRead);
            if (listed.Ok)
            {
                RecordGitWarning(issues, string.Empty, listed.Error);
                InRepository = true;
                relative = [.. listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Where(path => !HexLinkIgnore.Matches(linkRules, path)).Distinct(StringComparer.Ordinal).Take(MOST_FILES + 1)];
                GitResult at = headAlreadyRead ?? GitProcess.Run(Root, ["rev-parse", "--verify", "--quiet", "HEAD"]);
                if (at.Exit != 1 && (!at.Ok || !HexLinkGit.IsCommitId(at.Output.Trim())))
                    throw new IOException($"Git could not read HEAD in {Folder.Name}: {at.Why}");
                RecordGitWarning(issues, string.Empty, at.Error);
                head = at.Ok ? at.Output.Trim() : null;
                root = head is null ? null : RootOf(head, issues);
            }
            else if (InRepository || !listed.Why.StartsWith("fatal: not a git repository (or any of the parent directories)", StringComparison.Ordinal))
            {
                throw new IOException($"Git could not list {Folder.Name}: {listed.Why}");
            }
        }
        else if (InRepository || HasGitMarker())
        {
            throw new IOException($"Git is unavailable to list {Folder.Name}.");
        }

        bool onDiskNames = relative is null;
        relative ??= Walk(systemFiles is null ? null : OmitSystemFile, linkRules);
        if (!onDiskNames && !relative.Contains(HexLinkIgnore.FileName, PlatformPaths.Comparer) &&
            File.Exists(Path.Combine(Root, HexLinkIgnore.FileName)))
            relative.Add(HexLinkIgnore.FileName);
        // Detect a capped root listing before nested repositories replace any of its entries.
        CheckCount(relative.Count);
        var nested = layout is not null ? AddNestedGitFiles(relative, issues, provision, layout) : null;
        CheckCount(relative.Count);
        if (select is not null)
        {
            var includes = select(nested);
            relative.RemoveAll(path => !includes(path));
        }
        cancel.ThrowIfCancellationRequested();
        if (Holds is { } holds)
        {
            foreach (HexLinkHold held in holds.List())
            {
                if (TryRelative(held.Path, out string? heldRelative))
                    relative.Add(heldRelative);
            }
        }
        var actual = new HashSet<string>(StringComparer.Ordinal);
        var paths = new List<string>(relative.Count);
        List<HexLinkProvisionSkip>? fileIssues = provision ? [] : null;
        foreach (string each in relative)
        {
            if (fileIssues is not null && (!Plain(each) || Folder.Name.Length + 1 + each.Length > HexLinkFiles.MOST_PATH))
            {
                if (fileIssues.Count < MOST_PROVISION_ISSUES)
                    fileIssues.Add(new(each, "The file name cannot be used by Link.", File: true));
                continue;
            }
            string path = Holds?.Get(Folder.Name + "/" + each) is { } held && TryRelative(held.Path, out string? heldPath)
                ? heldPath : onDiskNames ? each : CanonicalCase(each);
            if (path != each && !HoldsRelative(each) && IsSoleSpelling(each))
            {
                NoteCase(each);
                path = each;
            }
            if (!HexLinkIgnore.Matches(linkRules, path) && actual.Add(path))
                paths.Add(path);
        }

        listing.Dispose();
        var found = new HexLinkTreeFile?[paths.Count];
        if (paths.Count < 48)
        {
            for (int i = 0; i < paths.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                found[i] = FileOf(paths[i], verify, linkRules);
            }
        }
        else
        {
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 8),
                CancellationToken = cancel
            };
            try
            {
                Parallel.For(0, paths.Count, options, i => found[i] = FileOf(paths[i], verify, linkRules));
            }
            catch (AggregateException error)
            {
                throw new IOException($"Could not read a complete manifest for {Folder.Name}.",
                    error.Flatten().InnerExceptions.FirstOrDefault() ?? error);
            }
        }
        var files = new List<HexLinkTreeFile>(found.Length);
        foreach (HexLinkTreeFile? file in found)
        {
            if (file is not null)
                files.Add(file);
        }
        if (fileIssues is not null)
        {
            for (int i = 0; i < paths.Count && fileIssues.Count < MOST_PROVISION_ISSUES; i++)
                if (found[i] is null && ProvisionFileProblem(paths[i]) is { } reason)
                    fileIssues.Add(new(paths[i], reason, File: true));
        }

        // What's cached of files no longer there let go of
        if (hashes.Count > files.Count * 2 + 1000)
        {
            var live = new HashSet<string>(files.Count, StringComparer.Ordinal);
            foreach (HexLinkTreeFile file in files)
                live.Add(file.Path);
            foreach (string key in hashes.Keys)
            {
                if (!live.Contains(key))
                    hashes.TryRemove(key, out _);
            }
        }

        string location = PlatformPaths.Comparison == StringComparison.Ordinal ? Root : Root.ToUpperInvariant();
        string checkout = HexLinkFiles.Hash(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{location}\n{Directory.GetCreationTimeUtc(Root).Ticks}")));
        return new HexLinkManifest(Folder.Name, head, files, root, NestedHeads: nested,
            CaseSensitive: PlatformPaths.Comparison == StringComparison.Ordinal, Checkout: checkout, Authority: Folder.Authority, GitIssues: issues.Count == 0 ? null : issues, ProvisionIssues: fileIssues,
            IncludeSystemFiles: Folder.IncludeSystemFiles, ExcludedSystemFiles: systemFiles is { Count: > 0 }
                ? [.. systemFiles.Order(StringComparer.Ordinal)] : null, HeldPaths: HeldPaths(linkRules));
    }

    // The first commit of the repository, worked out once per head (it only moves if history is rewritten). A history
    // with several first commits (subtrees merged in) is known by the least of them, which both sides work out alike.
    // Swapped whole, a manifest is made on more than one thread
    private sealed record RootKnown(string Head, string? Root);

    private volatile RootKnown? rootKnown;

    /// <summary>The first commit of the repository a folder is, as a manifest's Root says it, null when it has none.</summary>
    public static string? FirstCommitOf(string folder)
    {
        GitResult roots = GitProcess.Run(folder, ["rev-list", "--max-parents=0", "HEAD"]);
        return roots.Ok ? roots.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(HexLinkGit.IsCommitId).Order(StringComparer.Ordinal).FirstOrDefault() : null;
    }

    private string? RootOf(string head, Dictionary<string, HexLinkGitIssue> issues)
    {
        if (rootKnown is { } known && known.Head == head)
            return known.Root;
        GitResult roots = GitProcess.Run(Root, ["rev-list", "--max-parents=0", head]);
        if (!roots.Ok)
            throw new IOException($"Git could not list the first commits of {Folder.Name}: {roots.Why}");
        RecordGitWarning(issues, string.Empty, roots.Error);
        string? root = roots.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(HexLinkGit.IsCommitId).Order(StringComparer.Ordinal).FirstOrDefault();
        rootKnown = new RootKnown(head, root);
        return root;
    }

    /// <summary>A file of the tree, with unreadable paths represented explicitly.</summary>
    public HexLinkTreeFile? FileOf(string relative) => FileOf(relative, verify: false, LinkIgnore.Read());

    private HexLinkTreeFile? FileOf(string relative, bool verify, HexIgnoreFile? linkRules)
    {
        if (!Plain(relative) || SyncArtifact(relative) || HexLinkIgnore.Matches(linkRules, relative) ||
            Hidden(relative) || RepositoryUnavailable(relative))
            return null;
        string wire = Folder.Name + "/" + relative;
        if (wire.Length > HexLinkFiles.MOST_PATH)
            throw new IOException($"The path {wire} is too long for a link to list.");
        string full = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            if (Holds?.Get(wire) is { } held)
                return HeldFile(held, verify);
            FileInfo? info = RegularFile(full, Root, excludeNonFiles: true);
            if (info is null)
                return null;
            if (info.Length > HexLinkFiles.MOST_READ && (!streamLarge || info.Length > HexLinkFileTransfer.MaximumLength))
                return new HexLinkTreeFile(wire, null, info.Length);

            var (hash, text, eol) = HashOf(wire, full, info, verify);
            return new HexLinkTreeFile(wire, hash, info.Length, text, eol, Mode(full));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RequireRoot();
            return new HexLinkTreeFile(wire, null, 0, Unavailable: true);
        }
    }

    private HexLinkTreeFile? HeldFile(HexLinkHold hold, bool verify)
    {
        if (hold.BaseDeleted)
            return null;
        string blob = Holds!.BaseFile(hold);
        var info = new FileInfo(blob);
        if (info.Length > HexLinkFiles.MOST_READ && (!streamLarge || info.Length > HexLinkFileTransfer.MaximumLength))
            return new(hold.Path, null, info.Length);
        var (_, text, eol) = HashOf(blob, blob, info, verify);
        return new(hold.Path, hold.BaseHash, info.Length, text, eol, hold.BaseExecutable);
    }

    // File.Exists suppresses access and I/O failures. Only a filesystem not-found result can establish absence.
    internal static FileInfo? RegularFile(string full, string root, bool excludeNonFiles = false)
    {
        var info = new FileInfo(full);
        FileAttributes attributes = info.Attributes;
        if (attributes == (FileAttributes)(-1))
        {
            try
            {
                attributes = File.GetAttributes(full);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // A lost mount or unavailable workspace is not a deletion of everything in it.
                RequireRoot(root);
                return null;
            }
            info.Refresh();
        }

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
            return info;
        if (excludeNonFiles)
            return null;
        throw new IOException($"{full} is not a regular file.");
    }

    internal bool Gone(string relative)
    {
        if (HexLinkIgnore.Matches(LinkIgnore.Read(), relative))
            return false;
        if (Holds?.Get(Folder.Name + "/" + relative) is { } held)
            return held.BaseDeleted;
        if (!Plain(relative) || Hidden(relative) || RepositoryUnavailable(relative))
            return false;
        string full = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            File.GetAttributes(full);
            return false;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            RequireRoot();
            return true;
        }
    }

    internal void ForgetHash(string relative) =>
        hashes.TryRemove(Folder.Name + "/" + relative, out _);

    // A file's hash, and its text's and line ends when it's text with one kind of them, read only when its length or
    // time written moved since it was last hashed
    private (string Hash, string? Text, string? Eol) HashOf(string key, string full, FileInfo info, bool verify)
    {
        long written = info.LastWriteTimeUtc.Ticks, created = info.CreationTimeUtc.Ticks, length = info.Length;
        if (!verify && hashes.TryGetValue(key, out HashStamp known) &&
            known.Length == length && known.Written == written && known.Created == created)
            return (known.Hash, known.Text, known.Eol);

        using var timing = HexLinkSyncTiming.Measure("tree.hash-miss");
        string hash;
        string? text = null, eol = null;
        byte[]? mergeBase = null;
        if (length > HexLinkFiles.MOST_READ)
        {
            using FileStream file = HexLinkFileTransfer.Read(full);
            hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file));
            if (file.Length != length)
                throw new IOException($"{full} changed while Link read its manifest.");
        }
        else
        {
            byte[] bytes;
            using (HexLinkSyncTiming.Measure("tree.read-and-open"))
                bytes = HexLinkFiles.ReadShared(full);
            if (bytes.LongLength != length)
                throw new IOException($"{full} changed while Link read its manifest.");
            using (HexLinkSyncTiming.Measure("tree.sha-and-normalize"))
            {
                hash = HexLinkFiles.Hash(bytes);
                (text, eol) = HexLinkSync.TextAndEol(bytes);
                if (text is not null)
                    mergeBase = bytes;
            }
        }

        info.Refresh();
        if (info.Length != length || info.LastWriteTimeUtc.Ticks != written || info.CreationTimeUtc.Ticks != created)
            throw new IOException($"{full} changed while Link read its manifest.");
        if (mergeBase is not null)
            HexLinkMerge.RememberBase(hash, mergeBase);
        // Most text is the hash of its own bytes (LF, no BOM), one string for both rather than two of 64 characters
        if (text is not null && text == hash)
            text = hash;
        hashes[key] = new HashStamp(length, written, created, hash, text, eol);
        Interlocked.Increment(ref computedHashes);
        return (hash, text, eol);
    }

    // The files of a folder that isn't a repository, by walking it, what builds make left out
    private List<string> Walk(Action<string>? omitted, HexIgnoreFile? linkRules)
    {
        var found = new List<string>();
        var folders = new Stack<string>();
        folders.Push(Root);
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        while (folders.TryPop(out string? at))
        {
            foreach (string file in Directory.EnumerateFiles(at, "*", options))
            {
                string relative = Path.GetRelativePath(Root, file).Replace(Path.DirectorySeparatorChar, '/');
                if (ExcludesSystemPath(relative))
                {
                    omitted?.Invoke(relative);
                    continue;
                }
                if (SyncArtifact(relative) || Hidden(relative) || HexLinkIgnore.Matches(linkRules, relative))
                    continue;
                found.Add(relative);
                CheckCount(found.Count);
            }

            foreach (string child in Directory.EnumerateDirectories(at, "*", options))
            {
                string relative = Path.GetRelativePath(Root, child).Replace(Path.DirectorySeparatorChar, '/');
                if (ExcludesSystemPath(relative))
                    omitted?.Invoke(relative);
                else if (!SKIPPED.Contains(Path.GetFileName(child)) && !HexLinkHoldStore.StorageArtifact(Path.GetFileName(child))
                    && !Hidden(relative, folder: true) && !HexLinkIgnore.Matches(linkRules, relative, folder: true))
                    folders.Push(child);
            }
        }

        return found;
    }

    /// <summary>
    /// Which paths the tree leaves out under Link's ignore file, Git rules and workspace excludes.
    /// Outside a repository the usual build folders are left out as well.
    /// </summary>
    public HashSet<string> Ignored(IReadOnlyCollection<string> relative)
    {
        using var timing = HexLinkSyncTiming.Measure("tree.git-ignore", relative.Count);
        HexIgnoreFile? linkRules = LinkIgnore.Read();
        var ignored = new HashSet<string>(StringComparer.Ordinal);
        foreach (string each in relative)
        {
            if (!Plain(each) || SyncArtifact(each) || HexLinkIgnore.Matches(linkRules, each) ||
                Hidden(each) || RepositoryUnavailable(each))
                ignored.Add(each);
        }

        AddGitIgnored(ignored, relative);
        return ignored;
    }
}
