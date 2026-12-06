using System.Text.Json.Nodes;
using Hex.Core.Git;

namespace Hex.Core;

internal sealed partial class HexLinkTree
{
    /// <summary>A manifest as the wire says it.</summary>
    public static JsonObject Json(HexLinkManifest manifest, int start = 0, int? end = null)
    {
        using var timing = HexLinkSyncTiming.Measure("manifest.serialize", (end ?? manifest.Files.Count) - start);
        var entries = new JsonArray();
        int stop = end ?? manifest.Files.Count;
        for (int at = start; at < stop; at++)
        {
            HexLinkTreeFile file = manifest.Files[at];
            var entry = new JsonObject { ["path"] = file.Path, ["size"] = file.Size };
            if (file.Unavailable)
                entry["unavailable"] = true;
            if (file.Big || file.Unavailable)
                entry["big"] = true;
            else
                entry["hash"] = file.Hash;
            Text(entry, file.Text, file.Eol);
            if (file.Executable is { } executable)
                entry["executable"] = executable;
            entries.Add((JsonNode)entry);
        }

        var said = new JsonObject { ["folder"] = manifest.Folder, ["head"] = manifest.Head, ["root"] = manifest.Root, ["entries"] = entries, ["complete"] = manifest.Certified };
        if (manifest.CaseSensitive is { } caseSensitive)
            said["case_sensitive"] = caseSensitive;
        if (NestedHeadsJson(manifest.NestedHeads) is { } heads)
            said["repositories"] = heads;
        if (manifest.Checkout is { } checkout)
            said["checkout"] = checkout;
        if (manifest.Authority is { } authority)
            said["authority"] = authority.ToJson();
        if (manifest.GitIssues is { Count: > 0 } issues)
            said["git_issues"] = GitIssuesJson(issues);
        if (manifest.ProvisionIssues is { Count: > 0 } problems)
            said["provision_issues"] = ProvisionIssuesJson(problems);
        if (manifest.IncludeSystemFiles)
            said["include_system_files"] = true;
        if (manifest.HeldPaths is { Count: > 0 } held)
            said["held_paths"] = StringArrayJson(held);
        if (manifest.ExcludedSystemFiles is { Count: > 0 } excluded)
            said["excluded_system_files"] = StringArrayJson(excluded);
        return said;
    }

    private static JsonArray StringArrayJson(IReadOnlyList<string> items)
    {
        var array = new JsonArray();
        for (int i = 0; i < items.Count; i++)
            array.Add((JsonNode)items[i]);
        return array;
    }

    /// <summary>A manifest read off the wire with limits, its paths only those of the folder it says.</summary>
    public static HexLinkManifest Of(JsonObject said)
    {
        string folder = HexLinkData.Need(said, "folder", 200);
        if (said["entries"] is not JsonArray entries)
            throw HexLinkException.Invalid("The peer sent a manifest without entries.");
        CheckCount(entries.Count);
        bool certified = HexLinkData.Bool(said, "complete") == true;
        if (said.ContainsKey("complete") && !certified)
            throw HexLinkException.Invalid("The peer reported an incomplete working-tree manifest.");
        if (!certified && entries.Count == MOST_FILES)
            throw new HexLinkException(HexLinkErrors.TOO_BIG, "The peer's manifest reached the legacy file limit and may be incomplete.");

        var files = new List<HexLinkTreeFile>(entries.Count);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        string prefix = folder + "/";
        foreach (JsonNode? node in entries)
        {
            if (node is not JsonObject entry ||
                HexLinkData.String(entry, "path", HexLinkFiles.MOST_PATH) is not { } path ||
                !path.StartsWith(prefix, StringComparison.Ordinal) || (certified && !Plain(path[prefix.Length..])) || !paths.Add(path))
            {
                if (certified)
                    throw HexLinkException.Invalid("The peer sent an invalid or duplicate manifest path.");
                continue;
            }

            bool unavailable = HexLinkData.Bool(entry, "unavailable") == true;
            bool big = unavailable || HexLinkData.Bool(entry, "big") == true;
            string? hash = big ? null : HexLinkData.String(entry, "hash", 64);
            if (!big && (hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigit)))
                throw HexLinkException.Invalid($"The peer sent an invalid manifest hash for {path}.");
            var (text, eol) = hash is null ? (null, null) : TextOf(entry);
            files.Add(new HexLinkTreeFile(path, hash, Math.Max(0, HexLinkData.Long(entry, "size") ?? 0), text, eol,
                HexLinkData.Bool(entry, "executable"), unavailable));
        }

