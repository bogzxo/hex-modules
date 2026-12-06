using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Skinning;

namespace Hex.Module.Link;

// Known devices list, LAN nearby list, activity log and shared UI helpers for the Devices window.
internal sealed partial class LinkController
{
    private readonly record struct LinkDevicesDrawCache(
        IReadOnlyList<LinkConflictShown> Conflicts,
        HashSet<string> DevicesWithConflicts,
        IReadOnlyList<LinkSyncShown> Syncs,
        IReadOnlyList<JsonObject> SyncChoices,
        IReadOnlyList<ProvisionedFolder> Provisioned,
        HashSet<string> LocalFolderNames);

    private (string Keys, bool Exists, long WriteTicks, long Length, List<ProvisionedFolder> Folders) linkProvisionedCache;

    private IReadOnlyList<ProvisionedFolder> LinkCachedProvisionedFolders()
    {
        if (linkKeys.Length == 0)
            return [];
        string file = Path.Combine(linkKeys, LINK_PROVISION_BINDINGS);
        var info = new FileInfo(file);
        bool exists = info.Exists;
        long ticks = exists ? info.LastWriteTimeUtc.Ticks : 0;
        long length = exists ? info.Length : 0;
        if (linkProvisionedCache.Folders is not null &&
            linkProvisionedCache.Keys == linkKeys &&
            linkProvisionedCache.Exists == exists &&
            linkProvisionedCache.WriteTicks == ticks &&
            linkProvisionedCache.Length == length)
            return linkProvisionedCache.Folders;
        List<ProvisionedFolder> loaded = LinkReadProvisionedFolders();
        linkProvisionedCache = (linkKeys, exists, ticks, length, loaded);
        return loaded;
    }

    /* The devices this one knows */

    private void DrawLinkDevices()
    {
        StackPanel devices = linkWindowDevices!;
        ClearRows(devices);
        linkOfflineRows.Clear();
        IReadOnlyList<HexLinkKnown> known = LinkKnown;
        devices.Add(LinkHeading(Said("link.devices_counts", ("connected", LinkPeers.Count.ToString(CultureInfo.InvariantCulture)),
            ("total", known.Count.ToString(CultureInfo.InvariantCulture)))));
        if (known.Count == 0)
        {
            var empty = devices.Add(new StackPanel { Fill = UIFill.Horizontal, Spacing = 5 });
            empty.Add(LinkLine(Said(LinkOn ? "link.devices_none" : "link.window_off_text")));
            // The Invite button is in the header above already, so it isn't offered twice
            if (!LinkOn)
                LinkActionRow(empty).Add(LinkButton(Said("link.devices_turn_on"), "plug", () => LinkSwitch(true))).Primary = true;
            return;
        }

        IReadOnlyList<LinkConflictShown> conflicts = LinkConflicts;
        var devicesWithConflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < conflicts.Count; i++)
            devicesWithConflicts.Add(conflicts[i].DeviceId);

