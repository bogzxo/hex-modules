using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Hex.Module.Link;

// Claim write guards, agent edit notes, plan overlap advisories and MCP claim tools.
internal sealed partial class LinkController
{
    private static (string Name, JsonObject Schema) ClaimOverride() =>
        ("override_claim", McpSchema.Flag("Proceed after coordinating with the claim holder. The override is audited."));

    private McpToolResult? LinkClaimGuard(JsonObject args, IEnumerable<string> paths)
    {
        if (link is null)
            return null;
        int? chat = McpServer.CallingChat.Value;
        HexLinkDevice? inbound = HexLinkClaimCaller.Of(args);
        string actor = inbound?.Id ?? linkServices?.Device.Id ?? string.Empty;
        var blockers = new List<HexLinkClaim>();
        string[] checkedPaths = [.. paths];
        foreach (string path in checkedPaths)
        {
            blockers.AddRange(LinkClaimsAt(path).Where(LinkClaimBlocks(actor, chat)));
        }

        if (blockers.Count == 0)
        {
            // Remember which files MCP edits touched, so the editing claim they make can lapse once the buffer is idle.
            long stamp = System.Environment.TickCount64;
            foreach (string path in checkedPaths)
                linkMcpEdits[path] = stamp;
            return null;
        }
        if (args.Flag("override_claim"))
        {
            linkAudit?.Write("claim override", actor,
                $"chat {chat?.ToString(CultureInfo.InvariantCulture) ?? "external"}, {string.Join(", ", blockers.Select(claim => $"{claim.Wire} by {claim.DeviceId}/{claim.ChatId}").Distinct().Take(20))}");
            return null;
        }

        HexLinkClaim first = blockers[0];
        return McpToolResult.Error($"Claimed file {first.Wire} by {ClaimHolder(first)} ({first.Kind.ToString().ToLowerInvariant()}, {ClaimAge(first)}). "
            + $"{ClaimPlan(first)} Wait for release, {ClaimContact(first)} or work in a private work tree. "
            + "Use override_claim=true only after coordination. Overrides are audited.");
    }

    /// <summary>
    /// Whether a claim stops a write by <paramref name="actor"/> (a device id) from <paramref name="chat"/>: any other
    /// device's does, and this device's own only when another of its chats made it. What this device's own editor or user
    /// claims (no chat) never blocks its own agents, the notes still say who has it.
    /// </summary>
    internal static Func<HexLinkClaim, bool> LinkClaimBlocks(string actor, int? chat) =>
        claim => actor != claim.DeviceId || (claim.ChatId is not null && claim.ChatId != chat);

    private static string ClaimHolder(HexLinkClaim claim) => claim.ChatId is { } id
        ? $"#{id} '{claim.Holder}' on {claim.DeviceName}" : $"{claim.Holder} on {claim.DeviceName}";