        string? head = HexLinkData.String(said, "head", 64), root = HexLinkData.String(said, "root", 64);
        string? checkout = HexLinkData.String(said, "checkout", 64);
        if (checkout is not { Length: 64 } || !checkout.All(char.IsAsciiHexDigit))
            checkout = null;

        List<string>? excludedSystemFiles = null;
        foreach (string path in HexLinkData.Strings(said, "excluded_system_files", HexLinkSystemFiles.MaximumReported, HexLinkFiles.MOST_PATH))
        {
            if (path.Length + prefix.Length <= HexLinkFiles.MOST_PATH && Plain(path) && !HasControlChar(path) && HexLinkSystemFiles.Matches(path))
                (excludedSystemFiles ??= []).Add(path);
        }

        var heldPaths = new List<string>();
        foreach (string path in HexLinkData.Strings(said, "held_paths", MaximumHoldNotices, HexLinkFiles.MOST_PATH))
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal))
                heldPaths.Add(path);
        }

        return new HexLinkManifest(folder, head is not null && HexLinkGit.IsCommitId(head) ? head : null, files,
            root is not null && HexLinkGit.IsCommitId(root) ? root : null, certified, NestedHeadsOf(said),
            HexLinkData.Bool(said, "case_sensitive"), checkout, HexLinkAuthority.Of(HexLinkData.Object(said, "authority")), GitIssuesOf(said), ProvisionIssuesOf(said),
            HexLinkData.Bool(said, "include_system_files") == true, excludedSystemFiles is null ? null : [.. excludedSystemFiles],
            heldPaths.Count == 0 ? [] : [.. heldPaths]);
    }

    // A file's text hash and line ends said beside its hash, when it has them; a peer from before they were said sends
    // neither, and the sync reads the file instead
    private static void Text(JsonObject entry, string? text, string? eol)
    {
        if (text is null || eol is null)
            return;
        entry["text"] = text;
        entry["eol"] = eol;
    }

    // A text hash and line ends read off the wire, both or neither, only a hash and one of the three words
    private static (string? Text, string? Eol) TextOf(JsonObject entry)
    {
        string? text = HexLinkData.String(entry, "text", 64), eol = HexLinkData.String(entry, "eol", 8);
        return text is { Length: 64 } && text.All(char.IsAsciiHexDigit) && eol is "lf" or "crlf" or "none" ? (text.ToLowerInvariant(), eol) : (null, null);
    }

    /// <summary>A change of a watched tree as sync/changed says it.</summary>
    public static JsonObject ChangeJson(HexLinkTreeChange change)
    {
        if (change.Deleted)
            return new JsonObject { ["path"] = change.Path, ["deleted"] = true };
        var said = new JsonObject { ["path"] = change.Path };
        if (change.Unavailable)
            said["unavailable"] = true;
        if (change.Hash is null || change.Unavailable)
            said["big"] = true;
        else
            said["hash"] = change.Hash;
        if (change.PreviousPath is { } previous)
            said["previous"] = previous;
        Text(said, change.Text, change.Eol);
        said["size"] = change.Size;
        if (change.Executable is { } executable)
            said["executable"] = executable;
        return said;
    }

    /// <summary>A change read off sync/changed with limits, its path already checked to be of the folder.</summary>
    public static HexLinkTreeChange ChangeOf(string path, JsonObject said)
    {
        bool unavailable = HexLinkData.Bool(said, "unavailable") == true;
        if (!unavailable && HexLinkData.Bool(said, "deleted") == true)
            return new HexLinkTreeChange(path, null, Deleted: true);
        string? hash = unavailable ? null : HexLinkData.String(said, "hash", 64);
        var (text, eol) = hash is null ? (null, null) : TextOf(said);
        string? previous = HexLinkData.String(said, "previous", HexLinkFiles.MOST_PATH);
        return new HexLinkTreeChange(path, hash, Text: text, Eol: eol,
            PreviousPath: previous is not null && OnlyCase(path, previous) ? previous : null,
            Size: Math.Max(0, HexLinkData.Long(said, "size") ?? 0), Executable: HexLinkData.Bool(said, "executable"), Unavailable: unavailable);
    }
}
