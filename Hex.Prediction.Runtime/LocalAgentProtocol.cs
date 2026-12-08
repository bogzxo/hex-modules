using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hex.Core;

/// <summary>
/// How a local agent's chat runs: the model's server (provider ollama or openai), URL, model and key, its tuning, the
/// context window and the most tokens an answer may have, the approvals mode (ask, edits, all), the workspace folder, the
/// Agents panel's chat id, and the session to go on from (null for a new one).
/// </summary>
internal sealed record LocalAgentOptions(
    string Provider,
    string Url,
    string Model,
    string? ApiKey,
    PredictionTuning Tuning,
    int ContextTokens,
    int MaxTokens,
    string Approvals,
    string Folder,
    int ChatId,
    string? Session,
    string Profile = LocalAgentOptions.WRITE)
{
    public const string ASK = "ask", EDITS = "edits", ALL = "all";

    /// <summary>The profiles, which tools a chat has (apart from the approvals, which say when it asks): write (all), ask (read-only tools), minimal (none).</summary>
    public const string WRITE = "write", READ_ONLY = "ask", MINIMAL = "minimal";

    public override string ToString() =>
        $"LocalAgentOptions {{ Provider = {Provider}, Url = {LocalAgentProtocol.RedactUrl(Url)}, Model = {Model}, ApiKey = {(string.IsNullOrEmpty(ApiKey) ? ApiKey : "***")}, Tuning = {Tuning}, ContextTokens = {ContextTokens}, MaxTokens = {MaxTokens}, Approvals = {Approvals}, Folder = {Folder}, ChatId = {ChatId}, Session = {Session}, Profile = {Profile} }}";
}

/// <summary>What the agent reads from its stdin: a message to go on with (optionally with images), an approval's answer, or stop.</summary>
internal abstract record LocalAgentInput
{
    public sealed record Message(string Text, IReadOnlyList<AgentImage>? Images = null) : LocalAgentInput;
    public sealed record Approval(string Id, bool Allow) : LocalAgentInput;
    public sealed record Stop : LocalAgentInput;
}

/// <summary>
/// The lines the agent writes on its stdout, one JSON object each, in the Agents panel's words: text, thinking, tool,
/// tool_done, usage, approval, session, note, error, done; and the lines it reads.
/// </summary>
internal static class LocalAgentProtocol
{
    public static string Text(string text) => Line("text", ("text", text));
    public static string Thinking(string text) => Line("thinking", ("text", text));
    public static string Tool(string id, string name, string inputJson) => Line("tool", ("id", id), ("name", name), ("input", InputNode(inputJson)));
    public static string ToolDone(string id, string output, bool error) => Line("tool_done", ("id", id), ("output", output), ("error", error));
    public static string Usage(int promptTokens, int outputTokens, double seconds, int contextUsed, int contextWindow) =>
        Line("usage", ("prompt", promptTokens), ("output", outputTokens), ("seconds", Math.Round(seconds, 3)), ("context", contextUsed), ("window", contextWindow));
    public static string Approval(string id, string tool, string inputJson, string text) =>
        Line("approval", ("id", id), ("tool", tool), ("input", InputNode(inputJson)), ("text", text));
    public static string Session(string id) => Line("session", ("id", id));
    public static string Note(string text) => Line("note", ("text", text));
    public static string Compacted(int before, int after) =>
        Line("compacted", ("text", $"Context compacted: ~{before} → ~{after} tokens"), ("before", before), ("after", after));
    public static string Error(string text) => Line("error", ("text", text));
    public static string Done(string reason) => Line("done", ("reason", reason));

    /// <summary>Strips embedded credentials and query tokens from a URL before placing it in logs or error messages.</summary>
    public static string RedactUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
            return url;
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            if (string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query))
                return url;
            var builder = new UriBuilder(uri)
            {
                UserName = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : "***",
                Password = string.Empty,
                Query = string.Empty,
            };
            return builder.Uri.ToString();
        }
        int schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            int at = url.IndexOf('@', schemeEnd + 3);
            if (at > schemeEnd + 3)
                return string.Concat(url.AsSpan(0, schemeEnd + 3), "***", url.AsSpan(at));
        }
        return url;
    }

    /// <summary>A line of stdin read, null when it isn't one the agent knows.</summary>
    public static LocalAgentInput? Read(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                return null;
            switch (type.GetString())
            {
                case "message":
                {
                    if (!root.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
                        return null;
                    List<AgentImage>? images = null;
                    if (root.TryGetProperty("images", out var rawImages) && rawImages.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in rawImages.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object)
                                continue;
                            string? data = item.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                            if (string.IsNullOrEmpty(data))
                                continue;
                            string mediaType = item.TryGetProperty("media_type", out var mt) && mt.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(mt.GetString())
                                ? mt.GetString()!
                                : "image/png";
                            string? path = item.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                            (images ??= []).Add(new AgentImage(mediaType, data, path));
                        }
                    }
                    return new LocalAgentInput.Message(text.GetString() ?? "", images is { Count: > 0 } ? images : null);
                }
                case "approval":
                    if (!root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                        !root.TryGetProperty("allow", out var allow) || allow.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return null;
                    return new LocalAgentInput.Approval(id.GetString() ?? "", allow.GetBoolean());
                case "stop":
                    return new LocalAgentInput.Stop();
                default:
                    return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Arguments as JSON text become the object they hold, or a plain string when they aren't JSON.</summary>
    private static JsonNode? InputNode(string inputJson)
    {
        try
        {
            return JsonNode.Parse(inputJson) ?? new JsonObject();
        }
        catch (JsonException)
        {
            return JsonValue.Create(inputJson);
        }
    }

    /// <summary>One compact JSON line with the given type and fields; the JSON escapes every newline so it is a single line.</summary>
    private static string Line(string type, params (string Key, object? Value)[] fields)
    {
        var o = new JsonObject { ["type"] = type };
        foreach (var (key, value) in fields)
        {
            o[key] = value switch
            {
                null => null,
                JsonNode node => node,
                string s => JsonValue.Create(s),
                bool b => JsonValue.Create(b),
                int i => JsonValue.Create(i),
                double d => JsonValue.Create(d),
                _ => JsonValue.Create(value.ToString()),
            };
        }
        return o.ToJsonString();
    }
}

/// <summary>Hex's tools as the loop sees them.</summary>
internal interface IToolHost
{
    IReadOnlyList<ToolSpec> Tools { get; }
    Task<AgentToolResult> CallAsync(string name, string argumentsJson, CancellationToken cancel);
}