    // One zone for every time said to an agent, local with its offset
    internal static string ClaimTime(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm:ss zzz", CultureInfo.InvariantCulture);

    internal static string ClaimAge(HexLinkClaim claim) =>
        (TimeSpan.FromMilliseconds(Math.Max(0, System.Environment.TickCount64 - claim.SinceTick)) is var age && age.TotalMinutes >= 1
            ? $"claimed {(int)age.TotalMinutes} min ago" : $"claimed {(int)age.TotalSeconds} s ago") + $", since {ClaimTime(claim.Since)}";

    /// <summary>What an agent is told when the file it changed is claimed by another device or held here, empty when neither.</summary>
    private string LinkEditNotes(string path)
    {
        var notes = new StringBuilder();
        if (LinkHeldFile(path) is { } held)
            notes.Append($" The file is held on this device since {ClaimTime(held.HeldAt)}{(held.HasIncoming ? $" and {held.IncomingFrom ?? "another device"} changed it too, see hex_link_hold update" : string.Empty)}, hex_link_hold submit sends it.");
        if (LinkRemoteHolderOf(path) is { } holder)
            notes.Append(' ' + Said("link.held_by_notice", ("device", holder.Name)));
        string? local = linkServices?.Device.Id;
        foreach (HexLinkClaim claim in LinkClaimsAt(path).Where(claim => claim.DeviceId != local).Take(3))
            notes.Append($" Claimed by {ClaimHolder(claim)} ({claim.Kind.ToString().ToLowerInvariant()}, {ClaimAge(claim)}).");
        return notes.ToString();
    }

    private static string ClaimPlan(HexLinkClaim claim)
    {
        string plan = claim.PlanStep is { Length: > 0 } step ? $"Its step \"{step}\" is {claim.PlanState ?? "open"}. " : string.Empty;
        if (claim.Eta is not { } eta)
            return plan + "ETA unknown.";
        return plan + $"ETA {ClaimTime(eta)}.";
    }

    private string ClaimContact(HexLinkClaim claim)
    {
        if (claim.ChatId is not { } chat)
            return "coordinate with the person who holds it,";
        object to = claim.DeviceId == linkServices?.Device.Id ? chat : $"{claim.DeviceId}:{chat}";
        return "coordinate with hex_agent_message " + new JsonObject
        {
            ["to"] = to is int id ? JsonValue.Create(id) : JsonValue.Create((string)to),
            ["kind"] = "question",
            ["text"] = "Can you let me know when this file is free?"
        }.ToJsonString() + ",";
    }

    private IEnumerable<string> LinkPlanOverlaps(HexAgentChat chat, HexAgentPlan plan)
    {
        if (link?.Claims is not { } exchange)
            yield break;
        string? localId = linkServices?.Device.Id;
        long now = System.Environment.TickCount64;
        var overlap = new Dictionary<(string Device, int? Chat, string? Step), (HexLinkClaim Claim, HashSet<string> Files)>();
        foreach (ClaimInput entry in PlanClaims(chat, plan, exchange.Folders))
        {
            foreach (HexLinkClaim claim in exchange.At(entry.Scope, entry.Draft.Key.Path, entry.Draft.Key.Prefix, now))
            {
                if (claim.DeviceId == localId)
                    continue;
                var key = (claim.DeviceId, claim.ChatId, claim.PlanStep);
                if (!overlap.TryGetValue(key, out var group))
                    overlap[key] = group = (claim, new HashSet<string>(StringComparer.Ordinal));
                group.Files.Add(entry.Draft.Key.Path);
            }
        }

        foreach (var (claim, files) in overlap.Values)
            yield return $"Also named by {ClaimHolder(claim)} ({claim.Kind.ToString().ToLowerInvariant()}): {string.Join(", ", files)}. "
                + $"{ClaimPlan(claim)} Agree who goes first with {ClaimContact(claim).TrimEnd(',')} and take other work meanwhile.";
    }

    private string LinkAgentClaimFiles(JsonObject args)
    {
        if (link?.Claims is not { } exchange)
            return string.Empty;
        HexLinkDevice? inbound = HexLinkClaimCaller.Of(args);
        string? local = linkServices?.Device.Id;
        IReadOnlyList<HexLinkClaim> claims = exchange.List(System.Environment.TickCount64);
        var groups = claims.Where(claim => claim.ChatId is not null && claim.DeviceId != local
            && (inbound is null || exchange.Subscribed(inbound.Id, claim.Scope))).GroupBy(claim => (claim.DeviceId, claim.ChatId));
        var text = new StringBuilder();
        foreach (var group in groups)
        {
            HexLinkClaim first = group.First();
            text.Append(ClaimHolder(first)).Append('\n').Append("  files ")
                .Append(string.Join(", ", group.Select(claim => claim.Wire + (claim.Prefix ? "/" : string.Empty)).Distinct().Take(8))).Append('\n');
        }
        return text.Length > 0 ? "\nLinked chats with claims:\n" + text : string.Empty;
    }

    private IEnumerable<HexMcpTool> LinkClaimTools() =>
    [
        new(new McpTool("hex_link_claims", "Coordinate edits with linked devices",
            "List current claims or take and release one advisory claim for the calling chat. Agents must coordinate before editing another holder's path.",
            McpSchema.Object([
                ("action", McpSchema.OneOf("What to do, list by default.", "list", "claim", "release", "status")),
                ("path", McpSchema.String("A shared file or directory path. Required for claim and release. Optional list filter.")),
                ("prefix", McpSchema.Flag("The path is a directory and includes all descendants.")),
                ("eta_seconds", McpSchema.Integer("Optional estimate until you finish, in seconds."))
            ])), LinkClaimTool, NeedsEditor: false, TakesCaller: true, Alongside: true)
    ];

    private IEnumerable<McpToolResult?> LinkClaimTool(JsonObject args)
    {
        if (link?.Claims is not { } exchange)
        {
            yield return McpToolResult.Error("Link is off.");
            yield break;
        }
        exchange.RefreshFolders();
        string action = args.String("action") ?? "list", supplied = args.String("path") ?? string.Empty;
        var target = ClaimPathOf(exchange.Folders, supplied, args.Flag("prefix"));
        if (action == "status")
        {
            string folders = string.Join('\n', exchange.Folders.Select(folder =>
                $"{folder.Scope.Folder}#{folder.Scope.Identity[..Math.Min(8, folder.Scope.Identity.Length)]}: "
                + (folder.PairedWith.Length > 0 ? $"synced with {string.Join('/', folder.PairedWith.Split('\n').Select(id => id[..Math.Min(8, id.Length)]))}"
                    : $"authority {folder.AuthorityId[..Math.Min(8, folder.AuthorityId.Length)]}")
                + (folder.Folder.Authority is { } pin ? $", pinned {pin.DeviceId[..Math.Min(8, pin.DeviceId.Length)]}" : ", not pinned")));
            string chosen = linkServices is null ? string.Empty : string.Join('\n', LinkPeers.Select(peer =>
                $"{peer.Device.Name}: we chose {string.Join('/', linkServices.ChosenSyncFolders(peer.Device.Id))}"));
            string routes = string.Join('\n', exchange.RouteStatus());
            yield return McpToolResult.Text($"Claim folders:\n{(folders.Length > 0 ? folders : "none")}"
                + $"\nSync choices:\n{(chosen.Length > 0 ? chosen : "none")}\nRoutes:\n{(routes.Length > 0 ? routes : "none")}"
                + $"\nExplicit claims here: {linkExplicitClaims.Count}. Board: {exchange.Board.List(System.Environment.TickCount64).Count}.");
            yield break;
        }
        if (action == "list")
        {
            if (supplied.Length > 0 && target is null)
            {
                yield return McpToolResult.Error("This path has no shared folder authority.");
                yield break;
            }
            long now = System.Environment.TickCount64;
            var claims = target is { } want ? exchange.At(want.Scope, want.Relative, want.Prefix, now) : exchange.List(now);
            yield return McpToolResult.Text(claims.Count == 0 ? "No current claims."
                : string.Join('\n', claims.Take(500).Select(claim => $"{claim.Wire}{(claim.Prefix ? "/" : string.Empty)}: {ClaimHolder(claim)}, {claim.Kind.ToString().ToLowerInvariant()}, {ClaimAge(claim)}. {ClaimPlan(claim)}"))
                    + (claims.Count > 500 ? $"\n{claims.Count - 500} more claims. Use path to narrow." : string.Empty)
                    + (exchange.Overflow ? "\nThe claim table reached its capacity. Some claims are missing." : string.Empty));
            yield break;
        }

        if (CallerOf(args) is not { } id || ChatById(id) is not { } chat)
        {
            yield return McpToolResult.Error("Only a Hex agent chat can claim or release, this call isn't from one.");
            yield break;
        }
        if (target is not { } requested)
        {
            yield return McpToolResult.Error(ClaimRefusal(exchange, supplied));
            yield break;
        }

        var key = new HexLinkClaimKey(requested.Relative, requested.Prefix, id, HexLinkClaimKind.Planned);
        if (action == "release")
        {
            bool removed = linkExplicitClaims.Remove((requested.Scope, key));
            linkClaimWait = 0;
            yield return McpToolResult.Text(removed ? $"Released {supplied}." : $"No explicit claim of yours for {supplied}.");
            yield break;
        }

        if (!linkExplicitClaims.ContainsKey((requested.Scope, key)) && linkExplicitClaims.Count >= HexLinkClaims.DEVICE_LIMIT)
        {
            yield return McpToolResult.Error("This device's explicit claim table is full.");
            yield break;
        }

        string? refused = LinkClaimRival(exchange, requested.Scope, requested.Relative, requested.Prefix, id, supplied);
        if (refused is not null)
        {
            yield return McpToolResult.Error(refused);
            yield break;
        }

        long? eta = args.Integer("eta_seconds") is >= 0 and <= 43200 and var seconds
            ? System.Environment.TickCount64 + seconds * 1000L : null;
        linkExplicitClaims[(requested.Scope, key)] = new HexLinkClaimDraft(key, ChatName(chat.Id), EtaTick: eta);
        linkClaimWait = 0;
        yield return McpToolResult.Text($"Claimed {supplied}. Release it when finished. Other holders keep their claims.");
    }

    // An explicit claim is refused when another device's editing claim or explicit claim already covers the path, so two
    // sides cannot both take it. The check reads the claim table every device converges on; the refusal names the holder.
    private string? LinkClaimRival(HexLinkClaimExchange exchange, HexLinkClaimScope scope, string relative, bool prefix, int chat, string supplied)
    {
        string? local = linkServices?.Device.Id;
        HexLinkClaim? rival = exchange.At(scope, relative, prefix, System.Environment.TickCount64).FirstOrDefault(claim =>
            claim.Kind != HexLinkClaimKind.Private && (claim.DeviceId != local || claim.ChatId is not null && claim.ChatId != chat)
            && (claim.Kind == HexLinkClaimKind.Editing || claim.PlanStep is null));
        return rival is null ? null : $"{supplied} is already claimed by {ClaimHolder(rival)} ({rival.Kind.ToString().ToLowerInvariant()}, {ClaimAge(rival)}). "
            + $"Wait for release or {ClaimContact(rival)} then try again.";
    }

    // Exactly which condition a path failed to meet for a claim, in the order they're checked
    private string ClaimRefusal(HexLinkClaimExchange exchange, string supplied)
    {
        HexLinkWorkspace workspace = linkServices?.Workspace ?? HexLinkWorkspace.Empty;
        string names = string.Join(", ", workspace.Folders.Select(folder => folder.Name));
        if (string.IsNullOrWhiteSpace(supplied))
            return "Say the path to claim.";
        string input = supplied.Trim().Replace('\\', '/');
        HexLinkFolder? inside = null;
        if (Path.IsPathFullyQualified(input))
            inside = workspace.Folders.Where(folder => PlatformPaths.IsUnder(Path.GetFullPath(input), folder.Path)).MaxBy(folder => folder.Path.Length);
        else
        {
            string first = input.Split('/')[0];
            inside = workspace.Folders.FirstOrDefault(folder => PlatformPaths.Comparer.Equals(folder.Name, first)) ?? workspace.Folders.FirstOrDefault();
        }
        if (inside is null)
            return $"{supplied} is in no folder of this workspace (folders: {(names.Length == 0 ? "none" : names)}).";
        if (exchange.Folders.All(each => !PlatformPaths.Comparer.Equals(each.Scope.Folder, inside.Name)))
        {
            string chosen = linkServices is null ? string.Empty : string.Join(", ", LinkPeers.Select(peer =>
                $"{peer.Device.Name}: {(linkServices.ChosenSyncFolders(peer.Device.Id).Count == 0 ? "no folder synced" : string.Join('/', linkServices.ChosenSyncFolders(peer.Device.Id)))}, "
                + $"its folders {(peer.Workspace.Folders.Count == 0 ? "none" : string.Join('/', peer.Workspace.Folders.Select(folder => folder.Name)))}"));
            return $"{inside.Name} has no claim scope: it has no pinned authority"
                + $" ({(inside.Authority is null ? "none" : "pinned")}) and no linked device keeps a folder of that name in sync with it"
                + $" ({(chosen.Length == 0 ? "no device is linked" : chosen)}). Sync it with Link: Sync Folder, or hex_link_authority it.";
        }
        return $"{supplied} is a path claims can't cover (ignored, hidden or not inside {inside.Name}).";
    }

    private IEnumerable<McpToolResult?> LinkClaimAgentMessage(JsonObject args)
    {
        if (HexLinkClaimCaller.Of(args) is not null || link is not { } links)
        {
            yield return McpToolResult.Error("Use the remote form from your own Hex. Link accepts only one relay hop.");
            yield break;
        }

        string device = args.String("device") ?? string.Empty;
        int? chat = args.Integer("to");
        if (args.String("to") is { } compound)
        {
            int colon = compound.LastIndexOf(':');
            if (colon > 0 && int.TryParse(compound[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int id))
            {
                device = compound[..colon];
                chat = id;
            }
        }
        if (chat is not > 0 || device.Length == 0 || string.IsNullOrWhiteSpace(args.String("text")))
        {
            yield return McpToolResult.Error("Give to as device:chat, or give device and a numeric to. Include a message.");
            yield break;
        }

        var message = new JsonObject { ["to"] = chat, ["kind"] = args.String("kind") ?? "finding", ["text"] = args.String("text") };
        HexLinkPeer? peer = LinkPeerOf(links.Peers, device, out string? why);
        string tool = "hex_agent_message";
        if (peer is null)
        {
            HexLinkClaim? claim = links.Claims.List(System.Environment.TickCount64).FirstOrDefault(claim =>
                claim.ChatId == chat && (claim.DeviceId.Equals(device, StringComparison.OrdinalIgnoreCase)
                    || claim.DeviceName.Equals(device, StringComparison.OrdinalIgnoreCase)));
            if (claim is not null && links.PeerOf(claim.Via) is { } authority)
            {
                peer = authority;
                tool = "hex_link_call";
                message = new JsonObject { ["device"] = claim.DeviceId, ["tool"] = "hex_agent_message", ["arguments"] = message };
            }
        }
        if (peer is null || !HexLinkAllowed.Has(peer.Granted, HexLinkRights.Steer))
        {
            yield return McpToolResult.Error(peer is null ? why ?? "The holder has no live route." : $"You need Steer on {peer.Device.Name} to send this message.");
            yield break;
        }

        Task<McpToolResult> sent = LinkCall(peer, tool, message, linkCancel?.Token ?? default, caller: null);
        while (!sent.IsCompleted)
            yield return null;
        yield return sent.IsCompletedSuccessfully ? sent.Result : McpToolResult.Error(sent.Exception?.GetBaseException().Message ?? "The message was cancelled.");
    }
}
