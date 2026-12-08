using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Hex.Core;

/// <summary>A tool the local agent may call: its name, what it does, and its parameters as a JSON schema object (JSON text).</summary>
internal sealed record ToolSpec(string Name, string Description, string ParametersJson);

/// <summary>A tool call the model made: its id (the server's, or made up when it has none), the tool's name, its arguments as JSON text.</summary>
internal sealed record ToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>An image attached to a conversation message (pasted into the Agents panel), encoded as base64 with its MIME type and optional source file path.</summary>
internal sealed record AgentImage(string MediaType, string Data, string? Path = null);

/// <summary>
/// A message of the agent's conversation: system, user, assistant (with the tool calls it made, if any) or tool (the
/// output of the call with CallId, and the tool's Name), and optional images attached to user turns.
/// </summary>
internal sealed record AgentMessage(string Role, string Content, IReadOnlyList<ToolCall>? Calls = null, string? CallId = null, string? Name = null, IReadOnlyList<AgentImage>? Images = null);

/// <summary>A piece of the model's streamed answer: text, thinking, a whole tool call, how many tokens it took, or its end.</summary>
internal abstract record AgentDelta
{
    public sealed record Text(string Value) : AgentDelta;
    public sealed record Thinking(string Value) : AgentDelta;
    public sealed record Call(ToolCall Value) : AgentDelta;
    public sealed record Usage(int PromptTokens, int OutputTokens, double Seconds) : AgentDelta;
    public sealed record Done(string Reason) : AgentDelta;
}

/// <summary>A chat model asked with a conversation and tools, its answer streamed back.</summary>
internal interface IAgentChat
{
    /// <summary>
    /// The answer as it comes. Tool calls come whole (a server streaming a call's arguments in pieces has them joined).
    /// When the server can't take tools natively, the tools are described in the system prompt and calls are read out of
    /// the text by <see cref="ToolCallText"/>. Throws <see cref="PredictionException"/>; a cancel stays a cancel.
    /// </summary>
    IAsyncEnumerable<AgentDelta> Chat(IReadOnlyList<AgentMessage> messages, IReadOnlyList<ToolSpec> tools, CancellationToken cancel);
}

/// <summary>The agent chat for a kind of server.</summary>
internal static class AgentChats
{
    /// <summary>
    /// Ollama's /api/chat with tools (provider ollama) or OpenAI's /v1/chat/completions with tools (provider openai or
    /// llamacpp, any URL OpenAiChat.Url takes), the model named, with the tuning, the most tokens an answer may have and
    /// the context window (Ollama's num_ctx; 0 for the server's). Null for another provider or a URL that isn't one.
    /// </summary>
    public static IAgentChat? Make(string provider, string url, string model, string? key, PredictionTuning tuning, int maxTokens, int contextTokens) =>
        provider switch
        {
            PredictionProviders.LINKAI => LinkAiModelId.Is(model) ? (IAgentChat)new LinkAgentChat(model, tuning, maxTokens) : null,
            PredictionProviders.OLLAMA => OllamaChat.Url(url) is { } chat
                ? new OllamaAgentChat(PredictionProviders.Shared, chat, model, tuning, maxTokens, contextTokens)
                : null,
            PredictionProviders.OPENAI => OpenAiChat.Url(url) is { } completions
                ? new OpenAiAgentChat(PredictionProviders.Shared, completions, model, string.IsNullOrWhiteSpace(key) ? null : key, tuning, maxTokens)
                : null,
            PredictionProviders.LLAMACPP => OpenAiChat.Url(url) is { } completions
                ? new OpenAiAgentChat(PredictionProviders.Shared, completions, model, null, tuning, maxTokens) { CachePrompt = true }
                : null,
            _ => null,
        };
}

/// <summary>
/// What the two servers' agent chats share: a request streamed with the tools, and the way out when the server refuses
/// tools: asked again without them, the tools described in the system prompt and the calls read out of the answer's text.
/// Which servers and models refused is remembered, so later calls go straight to that way.
/// </summary>
internal abstract class ServerAgentChat(HttpClient http, Uri api, string model) : IAgentChat
{
    // The servers and models that refused tools, by address and name
    private static readonly ConcurrentDictionary<string, bool> refused = new();

    // The numbers calls without an id are given, one sequence for the whole run so that ids of different turns differ
    private static int made;

    /// <summary>The client requests are sent with.</summary>
    protected HttpClient Http => http;

    /// <summary>The address requests go to.</summary>
    protected Uri Api => api;

    /// <summary>The model's name.</summary>
    protected string Model => model;

    /// <summary>An id for a call the server gave none.</summary>
    protected static string NewId() => "call_" + Interlocked.Increment(ref made);

