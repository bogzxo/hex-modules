using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Hex.Core.Git;

namespace Hex.Module.Link;

// Picking, browsing and searching another machine's workspace files and symbols.
internal sealed partial class LinkController
{
    /* Picking a file of another machine's */

    // A device's workspace browsed a folder at a time, or searched, the file picked opened
    internal static string? LinkSyncedLocalFile(HexLinkFolder synced, IReadOnlyList<HexLinkFolder> current, string wire)
    {
        // Root labels can be reassigned when same-basename workspaces are opened or reordered.
        if (!current.Any(folder => PlatformPaths.Same(folder.Path, synced.Path)))
            return null;

        try
        {
            string local = HexLinkWorkspaceFiles.Resolve([synced], wire);
            return File.Exists(local) ? local : null;
        }
        catch (HexLinkException)
        {
            return null;
        }
    }

    internal static bool LinkHasRemoteSymbols(HexLinkPeer peer) =>
        HexLinkAllowed.Has(peer.Granted, HexLinkRights.View) && peer.Tools.Any(tool => tool.Name == "hex_symbols");

    private void LinkOpenRemoteCommand(HexLinkPeer peer) => LinkBrowseRemote(peer, string.Empty);

    private void LinkBrowseRemote(HexLinkPeer peer, string path) => _ = Task.Run(async () =>
    {
        try
        {
            IReadOnlyList<HexLinkEntry> entries = await peer.List(path);
            // A newly paired peer can be browsed before its background tool discovery finishes.
            if (path.Length == 0 && peer.Tools.Count == 0)
                await peer.ListTools();
            PostLink(() =>
            {
                var choices = new List<(string Text, Action Picked)>();
                if (path.Length == 0 && peer.Tools.Any(tool => tool.Name == "hex_files"))
                    choices.Add((Said("link.remote_search"), () => LinkSearchRemote(peer)));
                if (path.Length == 0 && LinkHasRemoteSymbols(peer))
                    choices.Add((Said("link.remote_go_to_symbol"), () => LinkSearchRemoteSymbols(peer)));
                if (path.Length > 0)
                    choices.Add(("..", () => LinkBrowseRemote(peer, path.Contains('/') ? path[..path.LastIndexOf('/')] : string.Empty)));
                foreach (HexLinkEntry entry in entries)
                {
                    string wire = path.Length == 0 ? entry.Name : $"{path}/{entry.Name}";
                    choices.Add(entry.Folder
                        ? ($"{entry.Name}/", () => LinkBrowseRemote(peer, wire))
                        : (entry.Name, () => LinkOpenRemoteSaying(peer.Device.Id, wire)));
                }

                ChooseFrom(Said("link.remote_title", ("device", peer.Device.Name)), path.Length == 0 ? Said("link.remote_text") : path, choices);
            });
        }
        catch (HexLinkException e)
        {
            PostLink(() => Say(e.Message, error: true));
        }
    });

    // The device's files found by part of their name (its hex_files), the one picked opened
    private void LinkSearchRemote(HexLinkPeer peer) => AskText(Said("link.remote_search_title", ("device", peer.Device.Name)), Said("link.remote_search_text"), string.Empty, Said("link.remote_search_button"), typed =>
    {
        _ = Task.Run(async () =>
        {
            try
            {
                McpToolResult found = await peer.Call("hex_files", new JsonObject { ["query"] = typed, ["most"] = 40 });
                List<string> wires = LinkFilesFound(peer, found.AllText());
                PostLink(() => ChooseFrom(Said("link.remote_title", ("device", peer.Device.Name)), typed,
                    [.. wires.Select(wire => (wire, (Action)(() => LinkOpenRemoteSaying(peer.Device.Id, wire))))]));
            }
            catch (HexLinkException e)
            {
                PostLink(() => Say(e.Message, error: true));
            }
        });
    });

    /// <summary>
    /// The files a device's hex_files answer names, as wire paths: a path that starts with one of its folders' names is
    /// one already, any other is taken as its first folder's.
    /// </summary>
    internal static List<string> LinkFilesFound(HexLinkPeer peer, string said) => LinkFilesFound([.. peer.Workspace.Folders.Select(folder => folder.Name)], said);

    internal static List<string> LinkFilesFound(IReadOnlyList<string> folders, string said)
    {
        var wires = new List<string>();
        foreach (string line in said.Split('\n'))
        {
            Match file = Regex.Match(line.TrimEnd('\r'), @"^(\S.*?)\s{2,}\d+ lines?$");
            if (!file.Success)
                continue;
            string path = file.Groups[1].Value.Replace('\\', '/');
            string first = path.Contains('/') ? path[..path.IndexOf('/')] : path;
            if (folders.Count > 1 && folders.Contains(first))
                wires.Add(path);
            else if (folders.Count > 0)
                wires.Add($"{folders[0]}/{path}");
        }

        return wires;
    }

    private sealed record LinkSymbol(string Label, string Wire, int Line);

    // Display paths can coincide when workspace roots have the same basename. Route from the indexed
    // file on the host, where Link's unique folder names and the actual roots are both available.
    private HexAnswer LinkSymbolLocations(HexCodeIndex index, JsonObject args) =>
        LinkSymbolLocations(index.VisibleSnapshot(), linkServices?.Workspace.Folders ?? [], args);

