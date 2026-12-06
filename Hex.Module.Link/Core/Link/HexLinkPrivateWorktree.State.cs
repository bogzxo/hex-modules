using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Hex.Core;

internal sealed partial class HexLinkPrivateWorktree
{
    private async Task VerifyCheckout(Dictionary<string, FileVersion> expected, CancellationToken cancel, Func<string, bool> include)
    {
        Dictionary<string, FileVersion> current = await Current(cancel, include);
        foreach (var (wire, version) in expected)
        {
            if (current.GetValueOrDefault(wire)?.Hash == version.Hash)
                continue;
            // Checkout attributes may have adjusted line endings. Restore the exact snapshot bytes.
            byte[]? exact = await ReadBasis(wire, cancel);
            if (exact is null || HexLinkFiles.Hash(exact) != version.Hash)
                throw new IOException($"{wire} changed during the shared snapshot. Try again.");
            string other = HexLinkWorkspaceFiles.Resolve([shared with { Path = Root }], wire);
            await File.WriteAllBytesAsync(other, exact, cancel);
        }

        if (current.Keys.Any(wire => !expected.ContainsKey(wire)))
            throw new IOException("The private checkout contains paths outside the shared snapshot.");
    }

    private bool IsMaterialized(string wire) =>
        materialized.Contains(HexLinkWorktreeScope.Nearest(repositoryLayout, Relative(shared, wire)), PlatformPaths.Comparer);

    private async Task<Dictionary<string, FileVersion>> Current(CancellationToken cancel, Func<string, bool>? include = null, bool verify = false)
    {
        HexLinkManifest snapshot = await Task.Run(() => draftTree.PrivateManifest(_ =>
            include is null ? _ => true : path => include(shared.Name + "/" + path), cancel, verify), cancel);
        if (include is null && snapshot.Files.FirstOrDefault(file => !IsMaterialized(file.Path)) is { } unopened)
            throw new IOException($"'{unopened.Path}' belongs to a private repository that has not been opened. Save the file outside the tree, open its repository and reapply the edit.");
        return await Versions(shared with { Path = Root }, snapshot, cancel);
    }

    private IEnumerable<string> Changed(Dictionary<string, FileVersion> current)
    {
        HexIgnoreFile? rules = draftTree.LinkIgnore.Read();
        return current.Keys.Union(basis.Keys, StringComparer.Ordinal)
            .Where(path => current.GetValueOrDefault(path)?.Hash != basis.GetValueOrDefault(path)?.Hash)
            .Where(path => !IsIgnored(rules, path) && (current.ContainsKey(path) || draftTree.Gone(Relative(shared, path))))
            .Order(StringComparer.Ordinal);
    }

    private bool IsIgnored(HexIgnoreFile? rules, string wire) =>
        HexLinkIgnore.Matches(rules, Relative(shared, wire));

    private async Task<HexIgnoreFile?> ReadAuthorityRules(HexLinkManifest snapshot,
        Func<string, CancellationToken, Task<byte[]>>? readAuthority, CancellationToken cancel)
    {
        if (!snapshot.Certified || snapshot.Folder != shared.Name)
            throw new IOException("The working-tree snapshot is incomplete or belongs to a different folder.");
        string wire = shared.Name + "/" + HexLinkIgnore.FileName;
        if (snapshot.Files.FirstOrDefault(file => PlatformPaths.Comparer.Equals(file.Path, wire)) is not { } file)
            return null;
        RequirePublishSize(file.Path, file.Size);
        if (file.Hash is not { } hash || file.Unavailable)
            throw new GateCandidateChanged([file.Path]);

        byte[] bytes = await ReadGateAuthority(file.Path, new FileVersion(hash, file.Size), readAuthority, cancel);
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
        return HexLinkIgnore.Parse(Lines());

        IEnumerable<string> Lines()
        {
            while (reader.ReadLine() is { } line)
                yield return line;
        }
    }

    private async Task<byte[]?> ReadBasis(string wire, CancellationToken cancel)
    {
        if (!basis.TryGetValue(wire, out Basis? before))
            return null;
        Repository repo = repositories[before.Repository];
        return await repo.Git.ReadFile(before.Commit, Inside(repo.Path, Relative(shared, wire)), cancel);
    }

    private static async Task<byte[]?> ReadVersion(HexLinkFolder folder, string wire, FileVersion? version, CancellationToken cancel)
    {
        if (version is null)
            return null;
        RequirePublishSize(wire, version.Size);
        byte[] data = await HexLinkFiles.ReadSharedAsync(HexLinkWorkspaceFiles.Resolve([folder], wire), cancel);
        if (HexLinkFiles.Hash(data) != version.Hash)
            throw new IOException($"{wire} changed during comparison. Try again.");
        return data;
    }

    private static void RequirePublishSize(string wire, long size)
    {
        if (size > HexLinkFiles.MOST_READ)
            throw new HexLinkException(HexLinkErrors.TOO_BIG, $"{wire} exceeds the supported publication file size.");
    }

