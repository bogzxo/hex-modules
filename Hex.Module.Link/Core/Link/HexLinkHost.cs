using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Hex.Core;

/// <summary>
/// One link's answering half: what the device at the other end asks of this machine, answered from the editor's
/// services. Every request is checked against what the device may do here, read from the connection afresh each time,
/// so a right taken away in Link's window holds from its next request. Steer and Edit requests, and refusals, go to
/// the audit log. The asking half is <see cref="HexLinkPeer"/>; <see cref="HexLink"/> puts the two over one session.
/// </summary>
internal sealed partial class HexLinkHost : IDisposable
{
    /// <summary>The protocol's version, said in link/hello.</summary>
    public const int PROTOCOL = 1;

    // The most fleet/changed a second, and the same for each watched chat
    private static readonly TimeSpan FLEET_GAP = TimeSpan.FromMilliseconds(200), CHAT_GAP = TimeSpan.FromMilliseconds(200);

    private readonly HexLinkSession session;
    private readonly IHexLinkServices services;
    private readonly HexLinkCoalesce fleet;
    private volatile bool fleetAsked;

    public HexLinkHost(HexLinkSession session, IHexLinkServices services)
    {
        this.session = session;
        this.services = services;
        fleet = new HexLinkCoalesce(FLEET_GAP, SendFleet);
        Tunnels = new HexLinkTunnels(session, services);
        InstallFilePacks();
        RegisterPublicationReceiver();
    }

    /// <summary>Who's asking, as the connection proved it.</summary>
    public HexLinkDevice Device => session.Connection.Device;

    /// <summary>What the device may do here now.</summary>
    public HexLinkRights Rights => session.Connection.Rights;

    /// <summary>Where the device said it is, as it said it (presence/set), for <see cref="HexLink"/> to pass on.</summary>
    public Action<HexLinkHost, HexLinkPresence?>? PresenceSaid { get; set; }

    /// <summary>Whether a connected device supplies its own presence and therefore ignores relays about it.</summary>
    public Func<string, bool>? DirectlyLinked { get; set; }

    /// <summary>A request from the other end answered, or refused with why. What the session calls.</summary>
    public Task<JsonNode?> Handle(string method, JsonObject parameters, CancellationToken cancel)
    {
        if (parameters.ContainsKey("relay"))
        {
            if (HexLinkData.Object(parameters, "relay") is not { } relay
                || HexLinkData.Int(relay, "hops") != 1
                || HexLinkData.String(relay, "origin", 65) is not { Length: 64 } origin
                || !origin.All(char.IsAsciiHexDigit))
                throw HexLinkException.Invalid("The Link relay identity or hop count is invalid.");
            string name = HexLinkNames.Clean(HexLinkData.String(relay, "name", 100)) ?? origin;
            string operation = method == "tools/call" ? $"tool {HexLinkData.String(parameters, "name", 100)}" : Cut(method, 60);
            if (method is not ("doc2/wait" or "doc2/saved") && (method != "doc2/exchange" || parameters["ops"] is JsonArray { Count: > 0 }))
                services.Audit("relay", Device, $"{operation} for {name} ({origin}) via {Device.Name} ({Device.Id})");
        }
        return Dispatch(method, parameters, cancel);
    }

