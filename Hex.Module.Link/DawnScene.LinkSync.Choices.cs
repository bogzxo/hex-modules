using System.Text;
using System.Text.Json.Nodes;

namespace Hex.Module.Link;

// Kept sync choices, two-way tracking and local file writes from linked peers.
internal sealed partial class LinkController
{
    /* The choices kept */

    // The folders chosen to be synced with a device
    private List<string> LinkSyncChosen(string deviceId) => LinkSyncChosenIn(LinkSyncChoices(), deviceId);

    // The device and folder pairs whose sync was set up two-way and then pinned, kept beside the sync choices
    private const string LINK_SYNC_TWOWAY = "sync-twoway.json";

    internal static string LinkTwoWayKey(string deviceId, string folder) => deviceId + "\n" + folder.ToLowerInvariant();

    private HashSet<string> LinkSyncTwoWayKept()
    {
        string file = Path.Combine(linkKeys, LINK_SYNC_TWOWAY);
        try
        {
            if (linkKeys.Length > 0 && File.Exists(file) && JsonNode.Parse(File.ReadAllBytes(file)) is JsonArray kept)
                return [.. kept.Select(item => item?.GetValue<string>() ?? string.Empty).Where(item => item.Length > 0)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
        }

        return [];
    }

    internal bool LinkSyncTwoWay(string deviceId, string folder) => LinkSyncTwoWayKept().Contains(LinkTwoWayKey(deviceId, folder));

    private void LinkSyncMarkTwoWay(string deviceId, string folder)
    {
        if (linkKeys.Length == 0)
            return;
        lock (linkSyncGate)
        {
            HashSet<string> kept = LinkSyncTwoWayKept();
            if (!kept.Add(LinkTwoWayKey(deviceId, folder)))
                return;
            try
            {
                Directory.CreateDirectory(linkKeys);
                HexLinkFiles.WriteAtomic(Path.Combine(linkKeys, LINK_SYNC_TWOWAY),
                    Encoding.UTF8.GetBytes(new JsonArray([.. kept.Select(item => (JsonNode)item)]).ToJsonString()));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"[Hex] Link couldn't keep which syncs are two-way, {e.Message}");
            }
        }
    }

    // The folders chosen to be synced with a device and those with a sync running now, a sync restored at start or made by hand
    internal List<string> LinkSyncedWith(string deviceId)
    {
        List<string> synced = LinkSyncChosen(deviceId);
        lock (linkSyncGate)
        {
            foreach (LinkSyncEntry entry in linkSyncs.Values)
            {
                if (entry.DeviceId == deviceId && entry.Sync is not null && !synced.Contains(entry.Folder, PlatformPaths.Comparer))
                    synced.Add(entry.Folder);
            }
        }

        return synced;
    }

    private List<HexLinkSyncPause> LinkSyncPaused(string deviceId, IReadOnlyList<JsonObject>? choices = null)
    {
        IReadOnlyList<JsonObject> source = choices ?? LinkSyncChoices();
        var paused = new List<HexLinkSyncPause>();
        for (int i = 0; i < source.Count; i++)
        {
            JsonObject choice = source[i];
            if (HexLinkData.String(choice, "device", 200) == deviceId &&
                HexLinkData.Bool(choice, "enabled") == false &&
                HexLinkData.String(choice, "folder", 200) is { Length: > 0 } folder)
                paused.Add(new HexLinkSyncPause(folder, HexLinkData.String(choice, "stoppedBy", 120)));
        }
        return paused;
    }

    /// <summary>The folders a list of kept choices says are synced with a device.</summary>
    internal static List<string> LinkSyncChosenIn(IEnumerable<JsonObject> choices, string deviceId)
    {
        var chosen = new List<string>();
        foreach (JsonObject each in choices)
        {
            if (HexLinkData.String(each, "device", 200) == deviceId && HexLinkData.Bool(each, "enabled") != false
                && HexLinkData.String(each, "folder", 200) is { Length: > 0 } folder)
                chosen.Add(folder);
        }

        return chosen;
    }

    private List<JsonObject> LinkSyncChoices()
    {
        string file = Path.Combine(linkKeys, LINK_SYNC_CHOICES);
        try
        {
            if (linkKeys.Length > 0 && File.Exists(file) && JsonNode.Parse(File.ReadAllBytes(file)) is JsonObject kept)
                return [.. HexLinkData.Objects(kept, "syncs", 500).Select(each => (JsonObject)each.DeepClone())];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
        }

        return [];
    }

