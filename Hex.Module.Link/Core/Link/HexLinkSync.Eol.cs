using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Hex.Core;

/// <summary>The line ends a file uses, as the sync tells one side's convention from the other's.</summary>
internal enum HexLinkEol
{
    /// <summary>Not known, the file wasn't read (a base kept from before line ends were kept, or agreed by hash alone).</summary>
    Unknown,

    /// <summary>Text with no line end in it at all.</summary>
    None,

    /// <summary>Text whose every line ends in LF.</summary>
    Lf,

    /// <summary>Text whose every line ends in CR LF.</summary>
    Crlf,

    /// <summary>Text with more than one kind of line end, or a CR alone, which is sent exactly as it is.</summary>
    Mixed,

    /// <summary>Not text, never converted.</summary>
    Binary
}

/// <summary>
/// What a file both sides agreed on was on each side, kept per path: the hash of the bytes this side has
/// (<see cref="Local"/>) and of those the other side has (<see cref="Remote"/>), which are the same unless the two
/// differ only in line endings or a UTF-8 BOM, the hash of its text with CRLF folded into LF and the BOM ignored
/// (<see cref="Text"/>, null for a binary file or one not read), and each side's line endings.
/// </summary>
internal sealed record HexLinkSyncAgreed(string Local, string Remote, string? Text = null, HexLinkEol LocalEol = HexLinkEol.Unknown, HexLinkEol RemoteEol = HexLinkEol.Unknown, bool? Executable = null);

internal sealed partial class HexLinkSync
{
    // The text hash folds CRLF into LF and ignores a UTF-8 BOM. The original encoding still controls writes.
    private readonly record struct TextInfo(HexLinkEol Eol, string? Norm, string? Text, string? Encoding);

    private static TextInfo TextOf(byte[] bytes, bool ignoreUtf8Bom = true)
    {
        if (HexLinkFiles.Decode(bytes) is not { } decoded)
            return new TextInfo(HexLinkEol.Binary, null, null, null);
        int crlf = 0, lf = 0, cr = 0;
        string text = decoded.Text;
        ReadOnlySpan<char> rest = text.AsSpan();
        while (true)
        {
            int at = rest.IndexOfAny('\r', '\n');
            if (at < 0)
                break;
            if (rest[at] == '\r')
            {
                if (at + 1 < rest.Length && rest[at + 1] == '\n')
                {
                    crlf++;
                    rest = rest[(at + 2)..];
                    continue;
                }
                cr++;
            }
            else
            {
                lf++;
            }
            rest = rest[(at + 1)..];
        }

        HexLinkEol eol = (crlf, lf, cr) switch
        {
            (0, 0, 0) => HexLinkEol.None,
            ( > 0, 0, 0) => HexLinkEol.Crlf,
            (0, > 0, 0) => HexLinkEol.Lf,
            _ => HexLinkEol.Mixed
        };
        string encoding = ignoreUtf8Bom && decoded.Encoding == "utf-8-bom" ? "utf-8" : decoded.Encoding;
        return new TextInfo(eol, HashNormalizedText(encoding, text, crlf > 0), text, decoded.Encoding);
    }