    private Task<JsonNode?> Dispatch(string method, JsonObject parameters, CancellationToken cancel) => method switch
    {
        "link/hello" => Task.FromResult<JsonNode?>(Hello()),
        "fleet/get" => Task.FromResult<JsonNode?>(FleetGet()),
        "chat/get" => ChatGet(parameters),
        "chat/watch" => ChatWatch(parameters),
        "chat/unwatch" => Task.FromResult<JsonNode?>(ChatUnwatch(parameters)),
        "claims/watch" => ClaimsWatch(parameters),
        "chat/answer" => ChatAnswer(parameters),
        "tools/list" => Task.FromResult<JsonNode?>(ToolsList()),
        "tools/call" => ToolsCall(parameters, cancel),
        "doc/join" or "doc/poll" or "doc/edit" => Task.FromResult<JsonNode?>(DocumentRequest(method, parameters)),
        "doc2/open" or "doc2/exchange" or "doc2/leave" or "doc2/save" or "doc2/agent" or "doc2/wait" or "doc2/saved" => Document2Request(method, parameters, cancel),
        "doc2/relay" => Document2Relay(parameters, cancel),
        "fs/list" => Task.FromResult<JsonNode?>(FsList(parameters)),
        "fs/read" => FsRead(parameters, cancel),
        "fs/write" => FsWrite(parameters, cancel),
        "fs/watch" => Task.FromResult<JsonNode?>(FsWatch(parameters)),
        "fs/unwatch" => Task.FromResult<JsonNode?>(FsUnwatch(parameters)),
        "fs/delete" => FsDeleteChecked(parameters, cancel),
        "sync/pack/read" => ReadFilePack(parameters, cancel),
        "sync/file/read" => ReadStreamedFile(parameters, cancel),
        "sync/file/resume" => ResumeStreamedWrite(parameters, cancel),
        "sync/file/delete" => DeleteStreamedFile(parameters, cancel),
        "authority/transfer" => AuthorityTransfer(parameters, cancel),
        "publish/status" => PublicationStatus(parameters, cancel),
        "publish/presence" => PublicationPresence(parameters, cancel),
        "sync/manifest" => SyncManifest(parameters, cancel),
        "sync/dirs" => SyncDirs(parameters, cancel),
        "sync/watch" => SyncWatch(parameters, cancel),
        "sync/unwatch" => Task.FromResult<JsonNode?>(SyncUnwatch(parameters)),
        "sync/flush" => SyncFlush(parameters),
        "sync/activate" => SyncActivate(parameters, cancel),
        "sync/provision-authority" => Task.FromResult<JsonNode?>(SyncProvisionAuthority(parameters)),
        "sync/resume-pair" => SyncResumeLegacyPair(parameters, cancel),
        "git/bundle" => GitBundle(parameters, cancel),
        "provision/bulk" => ProvisionBulk(parameters, cancel),
        "patch/offer" => PatchOffer(parameters),
        "predict/start" => PredictStart(parameters),
        "ai/models" => AiModelsAsk(cancel),
        "ai/start" => AiStart(parameters),
        "ports/list" or "ports/connect" or "ports/ready" or "ports/data" or "ports/close" => PortsRequest(method, parameters, cancel),
        _ => throw new HexLinkException(HexLinkErrors.METHOD_NOT_FOUND, $"A link has no {(method.Length > 60 ? method[..60] : method)}.")
    };

    /// <summary>A notification from the other end taken, true when it was this half's (presence), false to pass it to the peer.</summary>
    public bool Told(string method, JsonObject parameters)
    {
        if (method == "predict/cancel")
            return PredictCancel(parameters);
        if (method == "ai/cancel")
            return AiCancel(parameters);
        if (method == "git/cancel")
        {
            GitBundleCancel(parameters);
            return true;
        }
        if (method == "claims/delta")
            return ClaimsNotice(parameters);
        if (method == "ports/changed")
        {
            PortsChanged?.Invoke();
            return true;
        }
        if (method != "presence/set")
            return false;

        // A device that may not see here doesn't get to say where it is either
        if (!HexLinkAllowed.Has(Rights, HexLinkRights.View))
            return true;

        HexLinkPresence? presence = PresenceOf(parameters);
        if (HexLinkData.Object(parameters, "device") is { } passedOn)
        {
            // Another device's, passed on by the one at the other end: shown as said, never passed on again
            string id = HexLinkData.String(passedOn, "id", 80) ?? string.Empty;
            if (id.Length == 0 || id == services.Device.Id || id == Device.Id || DirectlyLinked?.Invoke(id) == true)
                return true;
            services.Presence(new HexLinkDevice(id, HexLinkData.String(passedOn, "name", 80) ?? id), presence);
            return true;
        }

        services.Presence(Device, presence);
        PresenceSaid?.Invoke(this, presence);
        return true;
    }

    partial void GitBundleCancel(JsonObject parameters);

