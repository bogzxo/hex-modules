using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Hex.Core;

internal sealed partial class LlamaCppServer
{
    private static readonly HttpClient sharedRequestClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(3),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    // A router says /health ok before any model is in: one token asked of the code model loads it, and it's ready when that answers
    private async Task<bool> LoadsCodeModel(string root, string alias, Stopwatch until, TimeSpan most, CancellationToken cancel)
    {
        string named = JsonSerializer.Serialize(alias, LlamaCppJson.Default.String);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(most > until.Elapsed ? most - until.Elapsed : TimeSpan.FromSeconds(1));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, root + "/completion")
            {
                Content = new StringContent("{\"model\":" + named + ",\"prompt\":\"//\",\"n_predict\":1}", Encoding.UTF8, "application/json"),
            };
            using HttpResponseMessage answered = await sharedRequestClient.SendAsync(request, deadline.Token).ConfigureAwait(false);
            return answered.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !cancel.IsCancellationRequested)
        {
            return false;
        }
    }

    // Whether /health says it's ready
    private async Task<bool> Healthy(string root, CancellationToken cancel)
    {
        try
        {
            using HttpResponseMessage answered = await http.GetAsync(root + "/health", cancel).ConfigureAwait(false);
            return answered.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>The names of the models a llama-server on this machine answers to, null when nothing answers there.</summary>
    public async Task<List<string>?> Answers(string root, CancellationToken cancel)
    {
        try
        {
            using HttpResponseMessage answered = await http.GetAsync(root + "/v1/models", cancel).ConfigureAwait(false);
            if (!answered.IsSuccessStatusCode)
                return [];
            using JsonDocument json = JsonDocument.Parse(await answered.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
            return Models(json.RootElement);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException && !cancel.IsCancellationRequested)
        {
            return e is JsonException ? [] : null;
        }
    }

    /// <summary>The id a running server or router knows a model file by (the file its status args name with --model), null when none is that file.</summary>
    public async Task<string?> AliasOfFile(string root, string modelPath, CancellationToken cancel)
    {
        try
        {
            using HttpResponseMessage answered = await http.GetAsync(root + "/v1/models", cancel).ConfigureAwait(false);
            if (!answered.IsSuccessStatusCode)
                return null;
            using JsonDocument json = JsonDocument.Parse(await answered.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
            return AliasOfFile(json.RootElement, modelPath);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException && !cancel.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The id of the model in a /v1/models answer whose status args load the same file name as <paramref name="modelPath"/>.</summary>
    public static string? AliasOfFile(JsonElement root, string modelPath)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            return null;
        string wanted = Path.GetFileName(modelPath.Replace('\\', '/'));
        foreach (JsonElement model in data.EnumerateArray())
        {
            if (!model.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.String
                || !model.TryGetProperty("status", out JsonElement status) || status.ValueKind != JsonValueKind.Object
                || !status.TryGetProperty("args", out JsonElement args) || args.ValueKind != JsonValueKind.Array)
                continue;
            string? previous = null;
            foreach (JsonElement arg in args.EnumerateArray())
            {
                string? text = arg.ValueKind == JsonValueKind.String ? arg.GetString() : null;
                if (previous is "--model" or "-m" && text is not null
                    && string.Equals(Path.GetFileName(text.Replace('\\', '/')), wanted, StringComparison.OrdinalIgnoreCase))
                    return id.GetString();
                previous = text;
            }
        }
        return null;
    }

    /// <summary>The ids of the models loaded now: a router says each one's status, a plain server lists only what it has loaded.</summary>
    public static List<string> Loaded(JsonElement root)
    {
        var names = new List<string>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            return names;
        foreach (JsonElement model in data.EnumerateArray())
        {
            if (!model.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.String)
                continue;
            bool loaded = true;
            if (model.TryGetProperty("status", out JsonElement status) && status.ValueKind == JsonValueKind.Object
                && status.TryGetProperty("value", out JsonElement value) && value.ValueKind == JsonValueKind.String)
                loaded = value.GetString() == "loaded";
            if (loaded)
                names.Add(id.GetString()!);
        }
        return names;
    }

    /// <summary>Every model a /v1/models answer lists, with its state ("loaded" when a plain server lists it without one) and the file its status args load.</summary>
    public static List<LlamaCppRouterModel> RouterModels(JsonElement root)
    {
        var models = new List<LlamaCppRouterModel>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            return models;
        foreach (JsonElement model in data.EnumerateArray())
        {
            if (!model.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.String)
                continue;
            string state = "loaded";
            string? file = null;
            if (model.TryGetProperty("status", out JsonElement status) && status.ValueKind == JsonValueKind.Object)
            {
                if (status.TryGetProperty("value", out JsonElement value) && value.ValueKind == JsonValueKind.String)
                    state = value.GetString() ?? state;
                if (status.TryGetProperty("args", out JsonElement args) && args.ValueKind == JsonValueKind.Array)
                {
                    string? previous = null;
                    foreach (JsonElement arg in args.EnumerateArray())
                    {
                        string? text = arg.ValueKind == JsonValueKind.String ? arg.GetString() : null;
                        if (previous is "--model" or "-m" && text is not null)
                            file = Path.GetFileName(text.Replace('\\', '/'));
                        previous = text;
                    }
                }
            }
            models.Add(new LlamaCppRouterModel(id.GetString()!, state, file));
        }
        return models;
    }

    /// <summary>Every model of the server at a port with its state, null when nothing answers.</summary>
    public async Task<List<LlamaCppRouterModel>?> RouterAt(int port, CancellationToken cancel)
    {
        try
        {
            using HttpResponseMessage answered = await http.GetAsync(LlamaCppServerArgs.Root(port) + "/v1/models", cancel).ConfigureAwait(false);
            if (!answered.IsSuccessStatusCode)
                return null;
            using JsonDocument json = JsonDocument.Parse(await answered.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
            return RouterModels(json.RootElement);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The model names in an OpenAI /v1/models answer, and the aliases llama-server adds to them.</summary>
    public static List<string> Models(JsonElement root)
    {
        var names = new List<string>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            return names;
        foreach (JsonElement model in data.EnumerateArray())
        {
            if (model.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String)
                names.Add(id.GetString()!);
            if (model.TryGetProperty("aliases", out JsonElement aliases) && aliases.ValueKind == JsonValueKind.Array)
                names.AddRange(aliases.EnumerateArray().Where(alias => alias.ValueKind == JsonValueKind.String).Select(alias => alias.GetString()!));
        }
        return names;
    }

    /// <summary>
    /// How fast the running model is: it's asked to go on from a line of code (its own /completion, which says its
    /// timings), and what it wrote and how fast it read and wrote are given back.
    /// </summary>
    public async Task<LlamaCppSpeed> Measure(int port, string model, CancellationToken cancel)
    {
        // The model named, which a router needs to know which of its models is meant
        string named = JsonSerializer.Serialize(model, LlamaCppJson.Default.String);
        using var request = new HttpRequestMessage(HttpMethod.Post, LlamaCppServerArgs.Root(port) + "/completion")
        {
            Content = new StringContent("{\"model\":" + named + ",\"prompt\":\"// A C# method that says whether a number is prime\\nstatic bool IsPrime(int n)\\n{\\n\",\"n_predict\":96,\"temperature\":0,\"cache_prompt\":false}",
                Encoding.UTF8, "application/json"),
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using HttpResponseMessage answered = await sharedRequestClient.SendAsync(request, deadline.Token).ConfigureAwait(false);
        string body = await answered.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
        if (!answered.IsSuccessStatusCode)
            throw new HttpRequestException($"llama-server said {(int)answered.StatusCode}: {body[..Math.Min(body.Length, 200)]}");
        return Speed(body);
    }

    /// <summary>The speed in llama-server's /completion answer, its timings and its content.</summary>
    public static LlamaCppSpeed Speed(string body)
    {
        using JsonDocument json = JsonDocument.Parse(body);
        JsonElement root = json.RootElement;
        string text = root.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.String ? content.GetString()! : string.Empty;
        double read = 0, wrote = 0;
        int tokens = 0;
        if (root.TryGetProperty("timings", out JsonElement timings) && timings.ValueKind == JsonValueKind.Object)
        {
            read = timings.TryGetProperty("prompt_per_second", out JsonElement p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0;
            wrote = timings.TryGetProperty("predicted_per_second", out JsonElement g) && g.ValueKind == JsonValueKind.Number ? g.GetDouble() : 0;
            tokens = timings.TryGetProperty("predicted_n", out JsonElement n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0;
        }
        return new LlamaCppSpeed(read, wrote, tokens, text);
    }
}
