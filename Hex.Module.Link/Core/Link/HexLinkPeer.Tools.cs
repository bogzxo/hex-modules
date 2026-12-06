using System.Text.Json.Nodes;

namespace Hex.Core;

internal sealed partial class HexLinkPeer
{
    /// <summary>The tools the other machine lets this one call, as of the last <see cref="ListTools"/>.</summary>
    public IReadOnlyList<McpTool> Tools { get; private set; } = [];

    /// <summary>The tools the other machine lets this one call, asked for again.</summary>
    public async Task<IReadOnlyList<McpTool>> ListTools(CancellationToken cancel = default)
    {
        JsonObject said = await AskObject("tools/list", null, cancel);
        var tools = new List<McpTool>();
        foreach (JsonObject tool in HexLinkData.Objects(said, "tools", 200))
        {
            if (HexLinkData.String(tool, "name", 100) is not { Length: > 0 } name)
                continue;
            tools.Add(new McpTool(name, HexLinkData.String(tool, "title", MOST_NAME) ?? string.Empty,
                HexLinkData.String(tool, "description", 4000) ?? string.Empty, (JsonObject)(HexLinkData.Object(tool, "inputSchema") ?? []).DeepClone(),
                HexLinkData.Bool(HexLinkData.Object(tool, "annotations"), "readOnlyHint") == true));
        }
        Tools = tools;
        return Tools;
    }

    // The most content items and characters of a tool's answer taken
    private const int MOST_CONTENT = 64, MOST_CONTENT_TEXT = 4 * 1024 * 1024;

    /// <summary>
    /// One of the other machine's tools called, its answer as it gave it (text and pictures). A refusal (a right this
    /// machine wasn't granted, a tool never let over a link) is thrown as the <see cref="HexLinkException"/> it was.
    /// </summary>
    public async Task<McpToolResult> Call(string tool, JsonObject arguments, CancellationToken cancel = default, TimeSpan? timeout = null,
        int? starter = null, string? receipt = null)
    {
        var request = new JsonObject { ["name"] = tool, ["arguments"] = arguments.DeepClone() };
        if (starter is > 0)
            request["starter_chat"] = starter;
        if (receipt is not null)
            request["starter_receipt"] = receipt;
        JsonObject said = await AskObject("tools/call", request, cancel, timeout);
        var result = new McpToolResult { IsError = HexLinkData.Bool(said, "isError") == true };
        foreach (JsonObject item in HexLinkData.Objects(said, "content", MOST_CONTENT))
        {
            switch (HexLinkData.String(item, "type", 20))
            {
                case "text":
                    result.AddText(HexLinkData.String(item, "text", MOST_CONTENT_TEXT) ?? string.Empty);
                    break;
                case "image" when HexLinkData.String(item, "data", MOST_CONTENT_TEXT) is { } data:
                    try
                    {
                        result.AddImage(Convert.FromBase64String(data), HexLinkData.String(item, "mimeType", 60) ?? "image/png");
                    }
                    catch (FormatException)
                    {
                    }

                    break;
            }
        }

        return result;
    }

    /// <summary>
    /// Something said to an agent there (hex_agent_send). <paramref name="person"/>: typed by the person in the chat's box,
    /// so it stands there as their message (an older device doesn't know the flag and takes it as an agent's instruction).
    /// </summary>
    public async Task<McpToolResult> Send(int chat, string text, CancellationToken cancel = default, bool person = false)
    {
        var arguments = new JsonObject { ["id"] = chat, ["text"] = text };
        if (person)
            arguments["from_person"] = true;
        McpToolResult sent = await Call("hex_agent_send", arguments, cancel);

        // An older device refuses an argument it doesn't know: said again as it always was, an agent's instruction
        if (person && sent.IsError && sent.Content.Any(item => item?.ToString()?.Contains("from_person", StringComparison.Ordinal) == true))
            return await Call("hex_agent_send", new JsonObject { ["id"] = chat, ["text"] = text }, cancel);
        return sent;
    }