    public async IAsyncEnumerable<AgentDelta> Chat(IReadOnlyList<AgentMessage> messages, IReadOnlyList<ToolSpec> tools, [EnumeratorCancellation] CancellationToken cancel)
    {
        string known = api + "|" + model;
        if (tools.Count == 0)
        {
            await using IAsyncEnumerator<AgentDelta> plainDeltas = Stream(messages, tools, cancel).GetAsyncEnumerator(cancel);
            while (true)
            {
                bool more;
                try
                {
                    more = await plainDeltas.MoveNextAsync().ConfigureAwait(false);
                }
                catch (PredictionException e) when (RefusedImages(e, messages))
                {
                    throw VisionMissing();
                }
                if (!more)
                    yield break;
                yield return plainDeltas.Current;
            }
        }

        bool fallback = refused.ContainsKey(known);
        if (!fallback)
        {
            await using IAsyncEnumerator<AgentDelta> deltas = Stream(messages, tools, cancel).GetAsyncEnumerator(cancel);
            bool started = false;
            while (true)
            {
                bool more;
                try
                {
                    more = await deltas.MoveNextAsync().ConfigureAwait(false);
                }
                catch (PredictionException e) when (!started && RefusedImages(e, messages))
                {
                    throw VisionMissing();
                }
                catch (PredictionException e) when (!started && RefusedTools(e))
                {
                    refused[known] = true;
                    fallback = true;
                    break;
                }

                if (!more)
                    yield break;
                started = true;
                yield return deltas.Current;
            }
        }

        // The server takes no tools: they are in the prompt and the calls are in the text
        var text = new StringBuilder();
        AgentDelta? done = null;
        await foreach (AgentDelta delta in Stream(Plain(messages, tools), [], cancel).ConfigureAwait(false))
        {
            switch (delta)
            {
                case AgentDelta.Text said:
                    text.Append(said.Value);
                    break;
                case AgentDelta.Done:
                    done = delta;
                    break;
                default:
                    yield return delta;
                    break;
            }
        }

        List<ToolCall> calls = ToolCallText.Find(text.ToString(), out string rest);
        if (rest.Length > 0)
            yield return new AgentDelta.Text(rest);
        foreach (ToolCall call in calls)
            yield return new AgentDelta.Call(call);
        yield return done ?? new AgentDelta.Done("stop");
    }

    // Only server rejections mentioning tools trigger text fallback; hostnames like "tools.local" on unreachable/timeout errors do not.
    private bool RefusedTools(PredictionException e)
    {
        if (e.Status != PredictionStatus.BadAnswer)
            return false;
        string message = e.Message;
        string host = PredictionHttp.Host(Api);
        if (message.StartsWith(host, StringComparison.OrdinalIgnoreCase))
            message = message[host.Length..];
        return message.Contains("tool", StringComparison.OrdinalIgnoreCase);
    }

    private static bool RefusedImages(PredictionException e, IReadOnlyList<AgentMessage> messages)
    {
        if (e.Status != PredictionStatus.BadAnswer || !messages.Any(m => m.Images is { Count: > 0 }))
            return false;
        string msg = e.Message;
        return msg.Contains("image input is not supported", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("does not support vision", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("missing vision", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("multimodal", StringComparison.OrdinalIgnoreCase);
    }

    private static PredictionException VisionMissing() =>
        new(PredictionStatus.BadAnswer,
            "This local model doesn't have vision enabled yet (its mmproj vision projector isn't loaded, or it is a text-only model). Open Local AI → Models to download its vision projector or pick a vision-capable model.");

    /// <summary>One request and its answer as it comes, with the tools natively when there are any.</summary>
    protected abstract IAsyncEnumerable<AgentDelta> Stream(IReadOnlyList<AgentMessage> messages, IReadOnlyList<ToolSpec> tools, CancellationToken cancel);

    // The conversation for a server without tools: the tools described in the system message, earlier calls and their
    // results written as text
    private static List<AgentMessage> Plain(IReadOnlyList<AgentMessage> messages, IReadOnlyList<ToolSpec> tools)
    {
        string described = ToolCallText.Describe(tools);
        var plain = new List<AgentMessage>();
        bool system = false;
        foreach (AgentMessage message in messages)
        {
            if (message.Role == "system" && !system)
            {
                system = true;
                plain.Add(message with { Content = message.Content.Length > 0 ? message.Content + "\n\n" + described : described });
            }
            else if (message.Role == "assistant" && message.Calls is { Count: > 0 } calls)
            {
                var written = new StringBuilder(message.Content);
                foreach (ToolCall call in calls)
                {
                    if (written.Length > 0)
                        written.Append('\n');
                    written.Append("<tool_call>\n{\"name\": ").Append(PlainJson.Quote(call.Name))
                        .Append(", \"arguments\": ").Append(call.ArgumentsJson).Append("}\n</tool_call>");
                }
                plain.Add(new AgentMessage("assistant", written.ToString()));
            }
            else if (message.Role == "tool")
                plain.Add(new AgentMessage("user", $"Result of {message.Name ?? "the tool"}:\n{message.Content}"));
            else
                plain.Add(message with { Calls = null });
        }

        if (!system)
            plain.Insert(0, new AgentMessage("system", described));
        return plain;
    }

    /// <summary>The pieces of the stream as deltas, the thinking ones marked.</summary>
    protected static AgentDelta Delta(ChatPiece piece) =>
        piece.Thinking ? new AgentDelta.Thinking(piece.Text) : new AgentDelta.Text(piece.Text);

    /// <summary>Arguments as JSON text written into the writer as the value of a property, an object when they are one.</summary>
    protected static void WriteArguments(Utf8JsonWriter writer, string arguments)
    {
        try
        {
            using JsonDocument json = JsonDocument.Parse(arguments);
            json.WriteTo(writer);
        }
        catch (JsonException)
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
        }
    }
}

// A string as JSON text without reflection, for the one place a name is written into text
internal static class PlainJson
{
    internal static string Quote(string value)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            writer.WriteStringValue(value);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

/// <summary>A tool call whose pieces are still coming: its id and name, its arguments so far.</summary>
internal sealed class PartialCall
{
    public string Id = "";
    public string Name = "";
    public readonly StringBuilder Arguments = new();
}
