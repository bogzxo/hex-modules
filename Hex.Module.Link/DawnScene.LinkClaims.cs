namespace Hex.Module.Link;

internal sealed partial class LinkController
{
    private sealed record ClaimInput(HexLinkClaimScope Scope, HexLinkClaimDraft Draft);
    private sealed record ClaimPlanCache(HexAgentPlan Plan, IReadOnlyList<HexLinkClaimFolder> Folders, ClaimInput[] Inputs);
    private sealed record ClaimEditorStamp(string Path, long Version, long LastEdit);
    private Dictionary<int, ClaimPlanCache> linkClaimPlans { get => LazyInitializer.EnsureInitialized(ref field, static () => []); }
    private Dictionary<HexDocument, ClaimEditorStamp> linkClaimEditors { get => LazyInitializer.EnsureInitialized(ref field, static () => []); }
    private Dictionary<(HexLinkClaimScope Scope, HexLinkClaimKey Key), HexLinkClaimDraft> linkExplicitClaims { get => LazyInitializer.EnsureInitialized(ref field, static () => []); }
    private Dictionary<string, ClaimInput> linkPrivateClaims { get => LazyInitializer.EnsureInitialized(ref field, static () => new(StringComparer.Ordinal)); }
    private Dictionary<(int Chat, string Step), (long Utc, long Monotonic)> linkClaimEtas { get => LazyInitializer.EnsureInitialized(ref field, static () => []); }
    private HexLink? linkClaimSession;
    private float linkClaimWait;
    private int linkClaimsSeenVersion;

    private HexLinkWorkspace LinkProvisionExport(string? selection)
    {
        if (linkServices is not { } services)
            return HexLinkWorkspace.Empty;
        foreach (HexLinkFolder folder in services.Workspace.Folders.Where(folder => selection is null || folder.Name == selection))
        {
            if (services.FolderAuthorities.Of(folder) is null)
                services.FolderAuthorities.Bind(folder, new HexLinkAuthority(services.Device.Id, 1), HexLinkAuthorityProvenance.Provisioned);
        }
        return services.Workspace;
    }

    private void LinkBindProvisionedFolders(HexLinkPeer source, IReadOnlyList<HexLinkFolder> folders)
    {
        if (linkServices is not { } services)
            throw new InvalidOperationException("Link stopped before the folder authority could be kept.");
        foreach (HexLinkFolder folder in folders)
        {
            HexLinkAuthority authority = folder.Authority
                ?? source.Workspace.Folders.FirstOrDefault(each => PlatformPaths.Comparer.Equals(each.Name, folder.Name))?.Authority
                ?? new HexLinkAuthority(source.Device.Id, 1);
            services.FolderAuthorities.Bind(folder, authority, HexLinkAuthorityProvenance.Provisioned);
        }
    }

    private void SetLinkClaimSession(HexLink? current)
    {
        if (linkClaimSession == current)
            return;
        linkClaimSession = current;
        linkClaimsIdle = false;
        linkExplicitClaims.Clear();
        linkPrivateClaims.Clear();
        linkClaimPlans.Clear();
        linkClaimEditors.Clear();
        linkClaimEtas.Clear();
    }

    // What the last look at the claims found: nothing to claim, and what it was looked at from (see UpdateLinkClaims)
    private bool linkClaimsIdle;
    private int linkClaimsSignature;

