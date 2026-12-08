using System.Text.Json.Nodes;
using Hex.Core.Git;

namespace Hex.Core;

internal enum HexLinkProvisionPhase
{
    Planning,
    Repositories,
    Files,
    Sync,
    Complete
}

internal sealed record HexLinkProvisionProgress(HexLinkProvisionPhase Phase, int RepositoryIndex, int RepositoryCount,
    long BytesDone = 0, long BytesTotal = 0, int FilesDone = 0, int FilesTotal = 0, IReadOnlyList<HexLinkProvisionSkip>? Skipped = null);

internal sealed record HexLinkProvisionFolder(string Name, string Path, HexLinkAuthority? Authority = null);

internal sealed record HexLinkProvisionSkip(string Path, string Reason, bool File = false);

internal sealed record HexLinkProvisionResult(IReadOnlyList<HexLinkFolder> Folders, IReadOnlyList<HexLinkProvisionSkip> Skipped);

internal sealed record HexLinkProvisionRepository(string Id, string Path, string Head, string? Branch, string? Origin,
    string? ParentRepository = null);

internal sealed record HexLinkProvisionPlan(IReadOnlyList<HexLinkProvisionFolder> Folders, IReadOnlyList<HexLinkProvisionRepository> Repositories,
    IReadOnlyList<string>? Deleted = null, IReadOnlyList<string>? LargeChanges = null, string? RepositoryPath = null, IReadOnlyList<HexLinkProvisionSkip>? Skipped = null, bool WorktreeDeferred = false)
{
    internal const string BUNDLE_PREFIX = "provision-";

    internal static bool IsBundleId(string id) => id.StartsWith(BUNDLE_PREFIX, StringComparison.Ordinal)
        && id.AsSpan(BUNDLE_PREFIX.Length) is { Length: > 33 } suffix && suffix[32] == '-'
        && Guid.TryParseExact(suffix[..32], "N", out _) && int.TryParse(suffix[33..], out _);

    public JsonObject ToJson() => new()
    {
        ["folders"] = new JsonArray([.. Folders.Select(folder => (JsonNode)new JsonObject { ["name"] = folder.Name, ["path"] = folder.Path, ["authority"] = folder.Authority?.ToJson() })]),
        ["repositories"] = new JsonArray([.. Repositories.Select(repo => (JsonNode)new JsonObject
        {
            ["id"] = repo.Id, ["path"] = repo.Path, ["head"] = repo.Head,
            ["branch"] = repo.Branch, ["origin"] = repo.Origin, ["parent"] = repo.ParentRepository
        })]),
        ["deleted"] = new JsonArray([.. (Deleted ?? []).Select(path => (JsonNode)path)]),
        ["largeChanges"] = new JsonArray([.. (LargeChanges ?? []).Select(path => (JsonNode)path)]),
        ["repository_path"] = RepositoryPath,
        ["worktree_deferred"] = WorktreeDeferred,
        ["skipped"] = new JsonArray([.. (Skipped ?? []).Select(entry => (JsonNode)new JsonObject
        {
            ["path"] = entry.Path, ["reason"] = entry.Reason.Length <= 1024 ? entry.Reason : entry.Reason[..1024], ["file"] = entry.File
        })])
    };

    public static HexLinkProvisionPlan FromJson(JsonObject json)
    {
        var folders = new List<HexLinkProvisionFolder>();
        var repositories = new List<HexLinkProvisionRepository>();
        if (json["folders"] is not JsonArray { Count: > 0 and <= HexLinkHost.MOST_TREES } folderEntries
            || json["repositories"] is not JsonArray { Count: <= HexLinkTree.MOST_REPOS } repositoryEntries)
            throw HexLinkException.Invalid("The workspace plan has an invalid number of folders or repositories.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonNode? entry in folderEntries)
        {
            if (entry is not JsonObject folder)
                throw HexLinkException.Invalid("The workspace plan has an invalid folder.");
            string name = HexLinkData.Need(folder, "name", 201), path = HexLinkData.Need(folder, "path", HexLinkFiles.MOST_PATH + 1);
            if (name.Length is 0 or > 200 || name.Contains('/') || name.Contains('\\') || !names.Add(name))
                throw HexLinkException.Invalid("The workspace plan has an invalid or repeated folder name.");
            folders.Add(new HexLinkProvisionFolder(name, path, HexLinkAuthority.Of(HexLinkData.Object(folder, "authority"))));
        }
        foreach (JsonNode? entry in repositoryEntries)
        {
            if (entry is not JsonObject repo)
                throw HexLinkException.Invalid("The workspace plan has an invalid repository.");
            string id = HexLinkData.Need(repo, "id", 80), path = HexLinkData.Need(repo, "path", HexLinkFiles.MOST_PATH + 1);
            string sha = HexLinkData.Need(repo, "head", 65);
            if (!IsBundleId(id) || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
                || !ids.Add(id) || !paths.Add(path) || !HexLinkGit.IsCommitId(sha))
                throw HexLinkException.Invalid("The workspace plan has an invalid or repeated repository, or an invalid commit.");
            var record = new HexLinkProvisionRepository(id, path, sha, HexLinkData.String(repo, "branch", 1024),
                HexLinkData.String(repo, "origin", 8192), HexLinkData.String(repo, "parent", HexLinkFiles.MOST_PATH + 1));
            repositories.Add(record);
        }

        foreach (HexLinkProvisionRepository repo in repositories)
        {
            if (!folders.Any(folder => Inside(repo.Path, folder.Path))
                || repo.ParentRepository is { } parent && (parent == repo.Path || !paths.Contains(parent) || !Inside(repo.Path, parent)))
                throw HexLinkException.Invalid("A repository in the plan is outside its folder or its submodule parent.");
        }

        var skipped = new List<HexLinkProvisionSkip>();
        if (json["skipped"] is not null)
        {
            if (json["skipped"] is not JsonArray { Count: <= HexLinkTree.MOST_REPOS } entries)
                throw HexLinkException.Invalid("The workspace plan has an invalid list of skipped repositories.");
            foreach (JsonNode? entry in entries)
            {
                if (entry is not JsonObject skip)
                    throw HexLinkException.Invalid("The workspace plan has an invalid skipped repository.");
                string path = HexLinkData.Need(skip, "path", HexLinkFiles.MOST_PATH + 1);
                string reason = HexLinkData.Need(skip, "reason", 1025);
                if (path.Length == 0 || reason.Length == 0 || RootOf(folders, path) || !folders.Any(folder => Inside(path, folder.Path)))
                    throw HexLinkException.Invalid("A skipped repository must be inside a workspace folder.");
                skipped.Add(new(path, reason, HexLinkData.Bool(skip, "file") == true));
            }
        }

        return new HexLinkProvisionPlan(folders, repositories, Paths("deleted"), Paths("largeChanges"),
            HexLinkData.String(json, "repository_path", HexLinkFiles.MOST_PATH + 1), skipped,
            HexLinkData.Bool(json, "worktree_deferred") == true);

        List<string>? Paths(string field)
        {
            if (json[field] is null)
                return null;
            if (json[field] is not JsonArray { Count: <= HexLinkTree.MOST_FILES } entries)
                throw HexLinkException.Invalid("The workspace plan has an invalid file list.");
            var result = HexLinkData.Strings(json, field, HexLinkTree.MOST_FILES, HexLinkFiles.MOST_PATH + 1);
            if (result.Count != entries.Count || result.Any(path => path.Length is 0 or > HexLinkFiles.MOST_PATH))
                throw HexLinkException.Invalid("The workspace plan has an invalid file path.");
            return result;
        }
    }

    internal static bool RootOf(IReadOnlyList<HexLinkProvisionFolder> folders, string path) =>
        folders.Any(folder => folder.Path == path) && !folders.Any(folder => folder.Path != path && Inside(path, folder.Path));

    internal static bool Skips(IEnumerable<HexLinkProvisionSkip> skipped, string path) =>
        skipped.Any(entry => !entry.File && Inside(path, entry.Path));

    internal static bool Inside(string path, string within) =>
        within.Length == 0 || path.Equals(within, StringComparison.Ordinal) || path.StartsWith(within + "/", StringComparison.Ordinal);
}

internal sealed record HexLinkHostedProvision(HexLinkProvisionPlan Plan, IReadOnlyDictionary<string, string> WirePaths);

internal interface IHexLinkBundleSource
{
    Task<string?> TransferBundle(string repository, IReadOnlyList<string> have, Action<long, long> progress, string? verifyIn, CancellationToken cancel);
}

internal interface IHexLinkProvisionOffers
{
    void WorkspaceOffered(HexLinkDevice device, string workspace);
    HexLinkWorkspace WorkspaceForProvision(string? folder);
}

internal sealed partial class HexLinkPeer : IHexLinkBundleSource
{
    internal async Task<HexLinkProvisionPlan> GetProvisionPlan(string? folder, CancellationToken cancel, string? repositoryPath = null)
    {
        string id = Guid.NewGuid().ToString("N");
        try
        {
            JsonObject response = await AskObject("git/bundle",
                new JsonObject { ["operation"] = "plan", ["folder"] = folder, ["repository_path"] = repositoryPath,
                      ["defer_worktree"] = folder is null, ["id"] = id }, cancel, TimeSpan.FromMinutes(5));
            return HexLinkProvisionPlan.FromJson(response);
        }
        catch (Exception e) when (e is OperationCanceledException or HexLinkException { Code: HexLinkErrors.TIMED_OUT })
        {
            await session.TellAsync("git/cancel", new JsonObject { ["id"] = id }).ConfigureAwait(false);
            throw;
        }
    }

    internal Task ShareProvision(string workspace, CancellationToken cancel) =>
        AskObject("git/bundle", new JsonObject { ["operation"] = "offer", ["workspace"] = workspace }, cancel);

    Task<string?> IHexLinkBundleSource.TransferBundle(string repository, IReadOnlyList<string> have, Action<long, long> progress, string? verifyIn, CancellationToken cancel) =>
        ProvisionBundle(repository, have, progress, verifyIn, cancel);
}

internal static partial class HexLinkProvision
{
    private static readonly TimeSpan GIT_PATIENCE = TimeSpan.FromMinutes(10);

    private sealed record Checkout(HexLinkProvisionRepository Remote, string Directory, string? Head, string? Branch, List<string> Have)
    {
        public string? Bundle { get; set; }
        public bool Existing { get; init; }
    }

    private sealed record FileTransfer(string Relative, string? Before, HexLinkTreeFile? Remote, bool IncludeSystemFiles);

    public static async Task<HexLinkProvisionResult> Get(HexLinkPeer peer, string destination, string journal,
        IProgress<HexLinkProvisionProgress>? progress, CancellationToken cancel, IHexLinkBundleSource? bundles = null,
        Func<HexLinkFolder, HexLinkFolder>? folderPolicy = null)
    {
        progress?.Report(new HexLinkProvisionProgress(HexLinkProvisionPhase.Planning, 0, 0));
        ValidateDestination(destination, cancel);
        HexLinkProvisionPlan plan = await peer.GetProvisionPlan(null, cancel);
        if (plan.Deleted is null || plan.LargeChanges is null)
            throw new InvalidOperationException("The host needs a Hex version that can send a complete workspace.");
        var skipped = new List<HexLinkProvisionSkip>(plan.Skipped ?? []);
        foreach (HexLinkProvisionFolder folder in plan.Folders)
        {
            try
            {
                Resolve(destination, folder.Path);
            }
            catch (Exception error) when (!HexLinkProvisionPlan.RootOf(plan.Folders, folder.Path) && ItemFailure(error, peer))
            {
                skipped.Add(new(folder.Path, error.Message));
            }
        }
        plan = WithoutSkipped(plan, skipped);
        if (!await peer.SupportsProvisionBulk(cancel))
        {
            foreach (string large in plan.LargeChanges ?? [])
                if (!HexLinkProvisionPlan.Skips(skipped, large))
                    skipped.Add(new(large, "The working file exceeds this link's 8 MB transfer limit.", File: true));
        }
        progress?.Report(new(HexLinkProvisionPhase.Planning, 0, plan.Repositories.Count, Skipped: skipped.ToArray()));

        await ApplyRepositories(bundles ?? peer, plan, destination, align: false, progress, cancel, skipped);
        plan = WithoutSkipped(plan, skipped);
        if (plan.WorktreeDeferred)
        {
            var (deleted, notes) = await peer.ProvisionDeleted(plan.Repositories, cancel);
            skipped.AddRange(notes);
            plan = plan with { Deleted = deleted };
        }
        HexLinkFolder[] local = [.. plan.Folders.Select(folder => new HexLinkFolder(folder.Name, Resolve(destination, folder.Path), folder.Authority))];
        if (folderPolicy is not null)
            local = [.. local.Select(folderPolicy)];
        foreach (HexLinkFolder folder in local)
            Directory.CreateDirectory(folder.Path);
        await CopyWorkingTrees(peer, plan, local, destination, journal, progress, cancel, skipped: skipped);
        return new(local, SortedSkips(skipped));
    }

    private static HexLinkProvisionPlan WithoutSkipped(HexLinkProvisionPlan plan, IReadOnlyList<HexLinkProvisionSkip> skipped) =>
        skipped.Count == 0 ? plan : plan with
        {
            Folders = [.. plan.Folders.Where(folder => !HexLinkProvisionPlan.Skips(skipped, folder.Path))],
            Repositories = [.. plan.Repositories.Where(repo => !HexLinkProvisionPlan.Skips(skipped, repo.Path))],
            Skipped = skipped
        };

    private static void ValidateDestination(string destination, CancellationToken cancel)
    {
        string full = Resolve(destination, string.Empty);
        string? parent = Path.GetDirectoryName(full);
        if (parent is null || File.Exists(full))
            throw new InvalidOperationException("Choose a workspace directory beneath a drive or home directory.");

        while (parent is not null && !Directory.Exists(parent))
            parent = Path.GetDirectoryName(parent);
        if (parent is null)
            throw new InvalidOperationException("Choose a destination on a mounted filesystem.");

        GitResult git = GitProcess.Run(parent, ["rev-parse", "--show-toplevel"], cancel: cancel);
        if (git.Ok)
            throw new InvalidOperationException($"The destination is inside another Git repository ({git.Output.Trim()}).");
        if (!git.Error.Contains("not a git repository", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Couldn't check the destination: {HexLinkGit.ErrorOf(git)}");
    }

    private static async Task CopyWorkingTrees(HexLinkPeer peer, HexLinkProvisionPlan plan, IReadOnlyList<HexLinkFolder> folders,
        string destination, string journal, IProgress<HexLinkProvisionProgress>? progress, CancellationToken cancel, IReadOnlySet<string>? repos = null, List<HexLinkProvisionSkip>? skipped = null)
    {
        JsonObject previous = File.Exists(journal) ? JsonNode.Parse(File.ReadAllBytes(journal)) as JsonObject
            ?? throw new IOException("The workspace transfer journal is damaged.") : [];
        bool bulk = await peer.SupportsProvisionBulk(cancel);
        var transfers = new Dictionary<string, FileTransfer>(StringComparer.OrdinalIgnoreCase);
        var dirty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (HexLinkProvisionRepository repository in plan.Repositories)
        {
            foreach (string status in Status(Resolve(destination, repository.Path), cancel))
                dirty.Add(Relative(repository.Path, status[3..]));
        }
        var deleted = new HashSet<string>(plan.Deleted ?? [], StringComparer.OrdinalIgnoreCase);
        var withheldFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (skipped is not null)
        {
            foreach (HexLinkProvisionSkip entry in skipped)
            {
                if (entry.File)
                    withheldFiles.Add(entry.Path);
            }
        }
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < folders.Count; i++)
        {
            HexLinkFolder folder = folders[i];
            HexLinkManifest remote = skipped is null ? await peer.Manifest(folder.Name, cancel) : await peer.ProvisionManifest(folder.Name, cancel);
            if (remote.Folder != folder.Name)
                throw HexLinkException.Invalid("A manifest names the wrong workspace folder.");
            var tree = new HexLinkTree(folder, streamLarge: bulk);
            HexLinkManifest local = skipped is null ? tree.Manifest() : tree.ProvisionManifest();
            string prefix = plan.Folders[i].Path;
            if (skipped is not null)
            {
                var seenExcluded = new HashSet<string>(StringComparer.Ordinal);
                if (remote.ExcludedSystemFiles is { } remoteExcluded)
                {
                    foreach (string excluded in remoteExcluded)
                    {
                        if (seenExcluded.Add(excluded))
                            SkipFile(Relative(prefix, excluded), HexLinkSystemFiles.Reason);
                    }
                }
                if (local.ExcludedSystemFiles is { } localExcluded)
                {
                    foreach (string excluded in localExcluded)
                    {
                        if (seenExcluded.Add(excluded))
                            SkipFile(Relative(prefix, excluded), HexLinkSystemFiles.Reason);
                    }
                }
                if (remote.ProvisionIssues is { } remoteIssues)
                {
                    foreach (HexLinkProvisionSkip issue in remoteIssues)
                        SkipFile(Relative(prefix, issue.Path), issue.Reason);
                }
                if (local.ProvisionIssues is { } localIssues)
                {
                    foreach (HexLinkProvisionSkip issue in localIssues)
                        SkipFile(Relative(prefix, issue.Path), issue.Reason);
                }
                CheckNestedHeads(prefix, local, remote, skipped);
            }
            HexLinkMissingRepositories? omitted = BuildOmitted(skipped ?? plan.Skipped, prefix);
            if ((repos is null ? HexLinkTree.CommitsDiffer(local, remote, omitted) : CheckRepositoryHeads(plan, local, remote)) is { } why)
                throw new InvalidOperationException($"The host changed while the workspace was being transferred. {why}. Retry with a new plan.");

            bool includeSystemFiles = folder.IncludeSystemFiles && remote.IncludeSystemFiles;
            bool CopyPath(string within, HexLinkManifest manifest) =>
                omitted?.Blocks(within) != true && !withheldFiles.Contains(Relative(prefix, within))
                && InRepositoryScope(within, manifest.NestedHeads, repos)
                && (includeSystemFiles || !HexLinkSystemFiles.Matches(within));

            var remotePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var localFiles = new Dictionary<string, HexLinkTreeFile>(local.Files.Count, StringComparer.Ordinal);
            foreach (HexLinkTreeFile file in local.Files)
            {
                string within = UnderFolder(file.Path, folder);
                if (CopyPath(within, local))
                    localFiles.Add(within, file);
            }
            foreach (HexLinkTreeFile file in remote.Files)
            {
                string within = UnderFolder(file.Path, folder);
                if (!CopyPath(within, remote))
                    continue;
                string relative = Relative(prefix, within);
                paths.TryGetValue(relative, out string? oldCase);
                bool added = remotePaths.Add(within);
                try
                {
                    if (!added || oldCase is not null && oldCase != relative)
                    {
                        const string collision = "Paths collide on a case-insensitive checkout.";
                        if (skipped is null)
                            throw HexLinkException.Invalid(collision);
                        SkipFile(oldCase ?? relative, collision);
                        if (oldCase != relative)
                            SkipFile(relative, collision);
                        transfers.Remove(relative);
                        continue;
                    }
                    paths.TryAdd(relative, relative);
                    Resolve(destination, relative, includeSystemFiles);
                    localFiles.TryGetValue(within, out HexLinkTreeFile? here);
                    if (here is not null && (here.Hash is not null && here.Hash == file.Hash
                        || here.Text is not null && here.Text == file.Text
                        || here.Big && file.Big && here.Size == file.Size))
                        continue;
                    if (file.Unavailable)
                        throw new IOException("The host could not read the file.");
                    if (!bulk && (file.Big || file.Size > HexLinkFiles.MOST_READ))
                        throw new InvalidOperationException("The working file exceeds this link's 8 MB transfer limit.");
                    if (file.Hash is null)
                        throw new IOException("The source could not certify the file's contents.");
                    CheckLocal(relative, here?.Hash, here is not null);
                    transfers.TryAdd(relative, new FileTransfer(relative, here?.Hash, file, includeSystemFiles));
                }
                catch (Exception error) when (skipped is not null && ItemFailure(error, peer))
                {
                    SkipFile(relative, error.Message);
                }
            }

            foreach (var (within, here) in localFiles)
            {
                string relative = Relative(prefix, within);
                if (remotePaths.Contains(within) || withheldFiles.Contains(relative))
                    continue;
                try
                {
                    if (!deleted.Contains(relative) && !previous.ContainsKey(relative))
                    {
                        if (dirty.Contains(relative) || !InsideAnyRepository(plan.Repositories, relative))
                            throw new InvalidOperationException("Local file is absent on the host. The local copy was kept.");
                        continue;
                    }

                    CheckLocal(relative, here.Hash, exists: true);
                    transfers.TryAdd(relative, new FileTransfer(relative, here.Hash, null, includeSystemFiles));
                }
                catch (Exception error) when (skipped is not null && ItemFailure(error, peer))
                {
                    SkipFile(relative, error.Message);
                }
            }
        }

        // Record all possible writes before the first mutation, so retry can distinguish a partial transfer from local edits.
        foreach (FileTransfer transfer in transfers.Values)
            previous[transfer.Relative] = new JsonObject { ["before"] = transfer.Before, ["after"] = transfer.Remote?.Hash };
        if (Path.GetDirectoryName(journal) is { Length: > 0 } journalDirectory)
            Directory.CreateDirectory(journalDirectory);
        HexLinkFiles.WriteAtomic(journal, System.Text.Encoding.UTF8.GetBytes(previous.ToJsonString()));

        int done = 0;
        long bytesDone = 0, bytesTotal = 0;
        foreach (FileTransfer transfer in transfers.Values)
            bytesTotal += transfer.Remote?.Size ?? 0;
        var reporting = new Lock();
        Report();
        await Parallel.ForEachAsync(transfers.Values, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancel },
            async (transfer, token) =>
            {
                long copied = 0;
                string? problem = null;
                try
                {
                    copied = await ApplyWorkingFile(peer, destination, transfer, bulk, dirty.Contains(transfer.Relative), token);
                }
                catch (Exception error) when (skipped is not null && ItemFailure(error, peer))
                {
                    problem = error.Message;
                }

                lock (reporting)
                {
                    done++;
                    bytesDone += copied;
                    if (problem is not null)
                        SkipFile(transfer.Relative, problem);
                    Report(problem is not null);
                }
            });

        void CheckLocal(string path, string? hash, bool exists)
        {
            bool touchedByTransfer = previous[path] is JsonObject entry
                && (entry.ContainsKey("before") && HexLinkData.String(entry, "before", 64) == hash
                    || entry.ContainsKey("after") && HexLinkData.String(entry, "after", 64) == hash);
            bool inGit = InsideAnyRepository(plan.Repositories, path);
            if (exists && hash is null || !touchedByTransfer && (dirty.Contains(path) || exists && !inGit))
                throw new InvalidOperationException($"{path} has local changes. Save them before getting the workspace.");
        }

        void SkipFile(string path, string reason)
        {
            withheldFiles.Add(path);
            skipped!.Add(new(path, reason, File: true));
        }

        void Report(bool includeSkips = true) => progress?.Report(new HexLinkProvisionProgress(HexLinkProvisionPhase.Files, plan.Repositories.Count,
            plan.Repositories.Count, bytesDone, bytesTotal, done, transfers.Count,
            includeSkips && skipped is { Count: > 0 } ? SortedSkips(skipped) : null));
    }

    private static void CheckNestedHeads(string prefix, HexLinkManifest local, HexLinkManifest remote, List<HexLinkProvisionSkip> skipped)
    {
        if (local.NestedHeads is { } localHeads)
        {
            foreach (var (path, localHead) in localHeads)
            {
                string relative = Relative(prefix, path);
                if (!HexLinkProvisionPlan.Skips(skipped, relative) &&
                    (remote.NestedHeads is null || !remote.NestedHeads.TryGetValue(path, out string? remoteHead) || localHead != remoteHead))
                {
                    string reason = local.GitIssues?.GetValueOrDefault(path)?.Message
                        ?? remote.GitIssues?.GetValueOrDefault(path)?.Message
                        ?? "The repository's HEAD changed while the workspace was transferred.";
                    skipped.Add(new(relative, reason));
                }
            }
        }
        if (remote.NestedHeads is { } remoteHeads)
        {
            foreach (string path in remoteHeads.Keys)
            {
                if (local.NestedHeads?.ContainsKey(path) == true)
                    continue;
                string relative = Relative(prefix, path);
                if (!HexLinkProvisionPlan.Skips(skipped, relative))
                {
                    string reason = local.GitIssues?.GetValueOrDefault(path)?.Message
                        ?? remote.GitIssues?.GetValueOrDefault(path)?.Message
                        ?? "The repository's HEAD changed while the workspace was transferred.";
                    skipped.Add(new(relative, reason));
                }
            }
        }
    }

    private static HexLinkMissingRepositories? BuildOmitted(IReadOnlyList<HexLinkProvisionSkip>? skip, string prefix)
    {
        if (skip is not { Count: > 0 })
            return null;
        List<string>? omitted = null;
        foreach (HexLinkProvisionSkip entry in skip)
        {
            if (!entry.File && HexLinkProvisionPlan.Inside(entry.Path, prefix))
                (omitted ??= []).Add(prefix.Length == 0 ? entry.Path : entry.Path[(prefix.Length + 1)..]);
        }
        return new(omitted is null ? [] : [.. omitted], []);
    }

    private static bool InsideAnyRepository(IReadOnlyList<HexLinkProvisionRepository> repositories, string path)
    {
        for (int i = 0; i < repositories.Count; i++)
        {
            if (HexLinkProvisionPlan.Inside(path, repositories[i].Path))
                return true;
        }
        return false;
    }
}