    /// <summary>A presence read off the wire, null for nowhere.</summary>
    public static HexLinkPresence? PresenceOf(JsonObject said)
    {
        if (HexLinkData.String(said, "file", HexLinkFiles.MOST_PATH) is not { Length: > 0 } file)
            return null;
        JsonObject? pointer = HexLinkData.Object(said, "pointer");
        int? pointerLine = HexLinkData.Int(pointer, "line"), pointerColumn = HexLinkData.Int(pointer, "column");
        if (pointerLine is not >= 0 || pointerColumn is not >= 0)
            pointerLine = pointerColumn = null;
        JsonObject? selection = HexLinkData.Object(said, "selection");
        return new HexLinkPresence(file, Math.Max(0, HexLinkData.Int(said, "line") ?? 0), Math.Max(0, HexLinkData.Int(said, "column") ?? 0),
            HexLinkData.Int(selection, "line") is { } toLine && toLine >= 0 ? toLine : null,
            HexLinkData.Int(selection, "column") is { } toColumn && toColumn >= 0 ? toColumn : null,
            pointerLine, pointerColumn, SharedDocument: HexLinkData.Bool(said, "sharedDocument") == true);
    }

    /// <summary>A presence as the wire says it.</summary>
    public static JsonObject PresenceJson(HexLinkPresence? presence)
    {
        var said = new JsonObject { ["file"] = presence?.File };
        if (presence is null)
            return said;
        if (presence.SharedDocument)
        {
            said["sharedDocument"] = true;
            return said;
        }
        said["line"] = presence.Line;
        said["column"] = presence.Column;
        if (presence.ToLine is { } toLine && presence.ToColumn is { } toColumn)
            said["selection"] = new JsonObject { ["line"] = toLine, ["column"] = toColumn };
        if (presence.PointerLine is { } line && presence.PointerColumn is { } column)
            said["pointer"] = new JsonObject { ["line"] = line, ["column"] = column };
        return said;
    }

    /// <summary>
    /// Another device's presence passed on to the one at this link's end, when it may see here. Said with whose it is,
    /// which tells the other end it's passed on and not to pass it on again.
    /// </summary>
    public void PassOn(HexLinkDevice from, HexLinkPresence? presence)
    {
        if (!HexLinkAllowed.Has(Rights, HexLinkRights.View) || from.Id == Device.Id)
            return;
        JsonObject said = PresenceJson(presence);
        said["device"] = new JsonObject { ["id"] = from.Id, ["name"] = from.Name };
        session.TellLatest("presence/set", said, from.Id);
    }

    /// <summary>What the device may do here changed (Link's window), told to it at once.</summary>
    public void RightsMoved()
    {
        if (!HexLinkAllowed.Has(Rights, HexLinkRights.View))
            StopWatching();
        session.TellLatest("link/rights", new JsonObject { ["granted"] = HexLinkData.Words(Rights) });
        ServesMoved();
        Tunnels.RightsMoved();
    }

    // What's asked of a device's right for a method, refused (and logged) when it hasn't it
    private void Need(HexLinkRights right, string what)
    {
        if (HexLinkAllowed.Has(Rights, right))
            return;
        string needs = HexLinkData.Word(right);
        services.Audit("refused", Device, $"{what}, it needs \"{HexLinkData.Readable(needs)}\"");
        throw HexLinkException.NotAllowed(needs);
    }

    private JsonObject Hello()
    {
        HexLinkRights rights = Rights;
        HexLinkWorkspace workspace = HexLinkAllowed.Has(rights, HexLinkRights.View) ? services.Workspace : HexLinkWorkspace.Empty;
        JsonObject redial = services.RedialAdvertisement();
        return new JsonObject
        {
            ["protocol"] = PROTOCOL,
            ["device"] = HexLinkData.DeviceJson(services.Device),
            ["granted"] = HexLinkData.Words(rights),
            ["redial"] = redial,
            ["serves"] = Serves(),
            ["colour"] = services.DeviceColour,
            ["syncChosen"] = new JsonArray([.. (HexLinkAllowed.Has(rights, HexLinkRights.View) ? services.ChosenSyncFolders(Device.Id) : [])
                .Take(MOST_TREES).Select(folder => (JsonNode)folder)]),
            ["syncPaused"] = new JsonArray([.. (HexLinkAllowed.Has(rights, HexLinkRights.View) ? services.PausedSyncFolders(Device.Id) : [])
                .Take(MOST_TREES).Select(pause => new JsonObject { ["folder"] = pause.Folder, ["by"] = pause.By })]),
            ["workspace"] = new JsonObject
            {
                ["name"] = workspace.Name,
                ["folders"] = new JsonArray([.. workspace.Folders.Select(folder => (JsonNode)new JsonObject { ["name"] = folder.Name, ["authority"] = folder.Authority?.ToJson(), ["publish_gate"] = services.WorktreeGate(folder)?.Json() })]),
                ["repositories"] = new JsonArray([.. workspace.Repositories.Select(repository => (JsonNode)new JsonObject
                {
                    ["name"] = repository.Name,
                    ["branch"] = repository.Branch,
                    ["head"] = repository.Head
                })])
            }
        };
    }