        var localFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in explorer.workspace.Folders)
            localFolderNames.Add(Path.GetFileName(folder.TrimEnd('/', '\\')));

        var cache = new LinkDevicesDrawCache(
            conflicts,
            devicesWithConflicts,
            LinkSyncs,
            LinkSyncChoices(),
            LinkCachedProvisionedFolders(),
            localFolderNames);

        foreach (HexLinkKnown device in known.OrderBy(each => LinkPeerOf(each.Device.Id) is not null ? 0 : GetLinkDeviceConnection(each.Device.Id) is { Connecting: true } or { RetryAtUtc: not null } ? 1 : 2)
            .ThenBy(each => each.Shown, StringComparer.OrdinalIgnoreCase))
            devices.Add(LinkDeviceCard(device, cache));
    }

    /// <summary>The linked peer of a device, null when it isn't linked.</summary>
    internal HexLinkPeer? LinkPeerOf(string id)
    {
        IReadOnlyList<HexLinkPeer> peers = LinkPeers;
        for (int i = 0; i < peers.Count; i++)
        {
            if (peers[i].Device.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && !peers[i].IsClosed)
                return peers[i];
        }

        return null;
    }

    /// <summary>
    /// What a device may do after one of its switches was flipped: View is what Steer and Edit stand on, so ticking one of
    /// them ticks View with it and taking View away takes them. Autocomplete (Predict) stands alone, it sees no files:
    /// it neither needs View nor goes with it.
    /// </summary>
    internal static HexLinkRights LinkRightsToggled(HexLinkRights was, HexLinkRights right, bool on)
    {
        // Autocomplete and Serve AI stand alone, they see no files: neither needs View nor goes with it
        if (right is HexLinkRights.Predict or HexLinkRights.Ai)
            return on ? was | right : was & ~right;
        if (!on)
            return right == HexLinkRights.View ? was & (HexLinkRights.Predict | HexLinkRights.Ai) : was & ~right;
        return was | right | HexLinkRights.View;
    }

    /// <summary>Whether what's ticked is enough to pair or to be linked for: View, or Autocomplete or Serve AI on their own.</summary>
    internal static bool LinkRightsAnything(HexLinkRights rights) => (rights & (HexLinkRights.View | HexLinkRights.Predict | HexLinkRights.Ai)) != 0;

    // Forgetting asked about once, it can't come back without pairing again
    private void AskForgetDevice(HexLinkKnown known)
    {
        string yes = Said("link.forget_go");
        Context.Windows.Ask(Said("link.forget_ask_title", ("device", known.Shown)), Said("link.forget_ask_text", ("device", known.Shown)), [Said("link.pair_cancel"), yes], answer =>
        {
            if (answer == yes)
                LinkForget(known.Device.Id);
        }, risky: yes);
    }

    // A known device dialled at the addresses it was last at and those the LAN says, the first that answers kept
    private void LinkConnectKnown(HexLinkKnown known)
    {
        string id = known.Device.Id;
        var tries = LinkReconnectAddresses(known);
        if (tries.Length == 0 || linkManualDials.GetValueOrDefault(id)?.Connecting == true)
            return;
        var attempt = CancellationTokenSource.CreateLinkedTokenSource(linkCancel?.Token ?? CancellationToken.None);
        CancellationToken token = attempt.Token;
        var connecting = new LinkDeviceConnection(true, null, null, attempt);
        linkManualDials[id] = connecting;
        linkWindowStale = true;
        _ = Task.Run(async () =>
        {
            string? reason = null;
            foreach (var (host, port) in tries)
            {
                if (token.IsCancellationRequested)
                    break;
                try
                {
                    await LinkConnect(host, port, id, token);
                    reason = null;
                    break;
                }
                catch (Exception e)
                {
                    reason = e is HexLinkRefused refusal ? refusal.Reason : OneLine(e.Message, 150);
                }
            }

            PostLink(() =>
            {
                bool current = ReferenceEquals(linkManualDials.GetValueOrDefault(id), connecting);
                bool cancelled = token.IsCancellationRequested;
                attempt.Dispose();
                if (!current)
                    return;
                if (reason is null || cancelled)
                    linkManualDials.Remove(id);
                else
                {
                    linkManualDials[id] = new LinkDeviceConnection(false, null, reason);
                    Say(LinkDialFailureSaid(reason), error: true);
                }
                linkWindowStale = true;
            });
        });
    }

    /* The LAN */

    private void DrawLinkNearby()
    {
        if (linkWindowNearby is not { } nearby)
            return;
        ClearRows(nearby);
        nearby.Visible = linkDevicePage == LinkDevicePage.Join;
        if (!nearby.Visible)
            return;
        IReadOnlyList<HexLinkNearby> found = LinkNearby;
        nearby.Add(LinkHeading(Said("link.devices_nearby_heading")));
        if (!LinkOn || found.Count == 0)
        {
            nearby.Add(LinkLine(LinkNearbyOff is { } off ? Said("link.nearby_off", ("why", off)) : Said(LinkOn ? "link.devices_nearby_none" : "link.pair_off_text")));
            return;
        }

        // Precompute name collision tables once in O(N) so each row lookup is O(1).
        var cleanNameOwners = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        void RecordName(string? name, string id)
        {
            if (HexLinkNames.Clean(name) is not { } clean)
                return;
            if (!cleanNameOwners.TryGetValue(clean, out string? existing))
                cleanNameOwners[clean] = id;
            else if (existing is not null && !string.Equals(existing, id, StringComparison.OrdinalIgnoreCase))
                cleanNameOwners[clean] = null;
        }
        if (LinkDevice is { } me)
            RecordName(me.Name, me.Id);
        IReadOnlyList<HexLinkKnown> knownList = LinkKnown;
        for (int i = 0; i < knownList.Count; i++)
            RecordName(knownList[i].Device.Name, knownList[i].Device.Id);
        IReadOnlyList<HexLinkPeer> peers = LinkPeers;
        for (int i = 0; i < peers.Count; i++)
            RecordName(peers[i].Device.Name, peers[i].Device.Id);
        var seenRawNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicateRawNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < found.Count; i++)
        {
            RecordName(found[i].Name, found[i].Id8);
            if (!seenRawNames.Add(found[i].Name))
                duplicateRawNames.Add(found[i].Name);
        }

        foreach (HexLinkNearby heard in found)
        {
            HexLinkKnown? known = LinkKnownOf(heard);
            bool linked = known is not null && LinkPeerOf(known.Device.Id) is not null;
            var row = nearby.Add(new Panel { Fill = UIFill.Horizontal, Size = new Vector2(0, LINK_ROW) });
            // The addresses are for whoever wants them, in the tooltip
            string addresses = string.Join(", ", HexLinkAddresses.Preferred(heard.Addresses).Take(2)
                .Select(address => new System.Net.IPEndPoint(address, heard.Port).ToString()));
            var name = row.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 8, Anchor = Origin.Left, Pivot = Origin.Left });
            name.Add(new Label
            {
                Text = $"$(vm) [b]{UIRichText.Literal(OneLine(LinkNearbyLabel(heard, cleanNameOwners, duplicateRawNames), 34))}[/b]",
                TextScale = LINK_TEXT, Anchor = Origin.Left, Pivot = Origin.Left, Align = Origin.Left, Tooltip = addresses
            });
            // What is known of it beside its name: Hex hears no more of a device than its name and address, so the hint is
            // whether it's paired already or where it was found
            if (!LinkIsTailnet(heard))
                name.Add(new Label
                {
                    Text = UIRichText.Literal(Said(known is not null ? "link.nearby_paired" : "link.nearby_on_network")),
                    TextScale = LINK_SMALL, Dim = true, Anchor = Origin.Left, Pivot = Origin.Left, Align = Origin.Left
                });
            // Found by asking Tailscale rather than by mDNS: it has no device id, only a name and the tailnet's address
            if (LinkIsTailnet(heard))
                name.Add(new Badge { Text = Said("link.nearby_tailscale"), Tone = UIBadgeTone.Neutral, TextScale = LINK_SMALL, Anchor = Origin.Left, Pivot = Origin.Left, Tooltip = Said("link.nearby_tailscale_tip") });
            var end = row.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 8, Anchor = Origin.Right, Pivot = Origin.Right });
            if (linked)
                end.Add(new Badge { Text = Said("link.device_connected"), Tone = UIBadgeTone.Success, Dot = true, TextScale = LINK_SMALL, Anchor = Origin.Left, Pivot = Origin.Left });
            else if (known is not null)
                end.Add(LinkButton(Said("link.device_connect"), "plug", () => LinkConnectKnown(known)));
            else if (HexLinkAddresses.Preferred(heard.Addresses).FirstOrDefault() is { } first)
            {
                string host = HexLinkAddresses.Show(first);
                int port = heard.Port;
                end.Add(LinkButton(Said("link.devices_join_submit"), "add", () => JoinDevice(host, port))).Enabled = !linkJoining;
            }
        }
    }

    /* What happened */

    private void DrawLinkActivity()
    {
        StackPanel activity = linkWindowActivity!;
        ClearRows(activity);
        activity.Visible = linkActivityShown;
        if (!linkActivityShown)
            return;
        List<HexLinkAuditEntry> latest = LinkAuditLatest(LINK_ACTIVITY_LINES);
        if (latest.Count == 0)
        {
            activity.Add(LinkLine(Said("link.activity_none")));
            return;
        }

        IReadOnlyList<HexLinkKnown> known = LinkKnown;
        Dictionary<string, string>? knownNames = known.Count > 0 ? new Dictionary<string, string>(known.Count, StringComparer.OrdinalIgnoreCase) : null;
        if (knownNames is not null)
        {
            for (int i = 0; i < known.Count; i++)
                knownNames.TryAdd(known[i].Device.Id, known[i].Shown);
        }

        for (int i = latest.Count - 1; i >= 0; i--)
        {
            HexLinkAuditEntry entry = latest[i];
            string who = entry.Device.Length == 0 ? string.Empty
                : knownNames is not null && knownNames.TryGetValue(entry.Device, out string? shown) ? shown
                : entry.Device.Length > 8 ? entry.Device[..8] : entry.Device;
            bool loud = entry.Event is "refused" or "steer" or "edit" or "rights from";
            string line = $"{entry.Time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}  [b]{UIRichText.Literal(entry.Event)}[/b]  {UIRichText.Literal(who)}  {UIRichText.Literal(OneLine(entry.Detail, 160))}";
            activity.Add(new Label
            {
                Text = entry.Event == "refused" ? $"[color:{HexColour(LinkWarning)}]{line}[/color]" : line,
                TextScale = LINK_SMALL, Dim = !loud, Align = Origin.Left, Fill = UIFill.Horizontal, Tooltip = entry.Detail
            });
        }
    }

    /* Pieces */

    // A heading of a part of the window
    private static Label LinkHeading(string text) =>
        new() { Text = $"[b]{UIRichText.Literal(text)}[/b]", TextScale = LINK_HEADING, Align = Origin.Left, Fill = UIFill.Horizontal, Padding = new UIEdges(0, 8, 0, 0) };

    // A quiet line of explanation
    private static Label LinkLine(string text) =>
        new() { Text = UIRichText.Literal(text), TextScale = LINK_SMALL, Dim = true, Wrap = true, Align = Origin.Left, Fill = UIFill.Horizontal };

    // A button of a row, as wide as its words
    private Button LinkButton(string label, string icon, Action? pressed = null)
    {
        string shown = icon.Length > 0 ? $"$({icon}) {label}" : label;
        float wide = Skin is { } skin ? MathF.Ceiling(skin.Font.MeasureLine(shown, LINK_TEXT, Horizon.UI.Drawing.UITextStyle.None, default) + skin.ButtonPadding.Total.X + 14.0f) : 110.0f;
        return new Button { Label = label, Icon = icon, Size = new Vector2(wide, LINK_ROW), LabelScale = LINK_TEXT, Animated = false, Anchor = Origin.Left, Pivot = Origin.Left, OnPressed = pressed };
    }

    /// <summary>What a set of rights is as chips, View, Steer (in the warning tone) and Edit, a quiet "nothing" for none.</summary>
    private List<Badge> LinkRightsChips(HexLinkRights rights)
    {
        var chips = new List<Badge>();
        if (rights == HexLinkRights.None)
        {
            chips.Add(new Badge { Text = Said("link.rights_none"), Tone = UIBadgeTone.Neutral, TextScale = 0.11f, Anchor = Origin.Left, Pivot = Origin.Left });
            return chips;
        }

        foreach (string name in HexLinkTrust.RightsNames(rights))
        {
            var chip = new Badge
            {
                Text = Said("link.right_title_" + name), Icon = name == "steer" ? "warning" : string.Empty,
                Tone = name == "steer" ? UIBadgeTone.Warning : name is "edit" or "predict" ? UIBadgeTone.Info : UIBadgeTone.Neutral,
                TextScale = 0.11f, Anchor = Origin.Left, Pivot = Origin.Left, Tooltip = Said("link.right_means_" + name)
            };
            if (chip.Tone == UIBadgeTone.Info && Skin is { Palette.LightField: true } skin)
                chip.Colour = Vector4.Lerp(chip.ColourIn(skin), skin.Palette.Text, 0.55f);
            chips.Add(chip);
        }

        return chips;
    }

    private Vector4? LinkBadgeInfoColour => Skin is { Palette.LightField: true } skin ? skin.Palette.Link : null;

    /// <summary>
    /// The colour a chip of a tone is drawn in so its words read at 4.5:1 or better. The light looks put their tone
    /// colours on tinted chips at about 4:1, mixed a half toward the text colour they pass; the dark ones already do.
    /// </summary>
    private Vector4? LinkBadgeColour(UIBadgeTone tone)
    {
        if (Skin is not { } skin)
            return null;
        bool light = skin.Palette.LightField;
        Vector4? basis = tone switch
        {
            UIBadgeTone.Success => skin.Palette.Success,
            UIBadgeTone.Warning => skin.Palette.Warning,
            UIBadgeTone.Danger => skin.Palette.Error,
            UIBadgeTone.Info => light ? skin.Palette.Link : new Vector4(0.38f, 0.62f, 1.0f, 1.0f),
            _ => null
        };
        return basis is { } colour ? Vector4.Lerp(colour, skin.Palette.Text, light ? 0.5f : 0.4f) : null;
    }

    // Every chip of the window put right for the look, the ones given a colour of their own left as they are
    private void LinkReadableChips(UIComponent from)
    {
        foreach (UIComponent child in from.Children)
        {
            if (child is Badge { Colour: null } badge)
                badge.Colour = LinkBadgeColour(badge.Tone);
            LinkReadableChips(child);
        }
    }

    // TLS's version as people write it
    private static string LinkTlsSaid(System.Security.Authentication.SslProtocols tls) => tls switch
    {
        System.Security.Authentication.SslProtocols.Tls13 => "TLS 1.3",
        System.Security.Authentication.SslProtocols.Tls12 => "TLS 1.2",
        _ => tls.ToString()
    };

    // The warning colour of the look on now
    private Vector4 LinkWarning => Skin?.Palette.Warning ?? new Vector4(1.0f, 0.78f, 0.3f, 1.0f);

    /// <summary>
    /// A device's own colour, the one its caret is drawn in (DawnScene.LinkPresence), so its badge, its card's stripe, its
    /// section of the fleet and where its person is read as one machine.
    /// </summary>
    internal static Vector4 LinkDeviceTint(string id, UISkin? skin) => LinkDeviceColour(id);

    // Worker E supplies a reason and an explicit recovery action when its identity state lands.
    partial void LinkDeviceIdentityRecovery(ref string? reason, ref string? label, ref Action? recovery);
}
