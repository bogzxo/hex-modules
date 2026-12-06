using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hex.Core;

/// <summary>Tool calls written in the text by a model that doesn't make them natively.</summary>
internal static partial class ToolCallText
{
    /// <summary>How the tools and the way to call them are described in the system prompt for such a model.</summary>
    public static string Describe(IReadOnlyList<ToolSpec> tools)
    {
        var text = new StringBuilder();
        text.Append("You can call tools. To call one, answer with exactly:\n<tool_call>\n{\"name\": \"<tool>\", \"arguments\": {...}}\n</tool_call>\n");
        text.Append("One call per answer, then wait for its result. Tools:");
        foreach (ToolSpec tool in tools)
            text.Append("\n- ").Append(tool.Name).Append(": ").Append(FirstSentence(tool.Description)).Append(" Parameters: ").Append(Compact(tool.ParametersJson));
        return text.ToString();
    }

    /// <summary>
    /// The calls in a finished answer's text (&lt;tool_call&gt;{"name":..,"arguments":{..}}&lt;/tool_call&gt;, Qwen's and
    /// Hermes' way, or a fenced json block holding name and arguments), and the text without them.
    /// </summary>
    public static List<ToolCall> Find(string text, out string rest)
    {
        var calls = new List<ToolCall>();
        string found = Tagged().Replace(text, block => Read(block.Groups[1].Value, calls) ? string.Empty : block.Value);
        if (calls.Count == 0)
            found = Fenced().Replace(found, block => Read(block.Groups[1].Value, calls) ? string.Empty : block.Value);
        rest = found.Trim();
        return calls;
    }

    // Adds the call the JSON text holds to the calls; false when it isn't one
    private static bool Read(string json, List<ToolCall> calls)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json.Trim());
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (root.TryGetProperty("function", out JsonElement wrapped) && wrapped.ValueKind == JsonValueKind.Object)
                root = wrapped;
            if (!root.TryGetProperty("name", out JsonElement name) || name.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(name.GetString()))
                return false;
            if (!root.TryGetProperty("arguments", out JsonElement arguments) && !root.TryGetProperty("parameters", out arguments))
                return false;

            string written;
            if (arguments.ValueKind == JsonValueKind.Object)
                written = arguments.GetRawText();
            else if (arguments.ValueKind == JsonValueKind.String)
            {
                using JsonDocument inner = JsonDocument.Parse(arguments.GetString() ?? "");
                if (inner.RootElement.ValueKind != JsonValueKind.Object)
                    return false;
                written = inner.RootElement.GetRawText();
            }
            else
                return false;

            calls.Add(new ToolCall("call_" + (calls.Count + 1), name.GetString()!, written));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string FirstSentence(string description)
    {
        string one = description.ReplaceLineEndings(" ").Trim();
        int end = one.IndexOf(". ", StringComparison.Ordinal);
        return end >= 0 ? one[..(end + 1)] : one;
    }

    private static string Compact(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
                document.WriteTo(writer);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    [GeneratedRegex(@"<tool_call>(.*?)</tool_call>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Tagged();

    [GeneratedRegex(@"```(?:json)?[ \t]*\r?\n(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Fenced();
}