    // A device's folder kept as synced, or no longer
    private void LinkSyncRemember(string deviceId, string folder, bool on, string? stoppedBy = null, bool keepDisabled = true)
    {
        if (linkKeys.Length == 0)
            return;
        lock (linkSyncGate)
        {
            JsonObject kept = LinkSyncChoicesWith(LinkSyncChoices(), deviceId, folder, on, keepDisabled, stoppedBy);
            try
            {
                Directory.CreateDirectory(linkKeys);
                HexLinkFiles.WriteAtomic(Path.Combine(linkKeys, LINK_SYNC_CHOICES), Encoding.UTF8.GetBytes(kept.ToJsonString()));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"[Hex] Link couldn't keep which folders are synced, {e.Message}");
                return;
            }
        }
        link?.WorkspaceMoved();
        LinkMoved();
    }

    /// <summary>The kept choices with a device's folder turned on or off, once at most, as the file keeps them.</summary>
    internal static JsonObject LinkSyncChoicesWith(List<JsonObject> choices, string deviceId, string folder, bool on, bool keepDisabled = false,
        string? stoppedBy = null)
    {
        choices.RemoveAll(each => HexLinkData.String(each, "device", 200) == deviceId && PlatformPaths.Comparer.Equals(HexLinkData.String(each, "folder", 200) ?? string.Empty, folder));
        if (on || keepDisabled)
        {
            var choice = new JsonObject { ["device"] = deviceId, ["folder"] = folder, ["enabled"] = on };
            if (!on && !string.IsNullOrWhiteSpace(stoppedBy))
                choice["stoppedBy"] = stoppedBy.Length > 120 ? stoppedBy[..120] : stoppedBy;
            choices.Add(choice);
        }
        return new JsonObject { ["syncs"] = new JsonArray([.. choices.Select(each => (JsonNode)each)]) };
    }

    private static string LinkStoppedOn(HexLinkSyncPause pause, string device) =>
        Said("link.sync_stopped_on", ("by", pause.By ?? Said("link.sync_stopped_unknown")), ("device", device));

    private IEnumerable<(string Folder, string Reason)> LinkPausedSyncs(HexLinkPeer peer, IReadOnlyList<JsonObject>? choices = null) =>
        LinkSyncPaused(peer.Device.Id, choices).Select(pause => (pause.Folder, Reason: LinkStoppedOn(pause, LinkDevice?.Name ?? "this device")))
            .Concat(peer.PausedSyncFolders.Select(pause => (pause.Folder, Reason: LinkStoppedOn(pause, peer.Device.Name))))
            .DistinctBy(choice => choice.Folder, PlatformPaths.Comparer);

    /* Writing here what came from there */

    /// <summary>Writes a file from Link and refreshes a clean editor tab with the incoming text.</summary>
    internal async Task LinkWriteLocal(string fullPath, byte[] bytes)
    {
        LinkTabStamp before = await OnEditorForLink(() => LinkTabBeforeWrite(fullPath));
        if (before.Dirty)
            throw new HexLinkException(HexLinkErrors.CONFLICT, $"{fullPath} has unsaved changes in the editor.");
        await Task.Run(() => HexLinkFiles.WriteAtomic(fullPath, bytes));
        if (LinkText(bytes) is not { } text)
            return;
        await OnEditorForLink(() =>
        {
            LinkTakeIntoTab(fullPath, text, before);
            return true;
        });
    }

    internal async Task LinkRenameCase(string from, string to, string expected, CancellationToken cancel)
    {
        if (await OnEditorForLink(() => Context.Documents.Find(from) is { } open && HasChanges(open)).WaitAsync(cancel))
            throw new HexLinkException(HexLinkErrors.CONFLICT, "The file has unsaved changes in the editor.",
                new JsonObject { ["editor_dirty"] = true });
        await Task.Run(() => HexLinkTree.RenameCase(from, to, expected), cancel);
    }

    private LinkTabStamp LinkTabBeforeWrite(string full)
    {
        HexDocument? open = Context.Documents.Find(full);
        return new LinkTabStamp(open, open?.DiskText, open is not null && HasChanges(open));
    }

    // A queued editor refresh may arrive after a save, reload or close. Keep the newer document state in that case.
    private bool LinkTakeIntoTab(string full, string text, LinkTabStamp before)
    {
        if (before.Document is not { } open || !ReferenceEquals(Context.Documents.Find(full), open) ||
            open.DiskText != before.DiskText || open.Picture is not null || !open.IsText || text == open.DiskText)
            return false;
        if (HasChanges(open))
            return true;
        TakeFromDisk(open, text);
        return false;
    }
}