    // The fleet as of the hub's last pump, and fleet/changed from now on
    private JsonObject FleetGet()
    {
        Need(HexLinkRights.View, "fleet/get");
        fleetAsked = true;
        return Fleet();
    }

    /// <summary>The hub moved (Dawn calls it when the hub pumps and the snapshot changed), sent on when the device asked for the fleet.</summary>
    public void FleetMoved()
    {
        if (fleetAsked)
            fleet.Poke();
    }

    private async Task SendFleet()
    {
        if (fleetAsked && HexLinkAllowed.Has(Rights, HexLinkRights.View))
            await session.TellAsync("fleet/changed", Fleet());
    }

    // The most of an agent's last reply a fleet row carries
    private const int MOST_REPLY = 2000;

    private JsonObject Fleet()
    {
        HexHubSnapshot snapshot = services.Fleet;
        IReadOnlyDictionary<int, HexLinkChatExtra> extras = services.FleetExtras;
        var rows = new JsonArray();
        foreach (HexHubRow row in snapshot.Rows.Values.OrderBy(row => row.Id))
        {
            HexLinkChatExtra? extra = extras.GetValueOrDefault(row.Id);
            rows.Add((JsonNode)new JsonObject
            {
                ["id"] = row.Id,
                ["name"] = row.Shown,
                ["agent"] = row.Agent,
                ["model"] = row.Model,
                ["parent"] = row.Parent,
                ["depth"] = row.Depth,
                ["state"] = row.State,
                ["reply"] = row.Reply.Length > MOST_REPLY ? "…" + row.Reply[^MOST_REPLY..] : row.Reply,
                ["seconds"] = row.Seconds,
                ["cost"] = row.Cost,
                ["version"] = row.Version,
                ["waiting"] = row.Approvals.Count > 0 || extra?.Waiting == true,
                ["approvals"] = row.Approvals.Count > 0 ? new JsonArray([.. row.Approvals.Select(approval => (JsonNode)new JsonObject
                    { ["request"] = approval.Number, ["title"] = approval.Title, ["detail"] = approval.Detail })]) : null,
                ["plan_step"] = extra?.PlanStep,
                ["started_by_you"] = HexLinkAgentManage.Owns(row, Device),
                ["starter_receipt"] = row.RouteLinkApprovals && row.LinkStarter is { } starter && starter.Device == Device.Id ? starter.Receipt : null
            });
        }

        return new JsonObject { ["version"] = snapshot.Version, ["rows"] = rows };
    }

    private JsonObject ToolsList()
    {
        Need(HexLinkRights.View, "tools/list");
        return new JsonObject
        {
            ["tools"] = new JsonArray([.. HexLinkAllowed.Tools(Rights, services.Tools.Tools).Select(tool => (JsonNode)tool.Describe(McpProtocol.Latest))])
        };
    }