    internal static HexAnswer LinkSymbolLocations(HexIndexSnapshot index, IReadOnlyList<HexLinkFolder> folders, JsonObject args)
    {
        var locations = new JsonArray();
        string query = args.String("query") ?? string.Empty;
        if (query.Trim().Length == 0)
            return HexAnswer.Wrong("Say a name, or part of one, in query.");
        int most = Math.Clamp(args.Integer("most") ?? 25, 1, 500);
        foreach (var (file, symbol, _) in HexCodeIndex.FindSymbols(index, query, args.String("kind"), args.String("path")))
        {
            var folder = folders.FirstOrDefault(root => PlatformPaths.IsUnder(file.Path, root.Path));
            if (folder is null)
                continue;
            string relative = Path.GetRelativePath(folder.Path, file.Path).Replace(Path.DirectorySeparatorChar, '/');
            string wire = folder.Name + "/" + relative;
            try
            {
                HexLinkWorkspaceFiles.Resolve(folders, wire);
            }
            catch (HexLinkException)
            {
                continue;
            }
            locations.Add((JsonNode)new JsonObject { ["wire"] = wire, ["line"] = symbol.Line, ["label"] = symbol.Kind + " " + symbol.Full });
            if (locations.Count >= most)
                break;
        }
        return new HexAnswer(locations.ToJsonString(), 0);
    }

    private static async Task<List<LinkSymbol>> LinkFindRemoteSymbols(HexLinkPeer peer, string query)
    {
        bool structured = peer.Tools.FirstOrDefault(tool => tool.Name == "hex_symbols")?.InputSchema["properties"]?["link_locations"] is not null;
        var args = new JsonObject { ["query"] = query, ["most"] = 40 };
        if (structured)
            args["link_locations"] = true;
        McpToolResult found = await peer.Call("hex_symbols", args);
        if (found.IsError)
            throw new HexLinkException(HexLinkErrors.NOT_ALLOWED, found.AllText());

        var symbols = new List<LinkSymbol>();
        string[] folders = [.. peer.Workspace.Folders.Select(folder => folder.Name)];
        if (structured)
        {
            JsonArray locations;
            try
            {
                locations = JsonNode.Parse(found.AllText()) as JsonArray ?? throw HexLinkException.Invalid("Expected an array of symbol locations.");
            }
            catch (System.Text.Json.JsonException)
            {
                throw HexLinkException.Invalid("Invalid symbol locations.");
            }
            foreach (JsonObject item in locations.Take(40).OfType<JsonObject>())
            {
                string? wire = HexLinkData.String(item, "wire", HexLinkFiles.MOST_PATH + 1);
                string? label = HexLinkData.String(item, "label", 512);
                if (wire is null || wire.Length > HexLinkFiles.MOST_PATH || label is null || HexLinkData.Int(item, "line") is not int line || line < 0 || line == int.MaxValue)
                    continue;
                int slash = wire.IndexOf('/');
                if (slash > 0 && folders.Contains(wire[..slash]))
                    symbols.Add(new(label, wire, line));
            }
            return symbols;
        }

        foreach (string row in found.AllText().Split('\n'))
        {
            Match match = Regex.Match(row.TrimEnd('\r'), @"^([^:/\\][^:]*):([0-9]+) (\S+ .+?)(?:  .*)?$");
            if (!match.Success || !int.TryParse(match.Groups[2].Value, out int line) || line < 1)
                continue;
            string path = match.Groups[1].Value.Replace('\\', '/');
            int slash = path.IndexOf('/');
            if (folders.Length == 1)
                symbols.Add(new(match.Groups[3].Value, folders[0] + "/" + path, line - 1));
            else if (slash > 0 && folders.Contains(path[..slash]) && !folders.Contains(path[..slash] + "-2", StringComparer.OrdinalIgnoreCase))
                symbols.Add(new(match.Groups[3].Value, path, line - 1));
        }
        return symbols;
    }

    private void LinkSearchRemoteSymbols(HexLinkPeer peer)
    {
        string title = Said("link.remote_symbol_title", ("device", peer.Device.Name));
        AskText(title, Said("link.remote_symbol_text"), string.Empty, Said("link.remote_search_button"), typed =>
        {
            string query = typed.Trim();
            if (query.Length == 0)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    List<LinkSymbol> symbols = await LinkFindRemoteSymbols(peer, query);
                    List<(string Text, Action Picked)> choices = [.. symbols.Select(symbol =>
                        ($"{symbol.Label}   {symbol.Wire}:{symbol.Line + 1}", (Action)(() => LinkOpenRemoteSaying(peer.Device.Id, symbol.Wire, symbol.Line))))];

                    PostLink(() =>
                    {
                        if (choices.Count == 0)
                            Say(Said("link.remote_symbol_empty", ("query", query)));
                        else
                            ChooseFrom(title, query, choices);
                    });
                }
                catch (HexLinkException e)
                {
                    PostLink(() => Say(e.Message, error: true));
                }
            });
        });
    }

    private void LinkOpenRemoteSaying(string deviceId, string wire, int? line = null) => _ = Task.Run(async () =>
    {
        if (await LinkOpenRemote(deviceId, wire, line) is { } why)
            PostLink(() => Say(why, error: true));
    });
}