    private void UpdateLinkClaims(float dt)
    {
        if (link is not { } current || (linkClaimWait -= dt) > 0)
            return;
        // With nobody linked there is nobody to tell and nobody racing for a claim: looked at a quarter as often, and at once
        // (LinkJoined moves the link version) when somebody links
        bool noPeers = LinkPeers.Count == 0;
        bool versionMoved = linkClaimsSeenVersion != LinkVersion;
        linkClaimWait = noPeers && !versionMoved ? 2.0f : 0.5f;
        linkClaimsSeenVersion = LinkVersion;
        SetLinkClaimSession(current);

        HexLinkClaimExchange exchange = current.Claims;
        if (noPeers && linkClaimsIdle && !versionMoved)
        {
            if (exchange.Folders.Count == 0)
                return;
        }
        else
        {
            exchange.RefreshFolders();
            if (exchange.Folders.Count == 0)
                return;
        }

        // Nothing to claim last time and nothing that claims anything moved since (no tab typed in or saved, no claim made, no
        // plan going): the answer is the same empty one, so it's not worked out again. Time only takes claims away.
        bool planning = false;
        foreach (HexAgentChat chat in agentChats)
        {
            if (chat.Plan is { Unfinished: true })
            {
                planning = true;
                break;
            }
        }

        var seen = new HashCode();
        foreach (HexDocument tab in documents)
        {
            if (tab is not { IsText: true, Path: { } tabPath, DiffOf: null })
                continue;
            seen.Add(tab);
            seen.Add(tab.Modified);
            seen.Add(tab.Editor.Document.Version);
            seen.Add(tabPath);
            seen.Add(LinkLiveOf(tab)?.LocalEditVersion);
        }
        seen.Add(linkExplicitClaims.Count);
        seen.Add(linkPrivateClaims.Count);
        seen.Add(linkMcpEdits.Count);
        seen.Add(linkEditingReleased.Count);
        seen.Add(exchange.Folders);
        int claimSignature = seen.ToHashCode();
        if (linkClaimsIdle && !planning && claimSignature == linkClaimsSignature)
            return;

        long now = System.Environment.TickCount64;
        var drafts = new Dictionary<HexLinkClaimScope, Dictionary<HexLinkClaimKey, HexLinkClaimDraft>>();
        foreach (var (key, draft) in linkExplicitClaims)
            Add(key.Scope, draft);
        foreach (ClaimInput claim in linkPrivateClaims.Values)
            Add(claim.Scope, claim.Draft);

        foreach (HexDocument tab in documents)
        {
            if (tab is not { IsText: true, Path: { } path, DiffOf: null })
                continue;
            // A shared document changes as the others type into it: only a change made here is this device editing
            LinkLiveDocument? live = LinkLiveOf(tab);
            if (live is not null && !tab.Modified)
                live.LocalEditVersion = 0;
            long version = live is null ? tab.Editor.Document.Version : live.LocalEditVersion;
            linkClaimEditors.TryGetValue(tab, out ClaimEditorStamp? was);
            long edit = was?.LastEdit ?? 0;
            bool typed = live is null || live.LocalEditVersion != 0;
            if (tab.Modified && typed && (was is null || was.Version != version || was.Path != path))
                edit = now;
            if (was is null || was.Path != path || was.Version != version || was.LastEdit != edit)
                linkClaimEditors[tab] = new ClaimEditorStamp(path, version, edit);
            bool held = tab.Modified && typed;
            if (held && LinkEditingClaimLapsed(path, edit, now))
                held = false;
            // Released by hand: not claimed again until the buffer changes again or is saved
            if (linkEditingReleased.TryGetValue(path, out long releasedAt))
            {
                if (tab.Modified && version == releasedAt)
                {
                    held = false;
                    edit = 0;
                }
                else
                    linkEditingReleased.Remove(path);
            }

            if ((held || edit > 0 && now - edit < 5_000) && ClaimPathOf(exchange.Folders, path, false) is { } shared)
                Add(shared.Scope, new HexLinkClaimDraft(new HexLinkClaimKey(shared.Relative, false, null, HexLinkClaimKind.Editing),
                    System.Environment.UserName));
        }
        // A stamp only matters while its buffer's claim can lapse (the lease and a few seconds); older ones are let go
        if (linkMcpEdits.Count > 0)
        {
            List<string>? staleMcp = null;
            foreach (var (path, stamp) in linkMcpEdits)
            {
                if (now - stamp > 10 * 60_000)
                    (staleMcp ??= []).Add(path);
            }
            if (staleMcp is not null)
            {
                for (int i = 0; i < staleMcp.Count; i++)
                    linkMcpEdits.Remove(staleMcp[i]);
            }
        }

        if (linkClaimEditors.Count > 0)
        {
            List<HexDocument>? staleEditors = null;
            foreach (HexDocument tab in linkClaimEditors.Keys)
            {
                if (!documents.Contains(tab))
                    (staleEditors ??= []).Add(tab);
            }
            if (staleEditors is not null)
            {
                for (int i = 0; i < staleEditors.Count; i++)
                    linkClaimEditors.Remove(staleEditors[i]);
            }
        }

        foreach (HexAgentChat chat in agentChats)
        {
            if (chat.Plan is not { Unfinished: true } plan)
                continue;
            foreach (ClaimInput entry in PlanClaims(chat, plan, exchange.Folders))
                Add(entry.Scope, entry.Draft);
        }
        if (linkClaimPlans.Count > 0)
        {
            List<int>? stalePlans = null;
            foreach (int id in linkClaimPlans.Keys)
            {
                if (ChatById(id)?.Plan is not { Unfinished: true })
                    (stalePlans ??= []).Add(id);
            }
            if (stalePlans is not null)
            {
                for (int i = 0; i < stalePlans.Count; i++)
                    linkClaimPlans.Remove(stalePlans[i]);
            }
        }

        if (exchange.Update(drafts))
            linkDirty = true;
        linkClaimsIdle = drafts.Count == 0 && !planning;
        linkClaimsSignature = claimSignature;

        void Add(HexLinkClaimScope scope, HexLinkClaimDraft draft)
        {
            if (!drafts.TryGetValue(scope, out var entries))
                drafts[scope] = entries = [];
            entries.TryAdd(draft.Key, draft);
        }
    }

    // Editing claims the person let go of by hand, by path, with the version of the buffer they were let go at
    private Dictionary<string, long> linkEditingReleased { get => LazyInitializer.EnsureInitialized(ref field, static () => new(PlatformPaths.Comparer)); }

    private Dictionary<string, long> linkMcpEdits { get => LazyInitializer.EnsureInitialized(ref field, static () => new(PlatformPaths.Comparer)); }

