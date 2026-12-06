using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Hex.Core.Notebooks;

/// <summary>
/// One message of the Jupyter messaging protocol (version 5.3), its header (who sent it and what it is), the header of the
/// message it answers, its metadata and its content, and any binary buffers after them. On the wire it's the frames
/// "&lt;IDS|MSG>", the HMAC-SHA256 of the four JSON parts in hex, then the four JSON parts, then the buffers, with the
/// identities of whoever it's for in front on a kernel's end of it.
/// </summary>
internal sealed class JupyterMessage
{
    public const string PROTOCOL = "5.3";
    private static readonly byte[] DELIMITER = "<IDS|MSG>"u8.ToArray();

    public required JsonObject Header { get; init; }
    public JsonObject ParentHeader { get; init; } = [];
    public JsonObject Metadata { get; init; } = [];
    public JsonObject Content { get; init; } = [];
    public List<byte[]> Buffers { get; init; } = [];

    /// <summary>What kind of message it is, execute_request, stream, status and so on.</summary>
    public string Type => Header["msg_type"]?.GetValue<string>() ?? string.Empty;

    /// <summary>Its own id, which the messages answering it carry as their parent's.</summary>
    public string Id => Header["msg_id"]?.GetValue<string>() ?? string.Empty;

    /// <summary>The id of the message this one answers, empty for none.</summary>
    public string ParentId => ParentHeader["msg_id"]?.GetValue<string>() ?? string.Empty;

    /// <summary>A new message of a session, its header filled in, answering nothing.</summary>
    public static JupyterMessage Make(string session, string type, JsonObject content) => new()
    {
        Header = new JsonObject
        {
            ["msg_id"] = Guid.NewGuid().ToString("N"),
            ["session"] = session,
            ["username"] = Environment.UserName,
            ["date"] = DateTimeOffset.UtcNow.ToString("o"),
            ["msg_type"] = type,
            ["version"] = PROTOCOL
        },
        Content = content
    };

    /// <summary>The frames to send it as from a client, signed with the connection's key (none when it's empty).</summary>
    public List<byte[]> ToFrames(byte[] key)
    {
        byte[] header = Json(Header), parent = Json(ParentHeader), metadata = Json(Metadata), content = Json(Content);
        var frames = new List<byte[]>(6 + Buffers.Count) { DELIMITER, SignBytes(key, header, parent, metadata, content), header, parent, metadata, content };
        frames.AddRange(Buffers);
        return frames;
    }

    /// <summary>
    /// A message out of the frames it came as, null when they aren't one or its signature isn't the key's (a message
    /// not from the kernel this connection was made with).
    /// </summary>
    public static JupyterMessage? FromFrames(IReadOnlyList<byte[]> frames, byte[] key)
    {
        int at = -1;
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i].AsSpan().SequenceEqual(DELIMITER))
            {
                at = i;
                break;
            }
        }

        if (at < 0 || frames.Count < at + 6)
            return null;

        byte[] header = frames[at + 2], parent = frames[at + 3], metadata = frames[at + 4], content = frames[at + 5];
        if (key.Length > 0)
        {
            ReadOnlySpan<byte> received = frames[at + 1];
            if (received.Length != 64)
                return null;
            Span<byte> digest = stackalloc byte[32];
            ComputeHmac(key, header, parent, metadata, content, digest);
            Span<byte> expected = stackalloc byte[64];
            ToLowerHex(digest, expected);
            if (!CryptographicOperations.FixedTimeEquals(received, expected))
                return null;
        }

        try
        {
            var buffers = new List<byte[]>(frames.Count - (at + 6));
            for (int i = at + 6; i < frames.Count; i++)
                buffers.Add(frames[i]);

            return new JupyterMessage
            {
                Header = JsonNode.Parse(header) as JsonObject ?? [],
                ParentHeader = JsonNode.Parse(parent) as JsonObject ?? [],
                Metadata = JsonNode.Parse(metadata) as JsonObject ?? [],
                Content = JsonNode.Parse(content) as JsonObject ?? [],
                Buffers = buffers
            };
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static byte[] Json(JsonObject part)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(128);
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
            part.WriteTo(writer);
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] SignBytes(byte[] key, byte[] header, byte[] parent, byte[] metadata, byte[] content)
    {
        if (key.Length == 0)
            return [];

        Span<byte> digest = stackalloc byte[32];
        ComputeHmac(key, header, parent, metadata, content, digest);
        byte[] hex = new byte[64];
        ToLowerHex(digest, hex);
        return hex;
    }

    // The signature, HMAC-SHA256 of the four parts one after the other, in lower case hex.
    private static void ComputeHmac(byte[] key, byte[] header, byte[] parent, byte[] metadata, byte[] content, Span<byte> destination)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(header);
        hmac.AppendData(parent);
        hmac.AppendData(metadata);
        hmac.AppendData(content);
        hmac.GetHashAndReset(destination);
    }

    private static void ToLowerHex(ReadOnlySpan<byte> bytes, Span<byte> destination)
    {
        ReadOnlySpan<byte> hex = "0123456789abcdef"u8;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            destination[i * 2] = hex[b >> 4];
            destination[i * 2 + 1] = hex[b & 0xF];
        }
    }
}