    // A tool called the way MCP's tools/call is, behind the allow list and the device's rights
    private async Task<JsonNode?> ToolsCall(JsonObject parameters, CancellationToken cancel)
    {
        string name = HexLinkData.Need(parameters, "name", 100);
        if (HexLinkAllowed.Needs(name) is not { } right)
        {
            services.Audit("refused", Device, $"tool {name}, never over a link");
            throw new HexLinkException(HexLinkErrors.NOT_ALLOWED, $"{name} is never reachable over a link.", new JsonObject { ["needs"] = "never" });
        }

        Need(right, $"tool {name}");
        if (HexLinkAllowed.IsRelayTool(name) && parameters.ContainsKey("relay"))
            throw new HexLinkException(HexLinkErrors.NOT_ALLOWED, "Link permits one relay hop.", new JsonObject { ["needs"] = "one relay hop" });
        if (services.Tools.Tools.FirstOrDefault(tool => tool.Name == name) is not { } tool)
            throw HexLinkException.NotFound($"This Hex has no tool called {name}.");

        JsonObject arguments = HexLinkAllowed.Stripped((JsonObject)(HexLinkData.Object(parameters, "arguments") ?? []).DeepClone());
        arguments = HexLinkAllowed.Stripped(McpSchema.Normalize(tool.InputSchema, arguments));
        if (McpSchema.Check(tool.InputSchema, arguments) is { } wrong)
            return McpToolResult.Error($"{name} can't take those arguments. {wrong}").ToJson();

        if (name is "hex_agent_spawn" or "hex_agent_approve" or "hex_agent_wait")
        {
            int? chat = HexLinkData.Int(parameters, "starter_chat") is > 0 and var id ? id : null;
            string? receipt = HexLinkData.String(parameters, "starter_receipt", 32);
            HexLinkAllowed.SetAgentCall(arguments, new HexLinkAgentCall(Device, chat,
                Guid.TryParseExact(receipt, "N", out _) ? receipt : null));
        }

        // Managing a chat (stop, restart, rename, close, delete): the device's own chats on Steer, the rest on Manage
        string? managed = null;
        if (HexLinkAgentManage.Manages(name))
        {
            HexHubSnapshot fleet = services.Fleet;
            int? target = HexLinkData.Int(arguments, "id");
            string action = HexLinkAgentManage.Action(name, arguments);
            bool own = target is { } number && fleet.Rows.TryGetValue(number, out HexHubRow? row) && HexLinkAgentManage.Owns(row, Device);
            managed = HexLinkAgentManage.Describe(action, target, fleet, own);
            if (HexLinkAgentManage.Refusal(name, arguments, Device, Rights, fleet) is { } why)
            {
                services.Audit("manage refused", Device, $"{managed}: {why}");
                services.Notice($"{Device.Name} tried to {managed}. It was refused.");
                return McpToolResult.Error(why).ToJson();
            }
        }

        if (right != HexLinkRights.View)
            services.Audit(HexLinkData.Word(right), Device, $"tool {name} {Cut(arguments.ToJsonString(), 300)}");

        var fileRule = HexLinkAllowed.RemoteFileAllowed;
        Func<string, bool>? previousFile = fileRule.Value;
        var heldRead = HexLinkAllowed.RemoteHeldRead;
        var previousHeldRead = heldRead.Value;
        var relayOrigin = HexLinkAllowed.RelayOrigin;
        HexLinkDevice? previousOrigin = relayOrigin.Value;
        try
        {
            fileRule.Value = CanReachToolFile;
            heldRead.Value = name == "hex_read" && Folders.Any(folder => services.Holds(folder)?.Count > 0) ? ReadHeldBase : null;
            HexLinkAllowed.SetEditorFileRule(arguments, CanReachToolFile);
            HexLinkClaimCaller.Bind(arguments, Device);
            if (name == "hex_read" && HexLinkData.String(arguments, "path", HexLinkFiles.MOST_PATH) is { } readPath &&
                readPath.IndexOf('/') > 0 && HoldOf(readPath) is not null)
                arguments["path"] = ResolveToolFile(readPath);

            if (name is "hex_edit" or "hex_write" or "hex_edit_symbol" or "hex_rename" or "hex_git_diff")
            {
                string? path = HexLinkData.String(arguments, "path", HexLinkFiles.MOST_PATH + 1);
                if (string.IsNullOrWhiteSpace(path) && (name is "hex_edit" or "hex_write" or "hex_git_diff"))
                    throw HexLinkException.NotAllowed("a visible file path");
                if (path is { Length: > 0 })
                {
                    if (path.Length > HexLinkFiles.MOST_PATH)
                        throw HexLinkException.Invalid("The file path is too long.");
                    string full = ResolveToolFile(path);
                    if (name == "hex_git_diff" && !File.Exists(full))
                        throw HexLinkException.NotAllowed("a visible file for Git diff");
                    arguments["path"] = full;
                }
            }
            if (HexLinkAllowed.IsRelayTool(name))
            {
                services.Audit("relay", Device, $"{name} from {Device.Name} ({Device.Id})");
                relayOrigin.Value = Device;
            }

            McpToolResult result = await services.Tools.Call(name, arguments, cancel);
            if (managed is not null)
            {
                services.Audit(result.IsError ? "manage failed" : "manage", Device, $"{managed}: {Cut(result.AllText(), 200)}");
                if (!result.IsError)
                    services.Notice($"{Device.Name} did this to an agent here: {managed}.");
            }

            return result.ToJson();
        }
        catch (OperationCanceledException) when (!session.IsClosed)
        {
            return McpToolResult.Error($"{name} was cancelled.").ToJson();
        }
        catch (Exception e) when (e is not HexLinkException and not OperationCanceledException)
        {
            return McpToolResult.Error($"{name} went wrong, {e.Message}").ToJson();
        }
        finally
        {
            heldRead.Value = previousHeldRead;
            fileRule.Value = previousFile;
            relayOrigin.Value = previousOrigin;
        }
    }

