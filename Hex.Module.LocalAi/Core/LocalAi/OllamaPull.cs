using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hex.Core;

/// <summary>Pulls a model into Ollama through its streaming <c>/api/pull</c> endpoint, reporting status and byte progress.</summary>
internal static class OllamaPull
{
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15) })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>Normalises an Ollama API URL (which may end with <c>/v1</c> or <c>/api/chat</c>) to its server root.</summary>
    public static string RootOf(string? url)
    {
        string root = string.IsNullOrWhiteSpace(url) ? HexSettings.OLLAMA_URL : url.Trim().TrimEnd('/');
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            root = root[..^3];
        int at = root.IndexOf("/api", StringComparison.OrdinalIgnoreCase);
        if (at > 0)
            root = root[..at];
        return root.TrimEnd('/');
    }

    /// <summary>Pulls <paramref name="modelName"/> on Ollama, invoking <paramref name="progress"/> with (status, completedBytes, totalBytes).</summary>
    public static async Task PullAsync(string? ollamaUrl, string modelName, Action<string, long, long>? progress, CancellationToken cancel, HttpClient? client = null)
    {
        if (string.IsNullOrWhiteSpace(modelName))
            throw new ArgumentException("Model name is required.", nameof(modelName));

        client ??= SharedHttp;
        string endpoint = RootOf(ollamaUrl) + "/api/pull";
        string payload = new JsonObject { ["name"] = modelName.Trim(), ["stream"] = true }.ToJsonString();

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            throw new HttpRequestException($"Ollama returned {(int)response.StatusCode} {response.ReasonPhrase}{(string.IsNullOrWhiteSpace(body) ? "" : ": " + body.Trim())}");
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!cancel.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(cancel).ConfigureAwait(false);
            if (line is null)
                break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("error", out JsonElement err) && err.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(err.GetString()))
                    throw new InvalidOperationException(err.GetString());
                string status = root.TryGetProperty("status", out JsonElement st) && st.ValueKind == JsonValueKind.String ? st.GetString() ?? "" : "";
                long completed = root.TryGetProperty("completed", out JsonElement c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out long cv) ? cv : 0;
                long total = root.TryGetProperty("total", out JsonElement t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out long tv) ? tv : 0;
                progress?.Invoke(status, completed, total);
            }
            catch (JsonException)
            {
            }
        }
    }
}
