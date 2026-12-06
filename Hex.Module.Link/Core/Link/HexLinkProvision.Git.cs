using System.Text;
using Hex.Core.Git;

namespace Hex.Core;

internal static partial class HexLinkProvision
{
    public static async Task Align(HexLinkPeer peer, HexLinkFolder folder, IProgress<HexLinkProvisionProgress>? progress, CancellationToken cancel)
    {
        progress?.Report(new HexLinkProvisionProgress(HexLinkProvisionPhase.Planning, 0, 0));
        HexLinkProvisionPlan plan = await peer.GetProvisionPlan(folder.Name, cancel);
        if (plan.Folders is not [var remote] || remote.Name != folder.Name || remote.Path.Length != 0 || plan.Repositories.Count == 0)
            throw new InvalidOperationException($"{peer.Device.Name} did not advertise any repositories for {folder.Name}.");
        await ApplyRepositories(peer, plan, folder.Path, align: true, progress, cancel);
    }

    internal static async Task ApplyRepositories(IHexLinkBundleSource source, HexLinkProvisionPlan plan, string destination,
        bool align, IProgress<HexLinkProvisionProgress>? progress, CancellationToken cancel, List<HexLinkProvisionSkip>? skipped = null)
    {
        if (HexLinkGit.Why() is { } why)
            throw new InvalidOperationException(why);

        foreach (HexLinkProvisionFolder folder in plan.Folders)
            Resolve(destination, folder.Path);

        // Parents precede their children on checkout. Bundles are independent and may travel in parallel.
        var sorted = new List<HexLinkProvisionRepository>(plan.Repositories);
        sorted.Sort(static (a, b) => a.Path.Length.CompareTo(b.Path.Length));
        var checkouts = new List<Checkout>(sorted.Count);
        foreach (HexLinkProvisionRepository repository in sorted)
            TryRepository(repository, () => checkouts.Add(Prepare(plan, destination, repository, align, cancel)));
        var got = new long[checkouts.Count];
        var sizes = new long[checkouts.Count];
        Array.Fill(sizes, -1);
        var reporting = new Lock();
        try
        {
            await Parallel.ForAsync(0, checkouts.Count, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cancel },
                async (index, token) =>
                {
                    Checkout checkout = checkouts[index];
                    void Report(long done, long size)
                    {
                        lock (reporting)
                        {
                            got[index] = done;
                            sizes[index] = size;
                            long receivedSum = 0, totalSum = 0;
                            bool allKnown = true;
                            for (int i = 0; i < got.Length; i++)
                            {
                                receivedSum += got[i];
                                if (sizes[i] < 0)
                                    allKnown = false;
                                else
                                    totalSum += sizes[i];
                            }
                            progress?.Report(new HexLinkProvisionProgress(HexLinkProvisionPhase.Repositories, index + 1, checkouts.Count,
                                receivedSum, allKnown ? totalSum : -1));
                        }
                    }

                    if (align && checkout.Head == checkout.Remote.Head)
                    {
                        Report(0, 0);
                        return;
                    }
                    Report(0, -1);
                    try
                    {
                        checkout.Bundle = await source.TransferBundle(checkout.Remote.Id, checkout.Have, Report,
                            checkout.Existing ? checkout.Directory : null, token);
                        if (checkout.Bundle is null && !checkout.Existing)
                            throw new IOException("The host returned no bundle for a new checkout.");
                        long total = checkout.Bundle is { } bundle ? new FileInfo(bundle).Length : 0;
                        Report(total, total);
                    }
                    catch (Exception e) when (CanSkip(checkout.Remote, e))
                    {
                        long received;
                        lock (reporting)
                        {
                            skipped!.Add(new(checkout.Remote.Path, e.Message));
                            progress?.Report(new(HexLinkProvisionPhase.Repositories, index + 1, checkouts.Count, Skipped: SortedSkips(skipped)));
                            received = got[index];
                        }
                        Report(received, received);
                    }
                });

            // Import first. Reject divergent or dirty checkouts before moving any working tree.
            foreach (Checkout checkout in checkouts)
                TryRepository(checkout.Remote, () => Import(checkout, cancel));
            foreach (Checkout checkout in checkouts)
                TryRepository(checkout.Remote, () => CheckFastForward(plan, checkout, align, cancel));
            foreach (Checkout checkout in checkouts)
                TryRepository(checkout.Remote, () =>
                {
                    if ((checkout.Head != checkout.Remote.Head || checkout.Branch != checkout.Remote.Branch)
                        && (skipped is null || checkout.Existing || !CheckoutSafeSubset(checkout, skipped, cancel)))
                        CheckoutAt(checkout, cancel);
                    if (!align || !checkout.Existing)
                        SetOrigin(checkout, cancel);
                });

            for (int i = checkouts.Count - 1; i >= 0; i--)
            {
                Checkout checkout = checkouts[i];
                if (checkout.Remote.ParentRepository is not { } parentPath)
                    continue;
                TryRepository(checkout.Remote, () =>
                {
                    string parent = Resolve(destination, parentPath);
                    string module = Path.GetRelativePath(parent, checkout.Directory).Replace(Path.DirectorySeparatorChar, '/');
                    Run(parent, ["--literal-pathspecs", "submodule", "init", "--", module], cancel);
                    Run(parent, ["--literal-pathspecs", "submodule", "absorbgitdirs", "--", module], cancel);
                });
            }
        }
        finally
        {
            foreach (Checkout checkout in checkouts)
            {
                if (checkout.Bundle is { } bundle)
                    HexLinkGit.TryDelete(bundle);
            }
        }