    private static string HashNormalizedText(string encoding, string text, bool hasCrlf)
    {
        ReadOnlySpan<byte> prefix = encoding switch
        {
            "utf-8" => "utf-8\n"u8,
            "utf-8-bom" => "utf-8-bom\n"u8,
            "utf-16le" => "utf-16le\n"u8,
            "utf-16be" => "utf-16be\n"u8,
            _ => Encoding.UTF8.GetBytes(encoding + "\n")
        };

        if (!hasCrlf && text.Length <= 256 && prefix.Length <= 16)
        {
            Span<byte> stack = stackalloc byte[16 + 256 * 3];
            prefix.CopyTo(stack);
            int written = prefix.Length + Encoding.UTF8.GetBytes(text.AsSpan(), stack[prefix.Length..]);
            Span<byte> shortDigest = stackalloc byte[32];
            SHA256.HashData(stack[..written], shortDigest);
            return Convert.ToHexStringLower(shortDigest);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(prefix);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            Encoder encoder = Encoding.UTF8.GetEncoder();
            if (!hasCrlf)
            {
                AppendUtf8(hash, encoder, text.AsSpan(), buffer);
            }
            else
            {
                ReadOnlySpan<char> span = text.AsSpan();
                ReadOnlySpan<byte> lfByte = "\n"u8;
                while (true)
                {
                    int idx = span.IndexOf("\r\n", StringComparison.Ordinal);
                    if (idx < 0)
                    {
                        AppendUtf8(hash, encoder, span, buffer);
                        break;
                    }
                    if (idx > 0)
                        AppendUtf8(hash, encoder, span[..idx], buffer);
                    FlushUtf8(hash, encoder, buffer);
                    hash.AppendData(lfByte);
                    span = span[(idx + 2)..];
                }
            }
            FlushUtf8(hash, encoder, buffer);
            Span<byte> digest = stackalloc byte[32];
            hash.TryGetHashAndReset(digest, out _);
            return Convert.ToHexStringLower(digest);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        static void AppendUtf8(IncrementalHash hash, Encoder encoder, ReadOnlySpan<char> chars, byte[] buffer)
        {
            while (!chars.IsEmpty)
            {
                encoder.Convert(chars, buffer, flush: false, out int charsUsed, out int bytesUsed, out _);
                if (bytesUsed > 0)
                    hash.AppendData(buffer, 0, bytesUsed);
                chars = chars[charsUsed..];
            }
        }

        static void FlushUtf8(IncrementalHash hash, Encoder encoder, byte[] buffer)
        {
            encoder.Convert([], buffer, flush: true, out _, out int bytesUsed, out _);
            if (bytesUsed > 0)
                hash.AppendData(buffer, 0, bytesUsed);
        }
    }

    /// <summary>
    /// What a tree's manifest says of a file beside its hash, so two sides can tell files that only differ in line ends
    /// without reading them: the hash of its text with CR LF made LF and its line ends ("lf", "crlf" or "none"). Both null
    /// for a binary file or text with more than one kind of line end.
    /// </summary>
    public static (string? Text, string? Eol) TextAndEol(byte[] bytes)
    {
        TextInfo info = TextOf(bytes);
        return info.Eol switch
        {
            HexLinkEol.Lf => (info.Norm, "lf"),
            HexLinkEol.Crlf => (info.Norm, "crlf"),
            HexLinkEol.None => (info.Norm, "none"),
            _ => (null, null)
        };
    }

    /// <summary>
    /// Whether two files have the same bytes or text that differs only in line endings.
    /// </summary>
    public static bool SameText(byte[] one, byte[] other) => SameText(one, other, ignoreUtf8Bom: false);

    private static bool SameText(byte[] one, byte[] other, bool ignoreUtf8Bom) =>
        one.AsSpan().SequenceEqual(other) || (TextOf(one, ignoreUtf8Bom) is { Norm: { } a } &&
            TextOf(other, ignoreUtf8Bom) is { Norm: { } b } && a == b);

    // A text file with one kind of line end made the receiver's, when the receiver's is known and the other kind; a
    // binary file, a mixed one or one with no line ends goes exactly as it is
    private static byte[] Converted(byte[] bytes, TextInfo info, HexLinkEol target)
    {
        if (info.Text is null || info.Encoding is null || info.Eol is not (HexLinkEol.Lf or HexLinkEol.Crlf)
            || target is not (HexLinkEol.Lf or HexLinkEol.Crlf) || target == info.Eol)
            return bytes;
        string made = target == HexLinkEol.Crlf ? info.Text.Replace("\n", "\r\n", StringComparison.Ordinal) : info.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return HexLinkFiles.Encode(made, info.Encoding) ?? bytes;
    }

    // How many agreed text files use each kind of line end on each side, for a new file to take the receiver's
    private int localLf, localCrlf, remoteLf, remoteCrlf;

    // A base set (under the gate), the counts of line ends kept with it
    private void SetBase(string path, HexLinkSyncAgreed agreed)
    {
        if (!bases.TryGetValue(path, out HexLinkSyncAgreed? was) || was != agreed)
        {
            RemoveBase(path);
            bases[path] = agreed;
            Count(agreed, 1);
            stateRevision++;
        }
        tries.Remove(path);
        // A later watch report is the current remote state. The agreement only records what this operation handled.
        if (remoteObservedWhileWorking.Contains(path))
            return;
        string? eol = EolWord(agreed.RemoteEol);
        bool knownText = agreed.Text is not null && eol is "lf" or "crlf" or "none";
        HexLinkTreeFile? previous = remote.GetValueOrDefault(path);
        remote[path] = new HexLinkTreeFile(path, agreed.Remote, previous?.Size ?? 0,
            knownText ? agreed.Text : null, knownText ? eol : null, agreed.Executable ?? previous?.Executable);
    }

    private void RemoveBase(string path)
    {
        if (bases.Remove(path, out HexLinkSyncAgreed? was))
        {
            Count(was, -1);
            stateRevision++;
        }
    }

    private void Count(HexLinkSyncAgreed agreed, int by)
    {
        if (agreed.LocalEol == HexLinkEol.Lf)
            localLf += by;
        else if (agreed.LocalEol == HexLinkEol.Crlf)
            localCrlf += by;
        if (agreed.RemoteEol == HexLinkEol.Lf)
            remoteLf += by;
        else if (agreed.RemoteEol == HexLinkEol.Crlf)
            remoteCrlf += by;
    }

    // The line ends most agreed text files of the folder have on one side, unknown when it's even or nothing's known
    private HexLinkEol Most(bool here)
    {
        lock (gate)
        {
            (int lf, int crlf) = here ? (localLf, localCrlf) : (remoteLf, remoteCrlf);
            return lf > crlf ? HexLinkEol.Lf : crlf > lf ? HexLinkEol.Crlf : HexLinkEol.Unknown;
        }
    }

    // The base both sides come to when each has bytes of its own, read: the hash of each and their line ends
    private static HexLinkSyncAgreed AgreedOf(byte[] local, byte[] remote)
    {
        TextInfo here = TextOf(local), there = TextOf(remote);
        string hash = HexLinkFiles.Hash(local);
        if (here.Norm is not null) HexLinkMerge.RememberBase(hash, local);
        return new HexLinkSyncAgreed(hash, HexLinkFiles.Hash(remote), here.Norm, here.Eol, there.Eol);
    }

    // Both sides have the same bytes, known by their hash alone (line ends not read)
    private static HexLinkSyncAgreed Identical(string hash) => new(hash, hash);
}