    private bool CanReachToolFile(string path)
    {
        try
        {
            ResolveToolFile(path);
            return true;
        }
        catch (Exception e) when (e is HexLinkException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string ResolveToolFile(string path)
    {
        IReadOnlyList<HexLinkFolder> folders = Folders;
        HexExcludes excludes = services.Excludes;
        if (Path.IsPathFullyQualified(path))
        {
            string full = Path.GetFullPath(path);
            foreach (HexLinkFolder folder in folders.OrderByDescending(folder => folder.Path.Length))
            {
                if (PlatformPaths.IsUnder(full, folder.Path))
                {
                    string relative = HexExcludes.Relative(folder.Path, full);
                    return HexLinkWorkspaceFiles.Resolve(folders, relative.Length == 0 ? folder.Name : $"{folder.Name}/{relative}", excludes);
                }
            }
        }
        else if (folders.Count > 0)
        {
            string local = path.Replace('\\', '/');
            int slash = local.IndexOf('/');
            if (slash > 0 && folders.Any(folder => PlatformPaths.Comparer.Equals(folder.Name, local[..slash])))
                return HexLinkWorkspaceFiles.Resolve(folders, local, excludes);
            foreach (HexLinkFolder folder in folders)
            {
                string full = Path.Combine(folder.Path, path);
                if (File.Exists(full) || Directory.Exists(full))
                    return HexLinkWorkspaceFiles.Resolve(folders, $"{folder.Name}/{local}", excludes);
            }
            return HexLinkWorkspaceFiles.Resolve(folders, $"{folders[0].Name}/{local}", excludes);
        }
        throw HexLinkException.NotAllowed("a visible path inside the workspace");
    }

    // A patch offered, a card for the person here, the answer they gave
    private async Task<JsonNode?> PatchOffer(JsonObject parameters)
    {
        Need(HexLinkRights.View, "patch/offer");
        string title = HexLinkData.String(parameters, "title", 200) ?? "Changes";
        string diff = HexLinkData.Need(parameters, "diff", HexLinkFiles.MOST_READ);
        services.Audit("patch", Device, $"offered {title}, {diff.Length} characters");
        string answer = await services.PatchOffered(Device, title, diff);
        return new JsonObject { ["answer"] = answer is "applied" or "kept" ? answer : "discarded" };
    }

    private static string Cut(string text, int most) => text.Length > most ? text[..most] + "..." : text;

    /// <summary>Everything that runs for the link stopped, its watchers and timers.</summary>
    public void Dispose()
    {
        fleet.Dispose();
        Tunnels.Dispose();
        StopWatching();
        StopPredicting();
    }

    // The watches of chats and files let go of, when the link goes or may no longer see
    private void StopWatching()
    {
        services.Documents?.Rooms.Disconnect(this);
        fleetAsked = false;
        ForgetFetchedChats();
        foreach (var (_, watched) in chats)
            watched.Coalesce.Dispose();
        chats.Clear();
        Interlocked.Exchange(ref files, null)?.Dispose();
        StopTrees();
    }

    // The chats the device has open and what was last sent of each
    private readonly ConcurrentDictionary<int, WatchedChat> chats = new();
}