        bool CanSkip(HexLinkProvisionRepository repository, Exception error) =>
            skipped is not null && !HexLinkProvisionPlan.RootOf(plan.Folders, repository.Path) && ItemFailure(error, source as HexLinkPeer);

        void TryRepository(HexLinkProvisionRepository repository, Action tryIt)
        {
            cancel.ThrowIfCancellationRequested();
            if (skipped is not null && HexLinkProvisionPlan.Skips(skipped, repository.Path))
                return;
            try
            {
                tryIt();
            }
            catch (Exception error) when (CanSkip(repository, error))
            {
                skipped!.Add(new(repository.Path, error.Message));
                progress?.Report(new(HexLinkProvisionPhase.Repositories, 0, plan.Repositories.Count, Skipped: SortedSkips(skipped)));
            }
        }
    }

    private static Checkout Prepare(HexLinkProvisionPlan plan, string destination, HexLinkProvisionRepository remote, bool align, CancellationToken cancel)
    {
        string directory = Resolve(destination, remote.Path);
        bool existing = HasRepository(directory);
        if (!existing)
        {
            if (align && remote.Path.Length == 0)
                throw new InvalidOperationException($"There is no Git checkout at {directory}.");
            // A folder holding only empty folders is as good as empty
            if (Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any())
                throw new InvalidOperationException($"The destination {directory} already contains files and has no Git checkout.");
            return new Checkout(remote, directory, null, null, []);
        }

        string? head = ReadHead(directory, cancel);
        string? branch = ReadBranch(directory, cancel);
        var checkout = new Checkout(remote, directory, head, branch, HexLinkGit.Haves(directory, cancel)) { Existing = true };
        if (head != remote.Head || branch != remote.Branch)
            RequireClean(plan, checkout, cancel);
        return checkout;
    }

    private static void Import(Checkout checkout, CancellationToken cancel)
    {
        if (!checkout.Existing)
        {
            Directory.CreateDirectory(checkout.Directory);
            Run(checkout.Directory, ["init", "-q", "--object-format=" + (checkout.Remote.Head.Length == 64 ? "sha256" : "sha1"),
                "--initial-branch=hex-link-unborn-" + Guid.NewGuid().ToString("N")], cancel);
            if (OperatingSystem.IsWindows())
                Run(checkout.Directory, ["config", "--local", "core.longpaths", "true"], cancel);
        }

        if (checkout.Bundle is not { } bundle)
            return;
        Run(checkout.Directory, ["bundle", "verify", "-q", bundle], cancel);
        Run(checkout.Directory, ["bundle", "unbundle", bundle], cancel);
        if (checkout.Existing)
            return;

        var updates = new StringBuilder();
        foreach (var (name, sha) in HexLinkGit.Refs(bundle, cancel))
        {
            if ((name.StartsWith("refs/heads/", StringComparison.Ordinal) || name.StartsWith("refs/tags/", StringComparison.Ordinal))
                && !name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                updates.Append("update ").Append(name).Append(' ').Append(sha).Append('\n');
        }
        if (updates.Length > 0)
            Run(checkout.Directory, ["update-ref", "--stdin"], cancel, updates.ToString());
    }

    private static void CheckFastForward(HexLinkProvisionPlan plan, Checkout checkout, bool align, CancellationToken cancel)
    {
        string directory = checkout.Directory, target = checkout.Remote.Head;
        Run(directory, ["cat-file", "-e", target + "^{commit}"], cancel);
        if (checkout.Head == target && checkout.Branch == checkout.Remote.Branch)
            return;

        if (checkout.Existing)
            RequireClean(plan, checkout, cancel);

        if (checkout.Existing && ReadHead(directory, cancel) != checkout.Head)
            throw new InvalidOperationException($"HEAD changed while preparing {directory}. Retry when Git is idle.");
        CheckAncestor(checkout.Head);
        if (checkout.Remote.Branch is { } branch)
        {
            if (branch.StartsWith('-'))
                throw new InvalidOperationException("A workspace branch name cannot start with a dash.");
            Run(directory, ["check-ref-format", "refs/heads/" + branch], cancel);
            if (checkout.Existing)
            {
                GitResult oldBranch = GitProcess.Run(directory, ["rev-parse", "--verify", "--quiet", "refs/heads/" + branch], cancel: cancel);
                if (oldBranch.Ok)
                    CheckAncestor(oldBranch.Output.Trim());
            }
        }

        void CheckAncestor(string? old)
        {
            if (old is null || old == target)
                return;
            GitResult ancestor = GitProcess.Run(directory, ["merge-base", "--is-ancestor", old, target], cancel: cancel);
            if (ancestor.Exit == 1)
                throw new InvalidOperationException($"{directory} has commits that would be left behind. Merge or save them on another branch before {(align ? "aligning" : "getting the workspace")}.");
            if (!ancestor.Ok)
                throw new InvalidOperationException($"{directory}: {HexLinkGit.ErrorOf(ancestor)}");
        }
    }

    private static void RequireClean(HexLinkProvisionPlan plan, Checkout checkout, CancellationToken cancel)
    {
        string repo = checkout.Remote.Path;
        string prefix = repo.Length > 0 ? repo + "/" : string.Empty;
        List<string>? children = null;
        foreach (HexLinkProvisionRepository child in plan.Repositories)
        {
            if (child.Path != repo && HexLinkProvisionPlan.Inside(child.Path, repo))
                (children ??= []).Add(child.Path[prefix.Length..]);
        }
        foreach (string line in Status(checkout.Directory, cancel))
        {
            if (line.StartsWith("?? ", StringComparison.Ordinal) && children is not null)
            {
                string untracked = line[3..].TrimEnd('/');
                bool inChildRepo = false;
                for (int i = 0; i < children.Count; i++)
                {
                    string child = children[i];
                    if (HasRepository(Path.Combine(checkout.Directory, child)) && HexLinkProvisionPlan.Inside(untracked, child))
                    {
                        inChildRepo = true;
                        break;
                    }
                }
                if (inChildRepo)
                    continue;
            }
            throw new InvalidOperationException($"{checkout.Directory} has uncommitted changes. Commit or stash them before aligning to the host.");
        }
    }

    internal static string[] Status(string directory, CancellationToken cancel) =>
        Run(directory, ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames", "--ignore-submodules=all"], cancel)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static void CheckoutAt(Checkout checkout, CancellationToken cancel)
    {
        string directory = checkout.Directory, head = checkout.Remote.Head;
        string[] args = ["checkout", "--quiet", "--no-overwrite-ignore", "--no-recurse-submodules"];
        if (checkout.Remote.Branch is not { } branch)
        {
            Run(directory, [.. args, "--detach", head], cancel);
            return;
        }

        GitResult current = GitProcess.Run(directory, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch], cancel: cancel);
        if (current.Exit == 1)
        {
            Run(directory, [.. args, "-b", branch, head], cancel);
            return;
        }
        if (!current.Ok)
            throw new InvalidOperationException($"{directory}: {HexLinkGit.ErrorOf(current)}");

        if (ReadBranch(directory, cancel) != branch || checkout.Head is null)
            Run(directory, [.. args, branch], cancel);
        if (ReadHead(directory, cancel) != head)
            Run(directory, ["-c", "submodule.recurse=false", "merge", "--ff-only", "--no-edit", head], cancel);
    }

    private static void SetOrigin(Checkout checkout, CancellationToken cancel)
    {
        if (checkout.Remote.Origin is not { Length: > 0 } url)
            return;

        string directory = checkout.Directory;
        Run(directory, ["config", "--local", "remote.origin.url", url], cancel);
        Run(directory, ["config", "--local", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*"], cancel);
        if (checkout.Remote.Branch is { } branch)
        {
            Run(directory, ["config", "--local", $"branch.{branch}.remote", "origin"], cancel);
            Run(directory, ["config", "--local", $"branch.{branch}.merge", "refs/heads/" + branch], cancel);
        }
    }

    internal static string Resolve(string destination, string relative, bool includeSystemFiles = false)
    {
        const string root = "workspace";
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        RejectLinks(full);
        string wire = relative.Length == 0 ? root : root + "/" + relative;
        if (relative.EndsWith("/", StringComparison.Ordinal))
            throw HexLinkException.Invalid("A path in the workspace plan ends in a slash.");
        string path = HexLinkWorkspaceFiles.Resolve([new HexLinkFolder(root, full) { IncludeSystemFiles = includeSystemFiles }], wire);
        string spelled = Path.GetFullPath(Path.Combine(full, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!PlatformPaths.Same(path, spelled))
            throw HexLinkException.Invalid($"A link points elsewhere at {relative}.");
        RejectLinks(spelled);
        return spelled;
    }

    private static void RejectLinks(string path)
    {
        // macOS's standard temp and home aliases are outside the workspace. Check from its root down on each resolve.
        if ((new DirectoryInfo(path)).LinkTarget is not null || (new FileInfo(path)).LinkTarget is not null)
            throw HexLinkException.Invalid($"The destination {path} is a symbolic link or junction.");
    }

    internal static bool HasRepository(string directory) =>
        File.Exists(Path.Combine(directory, ".git")) || Directory.Exists(Path.Combine(directory, ".git"));

    internal static string? ReadHead(string repo, CancellationToken cancel)
    {
        GitResult head = GitProcess.Run(repo, ["rev-parse", "--verify", "--quiet", "HEAD"], cancel: cancel);
        if (head.Exit == 1)
            return null;
        return head.Ok && HexLinkGit.IsCommitId(head.Output.Trim())
            ? head.Output.Trim()
            : throw new InvalidOperationException($"{repo}: {HexLinkGit.ErrorOf(head)}");
    }

    internal static string? ReadBranch(string repo, CancellationToken cancel)
    {
        const string prefix = "refs/heads/";
        GitResult branch = GitProcess.Run(repo, ["symbolic-ref", "--quiet", "HEAD"], cancel: cancel);
        if (branch.Exit == 1)
            return null;
        string full = branch.Output.Trim();
        return branch.Ok && full.StartsWith(prefix, StringComparison.Ordinal) ? full[prefix.Length..]
            : throw new InvalidOperationException($"{repo}: {HexLinkGit.ErrorOf(branch)}");
    }

    internal static string Run(string directory, string[] args, CancellationToken cancel, string? input = null)
    {
        string[] arguments = OperatingSystem.IsWindows() ? ["-c", "core.longpaths=true", .. args] : args;
        GitResult result = GitProcess.Run(directory, arguments, input, patience: GIT_PATIENCE, unattended: true, cancel: cancel);
        return result.Ok ? result.Output : throw new InvalidOperationException($"{directory}, git {args[0]}: {HexLinkGit.ErrorOf(result)}");
    }

    private static async Task<long> ApplyWorkingFile(HexLinkPeer peer, string destination, FileTransfer transfer, bool bulk,
        bool dirty, CancellationToken cancel)
    {
        var file = transfer.Remote;
        if (!bulk)
        {
            byte[]? content = file is null ? null : await ReadSnapshot(peer, file, cancel);
            string path = Resolve(destination, transfer.Relative, transfer.IncludeSystemFiles);
            if (content is null || transfer.Before is null || dirty || !await MatchesCheckoutText(path, transfer.Before, content, cancel))
                await HexLinkFiles.CompareAndReplace(path, transfer.Relative, transfer.Before, content, cancel, file?.Executable);
            return content?.LongLength ?? 0;
        }

        return await peer.WhileProvisionView(async stop =>
        {
            if (file is null)
            {
                string delete = Resolve(destination, transfer.Relative, transfer.IncludeSystemFiles);
                await HexLinkFiles.CompareAndReplace(delete, transfer.Relative, transfer.Before, null, 0, null, stop);
                return 0L;
            }

            string stage = await peer.ReadProvisionBulk(file, stop);
            try
            {
                string path = Resolve(destination, transfer.Relative, transfer.IncludeSystemFiles);
                if (file.Size <= HexLinkFiles.MOST_READ && transfer.Before is { } expected && !dirty
                    && await MatchesCheckoutText(path, expected, await File.ReadAllBytesAsync(stage, stop), stop))
                    return file.Size;
                await using FileStream input = HexLinkFileTransfer.Read(stage);
                await HexLinkFiles.CompareAndReplace(path, transfer.Relative, transfer.Before, input, file.Size, file.Hash, stop, file.Executable);
                return file.Size;
            }
            finally { HexLinkGit.TryDelete(stage); }
        }, cancel);
    }

    private static async Task<bool> MatchesCheckoutText(string path, string expected, byte[] content, CancellationToken cancel)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096, useAsync: true);
            long length = stream.Length;
            if (length > HexLinkFiles.MOST_READ)
                return false;
            byte[] checkout = new byte[(int)length];
            await stream.ReadExactlyAsync(checkout, cancel);
            return stream.ReadByte() == -1 && HexLinkFiles.Hash(checkout) == expected && HexLinkSync.SameText(checkout, content);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static string UnderFolder(string wire, HexLinkFolder folder)
    {
        if (!wire.StartsWith(folder.Name + "/", StringComparison.Ordinal) || wire.Length <= folder.Name.Length + 1)
            throw HexLinkException.Invalid("A file in a manifest is outside the workspace folder.");
        return wire[(folder.Name.Length + 1)..];
    }

    private static string Relative(string prefix, string inside) => prefix.Length == 0 ? inside : prefix + "/" + inside;

    private static async Task<byte[]> ReadSnapshot(HexLinkPeer peer, HexLinkTreeFile file, CancellationToken cancel)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                HexLinkFile read = await peer.Read(file.Path, cancel);
                if (read.Hash != file.Hash)
                    throw new IOException($"{file.Path} changed on the host. Retry to get its latest contents.");
                return read.Bytes;
            }
            catch (HexLinkException e) when (e.Code == HexLinkErrors.BUSY && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), cancel);
            }
        }
    }
}