    private static async Task<Dictionary<string, FileVersion>> Versions(HexLinkFolder folder, HexLinkManifest snapshot, CancellationToken cancel,
        Func<string, bool>? include = null, bool skipUnavailable = false)
    {
        if (!snapshot.Certified || snapshot.Folder != folder.Name)
            throw new IOException("The working-tree snapshot is incomplete or belongs to a different folder.");
        var result = new Dictionary<string, FileVersion>(snapshot.Files.Count, StringComparer.Ordinal);
        foreach (HexLinkTreeFile file in snapshot.Files)
        {
            cancel.ThrowIfCancellationRequested();
            if ((include is not null && !include(file.Path)) || (skipUnavailable && file.Unavailable))
                continue;
            string? hash = file.Hash;
            if (hash is null)
            {
                using var stream = new FileStream(HexLinkWorkspaceFiles.Resolve([folder], file.Path), FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
            }
            result.Add(file.Path, new FileVersion(hash, file.Size, file.Text));
        }

        return result;
    }

    private void Save()
    {
        var repos = new JsonArray();
        foreach (Repository repo in repositories)
            repos.Add((JsonNode)new JsonObject { ["path"] = repo.Path, ["commit"] = repo.Commit });
        var files = new JsonObject();
        foreach (var (path, before) in basis)
            files[path] = new JsonObject { ["hash"] = before.Hash, ["repository"] = before.Repository, ["commit"] = before.Commit };
        var state = new JsonObject
        {
            ["source"] = Path.GetFullPath(shared.Path), ["folder"] = shared.Name,
            ["repositories"] = repos, ["layout"] = new JsonArray([.. repositoryLayout.Select(path => (JsonNode)JsonValue.Create(path)!)]),
            ["bases"] = files
        };
        if (draftMergeBases.Count != 0)
            state["draft_merge_bases"] = new JsonObject(draftMergeBases.Select(item =>
                new KeyValuePair<string, JsonNode?>(item.Key, JsonValue.Create(item.Value))));
        HexLinkFiles.WriteAtomic(State, Encoding.UTF8.GetBytes(state.ToJsonString()));
    }

    private static async Task<HexLinkPrivateWorktree> Load(HexLinkFolder shared, string home, string data, string state,
        Func<HexExcludes>? excludes, CancellationToken cancel)
    {
        var document = JsonNode.Parse(await File.ReadAllBytesAsync(state, cancel)) as JsonObject
            ?? throw new IOException("Invalid private worktree metadata.");
        string source = Path.GetFullPath(shared.Path);
        if (HexLinkData.String(document, "source", 4000) is not { } from || !PlatformPaths.Same(from, source) ||
            HexLinkData.String(document, "folder", 200) != shared.Name ||
            document["repositories"] is not JsonArray { Count: > 0 } repos || document["bases"] is not JsonObject files)
            throw new IOException("This private worktree belongs to a different shared folder.");

        var repositories = new Repository[repos.Count];
        for (int i = 0; i < repositories.Length; i++)
        {
            if (repos[i] is not JsonObject entry || HexLinkData.String(entry, "path", 4000) is not { } path ||
                HexLinkData.String(entry, "commit", 64) is not { } commit || !HexLinkGit.IsCommitId(commit) ||
                (i == 0 ? path.Length > 0 : path.Length == 0))
                throw new IOException("Invalid private repository metadata.");
            if (i > 0)
                HexLinkWorkspaceFiles.Resolve([new HexLinkFolder("work", Path.Combine(data, "tree"))], "work/" + path);
            repositories[i] = new Repository(path, commit, await HexLinkWorktreeGit.Open(ObjectDirectory(home, source, path), cancel));
        }

        var basis = new Dictionary<string, Basis>(StringComparer.Ordinal);
        foreach (var (path, node) in files)
        {
            if (node is not JsonObject row || HexLinkData.String(row, "hash", 64) is not { Length: 64 } hash ||
                HexLinkData.Int(row, "repository") is not int repository || repository < 0 || repository >= repositories.Length ||
                HexLinkData.String(row, "commit", 64) is not { } commit || !HexLinkGit.IsCommitId(commit))
                throw new IOException("Invalid private worktree base metadata.");
            basis.Add(path, new Basis(hash, repository, commit));
        }

        string[] layout = document["layout"] is JsonArray layoutRows
            ? [.. layoutRows.Select(row => row is JsonValue value && value.TryGetValue(out string? path) && path is not null
                ? path : throw new IOException("Invalid private repository layout."))]
            : [.. repositories.Select(repo => repo.Path)];
        if (layout.Length == 0 || layout[0] != "" || repositories.Any(repo => !layout.Contains(repo.Path, PlatformPaths.Comparer)))
            throw new IOException("Invalid private repository layout.");
        var draft = new HexLinkPrivateWorktree(shared, data, repositories, layout, basis, excludes);
        draft.LoadDraftMergeBases(document);
        return draft;
    }

    // Keep object stores shallow enough for Git for Windows, including its internal worktree paths.
    private static string ObjectDirectory(string home, string root, string repo) =>
        Path.Combine(home, "objects", HexLinkFiles.Hash(Encoding.UTF8.GetBytes(root + "\n" + repo))[..24]);

    private static string Relative(HexLinkFolder folder, string wire) =>
        wire.StartsWith(folder.Name + "/", StringComparison.Ordinal)
            ? wire[(folder.Name.Length + 1)..] : throw HexLinkException.Invalid("The path is outside the shared folder.");

    private static int RepositoryIndex(string[] paths, string relative)
    {
        string owner = HexLinkWorktreeScope.Nearest(paths, relative);
        return Array.FindIndex(paths, repo => PlatformPaths.Comparer.Equals(repo, owner));
    }

    private static string Inside(string repo, string relative) => repo.Length == 0 ? relative : relative[(repo.Length + 1)..];
}