    /// <summary>
    /// Whether the editing claim of a modified tab has lapsed: its last change came from an MCP edit (the guard saw the
    /// call just before the buffer changed) and nothing has touched it for a whole lease. A tab the person typed in
    /// keeps its claim for as long as it is unsaved.
    /// </summary>
    internal static bool LinkEditingClaimLapsed(long mcpStamp, long lastEdit, long now) =>
        mcpStamp > 0 && lastEdit - mcpStamp is >= -1_000 and < 3_000 && now - lastEdit >= HexLinkClaims.LEASE_MS;

    private bool LinkEditingClaimLapsed(string path, long lastEdit, long now) =>
        linkMcpEdits.TryGetValue(path, out long stamp) && LinkEditingClaimLapsed(stamp, lastEdit, now);

    private ClaimInput[] PlanClaims(HexAgentChat chat, HexAgentPlan plan, IReadOnlyList<HexLinkClaimFolder> folders)
    {
        if (linkClaimPlans.TryGetValue(chat.Id, out ClaimPlanCache? cached)
            && ReferenceEquals(cached.Plan, plan) && ReferenceEquals(cached.Folders, folders))
            return cached.Inputs;

        var claims = new List<ClaimInput>();
        foreach (HexPlanItem step in plan.Items.Where(step => step.Open && step.Files is not null).OrderBy(step => step.State != HexPlanState.Doing))
        {
            foreach (string named in step.Files!)
            {
                if (ClaimPathOf(folders, named, named.EndsWith('/') || named.EndsWith('\\')) is not { } path)
                    continue;
                var key = new HexLinkClaimKey(path.Relative, path.Prefix, chat.Id, HexLinkClaimKind.Planned);
                claims.Add(new ClaimInput(path.Scope, new HexLinkClaimDraft(key, ChatName(chat.Id), OneLine(step.Text, 120),
                    step.State.ToString().ToLowerInvariant(), ClaimEta(chat.Id, step))));
            }
        }

        ClaimInput[] found = [.. claims];
        linkClaimPlans[chat.Id] = new ClaimPlanCache(plan, folders, found);
        return found;
    }

    private long? ClaimEta(int chatId, HexPlanItem step)
    {
        if (step.EtaAt <= 0)
            return null;
        var key = (chatId, step.Id ?? step.Text);
        if (!linkClaimEtas.TryGetValue(key, out var was) || was.Utc != step.EtaAt)
            linkClaimEtas[key] = was = (step.EtaAt,
                System.Environment.TickCount64 + Math.Max(0, step.EtaAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        return was.Monotonic;
    }

    private static (HexLinkClaimScope Scope, string Relative, bool Prefix)? ClaimPathOf(IReadOnlyList<HexLinkClaimFolder> folders,
        string supplied, bool prefix)
    {
        if (folders.Count == 0 || string.IsNullOrWhiteSpace(supplied))
            return null;

        try
        {
            string input = supplied.Trim().Replace('\\', '/'), full;
            if (Path.IsPathFullyQualified(input))
                full = Path.GetFullPath(input);
            else
            {
                int slash = input.IndexOf('/');
                string first = slash < 0 ? input : input[..slash];
                HexLinkClaimFolder? named = folders.FirstOrDefault(folder => PlatformPaths.Comparer.Equals(folder.Scope.Folder, first));
                if (named is not null && (slash >= 0 || prefix))
                    full = Path.GetFullPath(Path.Combine(named.Folder.Path, slash < 0 ? string.Empty : input[(slash + 1)..]));
                else
                    full = Path.GetFullPath(Path.Combine(folders[0].Folder.Path, input));
            }

            HexLinkClaimFolder? owner = folders.Where(folder => PlatformPaths.IsUnder(full, folder.Folder.Path))
                .MaxBy(folder => folder.Folder.Path.Length);
            if (owner is null)
                return null;

            string relative = HexExcludes.Relative(owner.Folder.Path, full);
            bool folderPrefix = prefix || relative.Length == 0;
            if (!HexLinkClaims.ValidPath(relative, folderPrefix) ||
                HexLinkIgnore.Matches(HexLinkIgnore.ForRoot(owner.Folder.Path).Read(), relative, folderPrefix))
                return null;
            return (owner.Scope, relative, folderPrefix);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal IReadOnlyList<HexLinkClaim> LinkClaimsAt(string absolutePath)
    {
        if (link?.Claims is not { } exchange)
            return [];
        long now = System.Environment.TickCount64;
        return ClaimPathOf(exchange.Folders, absolutePath, false) is { } path ? exchange.At(path.Scope, path.Relative, false, now) : [];
    }

    internal bool LinkOpenClaimDocument(HexLinkClaim claim)
    {
        if (claim.Prefix)
            return false;
        HexLinkPeer? peer = link?.PeerOf(claim.DeviceId) ?? link?.PeerOf(claim.Via);
        if (peer is null || !HexLinkAllowed.Has(peer.Granted, HexLinkRights.View))
            return false;
        LinkDocumentJoin(peer, claim.Wire);
        return true;
    }
}