    /// <summary>An agent there stopped (hex_agent_stop).</summary>
    public Task<McpToolResult> Stop(int chat, CancellationToken cancel = default) =>
        Call("hex_agent_stop", new JsonObject { ["id"] = chat }, cancel);

    /// <summary>An agent there restarted (hex_agent_restart), told <paramref name="text"/> as it starts again when said.</summary>
    public Task<McpToolResult> Restart(int chat, string? text = null, CancellationToken cancel = default)
    {
        var arguments = new JsonObject { ["id"] = chat };
        if (text is not null)
            arguments["text"] = text;
        return Call("hex_agent_restart", arguments, cancel);
    }

    /// <summary>An agent there renamed (hex_agent_rename), an empty name giving it back the name of what it was asked.</summary>
    public Task<McpToolResult> Rename(int chat, string name, CancellationToken cancel = default) =>
        Call("hex_agent_rename", new JsonObject { ["id"] = chat, ["name"] = name }, cancel);

    /// <summary>An agent's chat there deleted with the chats it started (hex_agent_close), or emptied with <paramref name="clear"/>. Deleting is confirmed here, the caller has asked the person.</summary>
    public Task<McpToolResult> Close(int chat, bool clear = false, CancellationToken cancel = default)
    {
        var arguments = new JsonObject { ["id"] = chat };
        if (clear)
            arguments["clear"] = true;
        else
            arguments["confirm"] = true;
        return Call("hex_agent_close", arguments, cancel);
    }

    /// <summary>
    /// A chat there managed: stop, restart, rename (<paramref name="text"/> is the name), close (empties it, keeping the chat) or
    /// delete. The device there decides: the chats this machine started take Steer, the rest take Manage agents. Never throws for
    /// a refusal, Message says it and names the permission missing. Deleting is for a caller that has confirmed with the person.
    /// </summary>
    public async Task<(bool Ok, string Message)> AgentAction(int chat, string action, string? text = null, CancellationToken cancel = default)
    {
        try
        {
            McpToolResult result = action switch
            {
                "stop" => await Stop(chat, cancel),
                "restart" => await Restart(chat, text, cancel),
                "rename" => await Rename(chat, text ?? string.Empty, cancel),
                "close" => await Close(chat, clear: true, cancel),
                "delete" => await Close(chat, clear: false, cancel),
                _ => throw new ArgumentException($"There's no agent action called {action}.", nameof(action))
            };
            return (!result.IsError, result.AllText());
        }
        catch (HexLinkException refused)
        {
            return (false, refused.Message);
        }
    }

    /// <summary>An approval an agent there asked answered (hex_agent_approve), the oldest waiting unless <paramref name="request"/> says which.</summary>
    public Task<McpToolResult> Approve(int chat, int? request, bool allow, CancellationToken cancel = default)
    {
        var arguments = new JsonObject { ["id"] = chat, ["allow"] = allow };
        if (request is { } number and > 0)
            arguments["request"] = number;
        return Call("hex_agent_approve", arguments, cancel);
    }

    /// <summary>A question an agent there asked answered as the person there would (chat/answer), false when none was waiting.</summary>
    public async Task<bool> Answer(int chat, string answer, CancellationToken cancel = default) =>
        HexLinkData.Bool(await AskObject("chat/answer", new JsonObject { ["id"] = chat, ["answer"] = answer }, cancel), "answered") == true;

    /// <summary>Changes offered to the other machine, a title and a diff; its person's answer, applied, kept or discarded.</summary>
    public async Task<string> OfferPatch(string title, string diff, CancellationToken cancel = default) =>
        HexLinkData.String(await AskObject("patch/offer", new JsonObject { ["title"] = title, ["diff"] = diff }, cancel, TimeSpan.FromHours(1)), "answer", 20) switch
        {
            "applied" => "applied",
            "kept" => "kept",
            _ => "discarded"
        };
}
