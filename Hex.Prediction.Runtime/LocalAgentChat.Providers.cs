using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Hex.Core;

/// <summary>An OpenAI-compatible server's chat completions with tools: llama-server with --jinja, LM Studio, vLLM.</summary>
internal sealed class OpenAiAgentChat(HttpClient server, Uri address, string name, string? key, PredictionTuning tuning, int maxTokens)
    : ServerAgentChat(server, address, name)
{
    /// <summary>Asks llama-server to reuse its cached prompt (cache_prompt); false for a server that may refuse the field.</summary>
    public bool CachePrompt { get; init; }
    protected override async IAsyncEnumerable<AgentDelta> Stream(IReadOnlyList<AgentMessage> messages, IReadOnlyList<ToolSpec> tools, [EnumeratorCancellation] CancellationToken cancel)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, Api)
        {
            Content = PredictionHttp.Json(writer => Body(writer, messages, tools)),
        };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(key))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        TimeSpan wait = PredictionHttp.Loading;
        deadline.CancelAfter(wait);
        using HttpResponseMessage response = await PredictionHttp.Send(Http, message, deadline, cancel, Api, key).ConfigureAwait(false);
        using WireLines reader = await PredictionHttp.Reader(response, deadline, cancel, Api).ConfigureAwait(false);

        var splitter = new ThinkSplitter();
        var pieces = new List<ChatPiece>(2);
        var calls = new SortedDictionary<int, PartialCall>();
        int lastCallIndex = -1;
        string? reason = null;
        int prompt = 0, output = 0;
        double seconds = 0;
        while (await PredictionHttp.Line(reader, deadline, wait, cancel, Api).ConfigureAwait(false))
        {
            wait = PredictionHttp.FirstPiece;
            if (!WireLines.Data(reader.Current, out ReadOnlyMemory<byte> data))
                continue;
            if (WireLines.IsDone(data))
                break;

            string? thought = null, content = null;
            using (JsonDocument document = PredictionHttp.Parse(data, Api))
            {
                JsonElement root = document.RootElement;
                if (PredictionHttp.Error(root) is { } error)
                    throw PredictionHttp.Failed(error, Api, key);
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                if (root.TryGetProperty("choices", out JsonElement choices) && choices.ValueKind == JsonValueKind.Array
                    && choices.GetArrayLength() > 0 && choices[0].ValueKind == JsonValueKind.Object)
                {
                    JsonElement choice = choices[0];
                    if (choice.TryGetProperty("delta", out JsonElement delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        thought = delta.TryGetProperty("reasoning_content", out JsonElement reasoning) && reasoning.ValueKind == JsonValueKind.String ? reasoning.GetString() : null;
                        content = delta.TryGetProperty("content", out JsonElement text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                        if (delta.TryGetProperty("tool_calls", out JsonElement made) && made.ValueKind == JsonValueKind.Array)
                            Accumulate(calls, made, ref lastCallIndex);
                    }
                    if (choice.TryGetProperty("finish_reason", out JsonElement finish) && finish.ValueKind == JsonValueKind.String && finish.GetString() is { Length: > 0 } why)
                        reason = why;
                }

                if (root.TryGetProperty("usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    prompt = Int(usage, "prompt_tokens", prompt);
                    output = Int(usage, "completion_tokens", output);
                }
                if (root.TryGetProperty("timings", out JsonElement timings) && timings.ValueKind == JsonValueKind.Object)
                {
                    prompt = Int(timings, "prompt_n", prompt);
                    output = Int(timings, "predicted_n", output);
                    if (timings.TryGetProperty("predicted_ms", out JsonElement ms) && ms.ValueKind == JsonValueKind.Number)
                        seconds = ms.GetDouble() / 1000;
                }
            }

            if (!string.IsNullOrEmpty(thought))
                yield return new AgentDelta.Thinking(thought);
            if (content is not null)
            {
                pieces.Clear();
                splitter.Feed(content, pieces);
                foreach (ChatPiece piece in pieces)
                    yield return Delta(piece);
            }
        }

        pieces.Clear();
        splitter.End(pieces);
        foreach (ChatPiece piece in pieces)
            yield return Delta(piece);
        foreach (PartialCall call in calls.Values.Where(call => call.Name.Length > 0))
            yield return new AgentDelta.Call(new ToolCall(
                call.Id.Length > 0 ? call.Id : NewId(), call.Name, call.Arguments.Length > 0 ? call.Arguments.ToString() : "{}"));
        if (prompt > 0 || output > 0)
            yield return new AgentDelta.Usage(prompt, output, seconds);
        yield return new AgentDelta.Done(reason ?? "stop");
    }

    // The pieces of tool calls a delta carries joined to the calls they belong to, by their index (or inferred when index is omitted)
    private static void Accumulate(SortedDictionary<int, PartialCall> calls, JsonElement pieces, ref int lastIndex)
    {
        foreach (JsonElement piece in pieces.EnumerateArray())
        {
            if (piece.ValueKind != JsonValueKind.Object)
                continue;

            string pieceId = piece.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String ? id.GetString() ?? "" : "";
            string pieceName = "";
            bool hasFunction = piece.TryGetProperty("function", out JsonElement function) && function.ValueKind == JsonValueKind.Object;
            if (hasFunction && function.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String)
                pieceName = name.GetString() ?? "";

            int index;
            if (piece.TryGetProperty("index", out JsonElement at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt32(out int number))
            {
                index = number;
            }
            else
            {
                index = ResolveOmittedIndex(calls, lastIndex, pieceId, pieceName);
            }
            lastIndex = index;

            if (!calls.TryGetValue(index, out PartialCall? call))
                calls[index] = call = new PartialCall();

            if (pieceId.Length > 0 && call.Id.Length == 0)
                call.Id = pieceId;
            if (hasFunction)
            {
                if (pieceName.Length > 0 && call.Name.Length == 0)
                    call.Name = pieceName;
                if (function.TryGetProperty("arguments", out JsonElement arguments))
                {
                    if (arguments.ValueKind == JsonValueKind.String)
                        call.Arguments.Append(arguments.GetString());
                    else if (arguments.ValueKind == JsonValueKind.Object)
                        call.Arguments.Append(arguments.GetRawText());
                }
            }
        }
    }

    private static int ResolveOmittedIndex(SortedDictionary<int, PartialCall> calls, int lastIndex, string pieceId, string pieceName)
    {
        if (pieceId.Length > 0)
        {
            foreach (KeyValuePair<int, PartialCall> existing in calls)
            {
                if (string.Equals(existing.Value.Id, pieceId, StringComparison.Ordinal))
                    return existing.Key;
            }
            if (lastIndex >= 0 && calls.TryGetValue(lastIndex, out PartialCall? prev) && prev.Id.Length == 0 && prev.Name.Length == 0)
                return lastIndex;
            return NextCallIndex(calls);
        }

        if (lastIndex >= 0 && calls.TryGetValue(lastIndex, out PartialCall? current))
            return pieceName.Length > 0 && current.Name.Length > 0 ? NextCallIndex(calls) : lastIndex;
        return NextCallIndex(calls);
    }

    private static int NextCallIndex(SortedDictionary<int, PartialCall> calls)
    {
        if (calls.Count == 0)
            return 0;
        int max = -1;
        foreach (int key in calls.Keys)
            max = key;
        return max + 1;
    }

    private static int Int(JsonElement from, string name, int otherwise) =>
        from.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : otherwise;

    // {model, messages, tools?, tool_choice?, stream, max_tokens, temperature, top_p?, top_k?, repeat_penalty?, chat_template_kwargs?}
    private void Body(Utf8JsonWriter writer, IReadOnlyList<AgentMessage> messages, IReadOnlyList<ToolSpec> tools)
    {
        writer.WriteStartObject();
        writer.WriteString("model", Model);
        writer.WriteStartArray("messages");
        foreach (AgentMessage turn in messages)
        {
            writer.WriteStartObject();
            writer.WriteString("role", turn.Role);
            if (turn.Images is { Count: > 0 } images)
            {
                writer.WriteStartArray("content");
                foreach (AgentImage image in images)
                {
                    if (string.IsNullOrEmpty(image.Data))
                        continue;
                    string mime = string.IsNullOrWhiteSpace(image.MediaType) ? "image/png" : image.MediaType;
                    writer.WriteStartObject();
                    writer.WriteString("type", "image_url");
                    writer.WriteStartObject("image_url");
                    writer.WriteString("url", $"data:{mime};base64,{image.Data}");
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }
                if (turn.Content.Length > 0)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", turn.Content);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            else
                writer.WriteString("content", turn.Content);
            if (turn.Role == "tool" && turn.CallId is not null)
                writer.WriteString("tool_call_id", turn.CallId);
            if (turn.Role == "assistant" && turn.Calls is { Count: > 0 } calls)
            {
                writer.WriteStartArray("tool_calls");
                foreach (ToolCall call in calls)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", call.Id);
                    writer.WriteString("type", "function");
                    writer.WriteStartObject("function");
                    writer.WriteString("name", call.Name);
                    writer.WriteString("arguments", call.ArgumentsJson);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        if (tools.Count > 0)
        {
            AgentTools.Write(writer, tools);
            writer.WriteString("tool_choice", "auto");
        }
        writer.WriteBoolean("stream", true);
        writer.WriteNumber("max_tokens", maxTokens);
        writer.WriteNumber("temperature", tuning.Temperature);
        bool llama = CachePrompt || PredictionProviders.IsLocal(Api);
        if (CachePrompt)
            writer.WriteBoolean("cache_prompt", true);
        if (tuning.TopP > 0)
            writer.WriteNumber("top_p", tuning.TopP);
        if (llama && tuning.TopK > 0)
            writer.WriteNumber("top_k", tuning.TopK);
        if (llama && tuning.RepeatPenalty > 0)
            writer.WriteNumber("repeat_penalty", tuning.RepeatPenalty);
        if (llama && tuning.Thinking != PredictionTuning.THINK_MODEL)
        {
            writer.WriteStartObject("chat_template_kwargs");
            writer.WriteBoolean("enable_thinking", tuning.Thinking != PredictionTuning.THINK_OFF);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }
}

/// <summary>Ollama's /api/chat with tools, the answer streamed a line at a time.</summary>
internal sealed class OllamaAgentChat(HttpClient server, Uri address, string name, PredictionTuning tuning, int maxTokens, int contextTokens)
    : ServerAgentChat(server, address, name)
{
    protected override async IAsyncEnumerable<AgentDelta> Stream(IReadOnlyList<AgentMessage> messages, IReadOnlyList<ToolSpec> tools, [EnumeratorCancellation] CancellationToken cancel)
    {
        object? think = await OllamaChat.Think(Http, Api, Model, tuning.Thinking, cancel).ConfigureAwait(false);
        using var message = new HttpRequestMessage(HttpMethod.Post, Api)
        {
            Content = PredictionHttp.Json(writer => Body(writer, messages, tools, think)),
        };

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        TimeSpan wait = PredictionHttp.Loading;
        deadline.CancelAfter(wait);
        using HttpResponseMessage response = await PredictionHttp.Send(Http, message, deadline, cancel, Api, null).ConfigureAwait(false);
        using WireLines reader = await PredictionHttp.Reader(response, deadline, cancel, Api).ConfigureAwait(false);

        var splitter = new ThinkSplitter();
        var pieces = new List<ChatPiece>(2);
        var calls = new List<ToolCall>();
        string reason = "stop";
        int prompt = 0, output = 0;
        double seconds = 0;
        while (await PredictionHttp.Line(reader, deadline, wait, cancel, Api).ConfigureAwait(false))
        {
            wait = PredictionHttp.FirstPiece;
            ReadOnlyMemory<byte> line = reader.Current;
            if (line.Length == 0)
                continue;

            string? thought = null, content = null;
            bool done = false;
            using (JsonDocument document = PredictionHttp.Parse(line, Api))
            {
                JsonElement root = document.RootElement;
                if (PredictionHttp.Error(root) is { } error)
                    throw PredictionHttp.Failed(error, Api, null);
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                if (root.TryGetProperty("message", out JsonElement said) && said.ValueKind == JsonValueKind.Object)
                {
                    thought = said.TryGetProperty("thinking", out JsonElement thinking) && thinking.ValueKind == JsonValueKind.String ? thinking.GetString() : null;
                    content = said.TryGetProperty("content", out JsonElement text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                    if (said.TryGetProperty("tool_calls", out JsonElement made) && made.ValueKind == JsonValueKind.Array)
                        foreach (JsonElement item in made.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("function", out JsonElement function) && function.ValueKind == JsonValueKind.Object
                                && function.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } called)
                            {
                                string arguments = function.TryGetProperty("arguments", out JsonElement given)
                                    ? given.ValueKind == JsonValueKind.String ? given.GetString() ?? "{}" : given.GetRawText()
                                    : "{}";
                                string id = item.TryGetProperty("id", out JsonElement idElement) && idElement.ValueKind == JsonValueKind.String && idElement.GetString() is { Length: > 0 } given1
                                    ? given1
                                    : NewId();
                                calls.Add(new ToolCall(id, called, arguments));
                            }
                }

                done = root.TryGetProperty("done", out JsonElement doneElement) && doneElement.ValueKind == JsonValueKind.True;
                if (done)
                {
                    if (root.TryGetProperty("done_reason", out JsonElement why) && why.ValueKind == JsonValueKind.String)
                        reason = why.GetString() ?? "stop";
                    if (root.TryGetProperty("prompt_eval_count", out JsonElement p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int promptCount))
                        prompt = promptCount;
                    if (root.TryGetProperty("eval_count", out JsonElement o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt32(out int outputCount))
                        output = outputCount;
                    if (root.TryGetProperty("eval_duration", out JsonElement ns) && ns.ValueKind == JsonValueKind.Number)
                        seconds = ns.GetDouble() / 1e9;
                }
            }

            if (!string.IsNullOrEmpty(thought))
                yield return new AgentDelta.Thinking(thought);
            if (content is not null)
            {
                pieces.Clear();
                splitter.Feed(content, pieces);
                foreach (ChatPiece piece in pieces)
                    yield return Delta(piece);
            }
            if (done)
                break;
        }

        pieces.Clear();
        splitter.End(pieces);
        foreach (ChatPiece piece in pieces)
            yield return Delta(piece);
        foreach (ToolCall call in calls)
            yield return new AgentDelta.Call(call);
        if (prompt > 0 || output > 0)
            yield return new AgentDelta.Usage(prompt, output, seconds);
        yield return new AgentDelta.Done(reason);
    }

    // {model, messages, tools?, stream, keep_alive, think?, options: {num_predict, temperature, top_p, top_k, num_ctx, repeat_penalty}}
    private void Body(Utf8JsonWriter writer, IReadOnlyList<AgentMessage> messages, IReadOnlyList<ToolSpec> tools, object? think)
    {
        writer.WriteStartObject();
        writer.WriteString("model", Model);
        writer.WriteStartArray("messages");
        foreach (AgentMessage turn in messages)
        {
            writer.WriteStartObject();
            writer.WriteString("role", turn.Role);
            writer.WriteString("content", turn.Content);
            if (turn.Images is { Count: > 0 } images)
            {
                writer.WriteStartArray("images");
                foreach (AgentImage image in images)
                {
                    if (!string.IsNullOrEmpty(image.Data))
                        writer.WriteStringValue(image.Data);
                }
                writer.WriteEndArray();
            }
            if (turn.Role == "tool" && turn.Name is not null)
                writer.WriteString("tool_name", turn.Name);
            if (turn.Role == "assistant" && turn.Calls is { Count: > 0 } calls)
            {
                writer.WriteStartArray("tool_calls");
                foreach (ToolCall call in calls)
                {
                    writer.WriteStartObject();
                    writer.WriteStartObject("function");
                    writer.WriteString("name", call.Name);
                    writer.WritePropertyName("arguments");
                    WriteArguments(writer, call.ArgumentsJson);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        if (tools.Count > 0)
            AgentTools.Write(writer, tools);
        writer.WriteBoolean("stream", true);
        writer.WriteString("keep_alive", "30m");
        switch (think)
        {
            case bool on:
                writer.WriteBoolean("think", on);
                break;
            case string level:
                writer.WriteString("think", level);
                break;
        }
        writer.WriteStartObject("options");
        writer.WriteNumber("num_predict", maxTokens);
        (contextTokens > 0 ? tuning with { Context = contextTokens } : tuning).WriteOllamaOptions(writer);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}

// The tools as the "tools" property both APIs take: [{type: function, function: {name, description, parameters}}]
internal static class AgentTools
{
    public static void Write(Utf8JsonWriter writer, IReadOnlyList<ToolSpec> tools)
    {
        writer.WriteStartArray("tools");
        foreach (ToolSpec tool in tools)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "function");
            writer.WriteStartObject("function");
            writer.WriteString("name", tool.Name);
            writer.WriteString("description", tool.Description);
            writer.WritePropertyName("parameters");
            try
            {
                using JsonDocument schema = JsonDocument.Parse(tool.ParametersJson);
                schema.WriteTo(writer);
            }
            catch (JsonException)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "object");
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
}
