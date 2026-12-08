using System.Security.Cryptography;
using System.Text.Json;

namespace Hex.Core;

/// <summary>Where a local agent's conversations are kept between turns and restarts: one JSON file a session in a folder.</summary>
internal sealed class LocalAgentStore(string folder)
{
    public string Folder => folder;

    /// <summary>A new session id: local-, the time, and six random hex digits.</summary>
    public string NewSession() =>
        "local-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();

    /// <summary>Writes the conversation to the session's file, through a temporary file so a crash never leaves half of one.</summary>
    public void Save(string session, IReadOnlyList<AgentMessage> conversation)
    {
        Directory.CreateDirectory(folder);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var m in conversation)
            {
                writer.WriteStartObject();
                writer.WriteString("role", m.Role);
                writer.WriteString("content", m.Content);
                if (m.Calls is { Count: > 0 })
                {
                    writer.WriteStartArray("calls");
                    foreach (var c in m.Calls)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", c.Id);
                        writer.WriteString("name", c.Name);
                        writer.WriteString("arguments", c.ArgumentsJson);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                if (m.CallId != null)
                    writer.WriteString("callId", m.CallId);
                if (m.Name != null)
                    writer.WriteString("name", m.Name);
                if (m.Images is { Count: > 0 })
                {
                    writer.WriteStartArray("images");
                    foreach (var img in m.Images)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("mediaType", img.MediaType);
                        if (!string.IsNullOrEmpty(img.Path))
                            writer.WriteString("path", img.Path);
                        else if (!string.IsNullOrEmpty(img.Data))
                            writer.WriteString("data", img.Data);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        string path = PathOf(session);
        string temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(temp, stream.ToArray());
        File.Move(temp, path, true);
    }

    /// <summary>The session's conversation, null when it has no file or the file isn't one.</summary>
    public List<AgentMessage>? Load(string session)
    {
        try
        {
            string path = PathOf(session);
            if (!File.Exists(path))
                return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null;
            var result = new List<AgentMessage>();
            foreach (var e in document.RootElement.EnumerateArray())
            {
                List<ToolCall>? calls = null;
                if (e.TryGetProperty("calls", out var array) && array.ValueKind == JsonValueKind.Array)
                {
                    calls = [];
                    foreach (var c in array.EnumerateArray())
                        calls.Add(new ToolCall(Str(c, "id") ?? "", Str(c, "name") ?? "", Str(c, "arguments") ?? "{}"));
                }
                List<AgentImage>? images = null;
                if (e.TryGetProperty("images", out var imgArray) && imgArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var img in imgArray.EnumerateArray())
                    {
                        string mediaType = Str(img, "mediaType") ?? "image/png";
                        string? imgPath = Str(img, "path");
                        string? data = Str(img, "data");
                        if (string.IsNullOrEmpty(data) && !string.IsNullOrEmpty(imgPath) && File.Exists(imgPath))
                        {
                            try { data = Convert.ToBase64String(File.ReadAllBytes(imgPath)); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        }
                        if (!string.IsNullOrEmpty(data))
                            (images ??= []).Add(new AgentImage(mediaType, data, imgPath));
                    }
                }
                result.Add(new AgentMessage(Str(e, "role") ?? "user", Str(e, "content") ?? "", calls, Str(e, "callId"), Str(e, "name"), images));
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private string PathOf(string session) => Path.Combine(folder, Path.GetFileName(session) + ".json");

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
