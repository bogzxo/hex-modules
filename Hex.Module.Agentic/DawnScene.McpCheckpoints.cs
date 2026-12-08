using System.Text;
using System.Text.Json.Nodes;

using Hex.Core.Git;
using Hex.Dawn;

namespace Hex.Module.Agentic;

// Agent-callable named checkpoints (hex_checkpoint_save / diff / restore) backed by HexCheckpoints git trees
// and synced cleanly with any open HexDocument editor buffers so agents can snapshot speculative edits and self-rollback.
internal sealed partial class AgenticController
{
    private sealed record NamedCheckpoint(string Label, IReadOnlyList<(string Top, string Tree)> Repos, long CreatedAt);

    // Named checkpoints per chat ID (0 for external clients)
    private readonly Dictionary<int, Dictionary<string, NamedCheckpoint>> namedCheckpoints = [];

    private IEnumerable<HexMcpTool> CheckpointTools() =>
    [
        new(new McpTool("hex_checkpoint_save", "Save a named working-tree checkpoint",
            "Snapshot every repository in the current workspace (including untracked non-ignored files, without touching git HEAD/index/stash) under a label so you can diff or restore safely later.",
            McpSchema.Object([
                ("label", McpSchema.String("Short label for this checkpoint (e.g. 'before-refactor'). Auto-generated if omitted."))])),
            CheckpointSave, Timeout: 180.0f, TakesCaller: true),

        new(new McpTool("hex_checkpoint_diff", "Diff workspace against a checkpoint",
            "Show files changed and unified diff since a named checkpoint (or the most recent checkpoint when label is omitted).",
            McpSchema.Object([
                ("label", McpSchema.String("Checkpoint label from hex_checkpoint_save; defaults to the latest checkpoint.")),
                ("paths", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Optional workspace-relative paths to limit the diff." }),
                ("max_chars", McpSchema.Integer("Maximum diff characters to return, 12000 by default."))]), ReadOnly: true),
            CheckpointDiff, Timeout: 120.0f, TakesCaller: true),

        new(new McpTool("hex_checkpoint_restore", "Restore workspace files to a checkpoint",
            "Restore modified files (and delete new files created after the checkpoint) back to a named checkpoint, updating any open editor buffers cleanly without touching git history.",
            McpSchema.Object([
                ("label", McpSchema.String("Checkpoint label to restore from (or 'latest').")),
                ("paths", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Optional subset of paths to restore; omit to restore every file changed since the checkpoint." })], "label")),
            CheckpointRestore, Timeout: 120.0f, TakesCaller: true)
    ];

    private int CheckpointOwner(JsonObject args) => CallerOf(args) ?? 0;

    private NamedCheckpoint? FindNamedCheckpoint(int owner, string? label)
    {
        if (!namedCheckpoints.TryGetValue(owner, out var map) || map.Count == 0)
            return null;
        if (string.IsNullOrWhiteSpace(label) || label.Equals("latest", StringComparison.OrdinalIgnoreCase))
            return map.Values.OrderByDescending(cp => cp.CreatedAt).FirstOrDefault();
        return map.GetValueOrDefault(label.Trim());
    }

    private string[] CheckpointFolders(JsonObject args)
    {
        if (CallerOf(args) is { } caller && ChatById(caller) is { } chat && LinkAgentFolder(chat) is { Length: > 0 } agentFolder)
            return [agentFolder];
        return [.. explorer.workspace.Folders];
    }

    private IEnumerable<McpToolResult?> CheckpointSave(JsonObject args)
    {
        int owner = CheckpointOwner(args);
        if (!namedCheckpoints.TryGetValue(owner, out var map))
            namedCheckpoints[owner] = map = new Dictionary<string, NamedCheckpoint>(StringComparer.OrdinalIgnoreCase);

        string label = args.String("label")?.Trim() is { Length: > 0 } given ? given : $"cp-{map.Count + 1}";
        string[] folders = CheckpointFolders(args);
        if (folders.Length == 0)
        {
            yield return McpToolResult.Error("No workspace folder is open to checkpoint.");
            yield break;
        }

        Task<List<(string Top, string Tree)>> taking = Task.Run(() =>
        {
            var tops = new HashSet<string>(PlatformPaths.Comparer);
            var made = new List<(string Top, string Tree)>();
            foreach (string folder in folders)
            {
                foreach (string top in HexCheckpoints.ReposOf(folder))
                {
                    if (tops.Add(top) && HexCheckpoints.Take(top) is { } tree)
                        made.Add((top, tree));
                }
            }
            return made;
        });

        while (!taking.IsCompleted)
            yield return null;

        List<(string Top, string Tree)> repos = taking.GetAwaiter().GetResult();
        if (repos.Count == 0)
        {
            yield return McpToolResult.Error("No git repositories found in the workspace to checkpoint.");
            yield break;
        }

        map[label] = new NamedCheckpoint(label, repos, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        string names = string.Join(", ", repos.Select(r => $"{Path.GetFileName(r.Top)} ({r.Tree[..8]})"));
        yield return McpToolResult.Text($"Saved checkpoint '{label}' across {repos.Count} repositor{(repos.Count == 1 ? "y" : "ies")}: {names}.");
    }

    private IEnumerable<McpToolResult?> CheckpointDiff(JsonObject args)
    {
        int owner = CheckpointOwner(args);
        NamedCheckpoint? cp = FindNamedCheckpoint(owner, args.String("label"));
        if (cp is null)
        {
            yield return McpToolResult.Error("No saved checkpoint found. Call hex_checkpoint_save first.");
            yield break;
        }

        IReadOnlyList<string>? requestedPaths = HexAgentPlan.FilesOf(args["paths"]);
        int maxChars = Math.Clamp(args.Integer("max_chars") ?? 12000, 500, 60000);

        Task<string> diffing = Task.Run(() =>
        {
            var sb = new StringBuilder($"Checkpoint '{cp.Label}':\n");
            int totalFiles = 0;
            int budget = maxChars;
            foreach (var (top, tree) in cp.Repos)
            {
                string repoName = Path.GetFileName(top);
                var (files, diff, error) = HexCheckpoints.DiffSince(top, tree, requestedPaths, budget);
                if (error is not null)
                {
                    sb.Append($"[{repoName}] error: {error}\n");
                    continue;
                }
                if (files.Count == 0)
                    continue;
                totalFiles += files.Count;
                sb.Append($"[{repoName}] {files.Count} file(s) changed:\n");
                foreach (var (status, rel) in files)
                    sb.Append($"  {status} {rel}\n");
                if (diff.Length > 0)
                {
                    sb.Append(diff).Append('\n');
                    budget = Math.Max(0, budget - diff.Length);
                }
            }
            if (totalFiles == 0)
                sb.Append("No changes since checkpoint.");
            return sb.ToString().TrimEnd();
        });

        while (!diffing.IsCompleted)
            yield return null;

        yield return McpToolResult.Text(diffing.GetAwaiter().GetResult());
    }

    private IEnumerable<McpToolResult?> CheckpointRestore(JsonObject args)
    {
        int owner = CheckpointOwner(args);
        NamedCheckpoint? cp = FindNamedCheckpoint(owner, args.String("label"));
        if (cp is null)
        {
            yield return McpToolResult.Error("No matching checkpoint found. Call hex_checkpoint_save first.");
            yield break;
        }

        IReadOnlyList<string>? requestedPaths = HexAgentPlan.FilesOf(args["paths"]);
        Task<(List<string> Restored, List<string> Errors)> restoring = Task.Run(() =>
        {
            var restored = new List<string>();
            var errors = new List<string>();
            foreach (var (top, tree) in cp.Repos)
            {
                IReadOnlyList<string> targets;
                if (requestedPaths is { Count: > 0 })
                {
                    targets = [.. requestedPaths
                        .Select(p => Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(top, p)))
                        .Where(full => full.StartsWith(top, PlatformPaths.Comparison))];
                }
                else
                {
                    var (files, _, diffErr) = HexCheckpoints.DiffSince(top, tree, null, maxDiffChars: 0);
                    if (diffErr is not null)
                    {
                        errors.Add($"{Path.GetFileName(top)}: {diffErr}");
                        continue;
                    }
                    targets = [.. files.Select(f => Path.Combine(top, f.RelativePath))];
                }

                foreach (string fullPath in targets)
                {
                    if (HexCheckpoints.Restore(top, tree, fullPath) is { } err)
                        errors.Add($"{fullPath}: {err}");
                    else
                        restored.Add(fullPath);
                }
            }
            return (restored, errors);
        });

        while (!restoring.IsCompleted)
            yield return null;

        var (restoredFiles, restoreErrors) = restoring.GetAwaiter().GetResult();

        // Synchronize open HexDocument editor buffers so restored files never leave stale dirty tabs behind.
        foreach (string fullPath in restoredFiles)
        {
            if (host.Context.Documents.Find(fullPath) is { } open && File.Exists(fullPath))
            {
                try
                {
                    string disk = File.ReadAllText(fullPath).Replace("\r\n", "\n");
                    host.Context.Documents.Rewrite(open, disk);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
            host.Languages.AgentFileWritten(fullPath);
        }

        var summary = new StringBuilder($"Restored {restoredFiles.Count} file(s) from checkpoint '{cp.Label}'.");
        if (restoreErrors.Count > 0)
            summary.Append($"\n{restoreErrors.Count} error(s):\n").Append(string.Join('\n', restoreErrors.Take(20)));
        yield return restoreErrors.Count > 0 && restoredFiles.Count == 0
            ? McpToolResult.Error(summary.ToString())
            : McpToolResult.Text(summary.ToString());
    }
}
