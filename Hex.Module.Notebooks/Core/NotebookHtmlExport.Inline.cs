using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Hex.Core.Notebooks;

// Inline markdown written as HTML for an export: formulas through NotebookMath, escapes, hard line breaks, code spans,
// links, pictures out of cell attachments, autolinks, inline HTML passed to Clean, entities and emphasis.
internal static partial class NotebookHtmlExport
{
    // A placeholder for a piece of inline HTML already made, kept out of the way of emphasis
    private const char OPAQUE = '\u0001', OPAQUE_END = '\u0002';

    // Helper method for a block's text as inline HTML, its formulas drawn and the rest written out
    private static string Inline(string text, JsonObject? attachments, NotebookHtmlOptions options)
    {
        var html = new StringBuilder();
        foreach (NotebookMath.Piece piece in NotebookMath.Split(text))
            html.Append(piece.Math ? Formula(piece.Text, piece.Display, options) : InlineText(piece.Text, attachments, options));
        return html.ToString();
    }

    private static string InlineText(string text, JsonObject? attachments, NotebookHtmlOptions options)
    {
        var opaque = new List<string>();
        var plain = new StringBuilder(text.Length);
        void Opaque(string html)
        {
            plain.Append(OPAQUE).Append(opaque.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(OPAQUE_END);
            opaque.Add(html);
        }

        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                char next = text[i + 1];
                if (next == '\n')
                {
                    Opaque("<br>\n");
                    i += 2;
                    continue;
                }

                if (char.IsAsciiLetterOrDigit(next) || next > 127 || char.IsWhiteSpace(next))
                {
                    plain.Append('\\');
                    i++;
                    continue;
                }

                Opaque(EncodeChar(next));
                i += 2;
                continue;
            }

            if (c == '\n')
            {
                int spaces = 0;
                while (plain.Length - spaces - 1 >= 0 && plain[plain.Length - spaces - 1] == ' ')
                    spaces++;
                if (spaces >= 2)
                {
                    plain.Length -= spaces;
                    Opaque("<br>\n");
                }
                else
                {
                    plain.Append('\n');
                }

                i++;
                continue;
            }

            if (c == '`')
            {
                int run = 1;
                while (i + run < text.Length && text[i + run] == '`')
                    run++;
                string ticks = new('`', run);
                int end = text.IndexOf(ticks, i + run, StringComparison.Ordinal);
                if (end > 0)
                {
                    string code = text[(i + run)..end].Replace('\n', ' ');
                    if (code.Length > 2 && code[0] == ' ' && code[^1] == ' ')
                        code = code[1..^1];
                    Opaque("<code>" + Encode(code) + "</code>");
                    i = end + run;
                    continue;
                }

                plain.Append(ticks);
                i += run;
                continue;
            }

            if ((c == '!' && i + 1 < text.Length && text[i + 1] == '[' || c == '[') && LinkAt(text, c == '!' ? i + 1 : i) is { } link)
            {
                if (c == '!')
                    Opaque(Picture(link.Label, link.Target, attachments));
                else
                {
                    string label = Inline(link.Label, attachments, options);
                    Opaque(SafeLink(link.Target) ? $"<a href=\"{Encode(link.Target)}\">{label}</a>" : $"<span class=\"link\">{label}</span>");
                }

                i = link.End;
                continue;
            }

            if (c == '<')
            {
                int end = text.IndexOf('>', i + 1);
                string inside = end > i ? text[(i + 1)..end] : string.Empty;
                if (end > i && (inside.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || inside.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || inside.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) && !inside.Any(char.IsWhiteSpace))
                {
                    Opaque($"<a href=\"{Encode(inside)}\">{Encode(inside)}</a>");
                    i = end + 1;
                    continue;
                }

                // Markup a cell has in it, kept for Clean to say what's safe of it
                if (end > i && inside.Length > 0 && (char.IsAsciiLetter(inside[0]) || inside[0] == '/' && inside.Length > 1 && char.IsAsciiLetter(inside[1]) || inside.StartsWith("!--", StringComparison.Ordinal)))
                {
                    Opaque(text[i..(end + 1)]);
                    i = end + 1;
                    continue;
                }

                plain.Append("&lt;");
                i++;
                continue;
            }

            if (c == '&' && Entity().Match(text, i) is { Success: true } entity && entity.Index == i)
            {
                Opaque(entity.Value);
                i += entity.Length;
                continue;
            }

            switch (c)
            {
                case '<': plain.Append("&lt;"); break;
                case '>': plain.Append("&gt;"); break;
                case '&': plain.Append("&amp;"); break;
                case '"': plain.Append("&quot;"); break;
                default: plain.Append(c); break;
            }
            i++;
        }

        string emphasised = Strong().Replace(plain.ToString(), "<strong>$2</strong>");
        emphasised = Struck().Replace(emphasised, "<del>$1</del>");
        emphasised = Emphasis().Replace(emphasised, "<em>$1</em>");
        emphasised = Underscored().Replace(emphasised, "<em>$1</em>");
        return OpaquePattern().Replace(emphasised, match => opaque[int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)]);
    }

    private static string EncodeChar(char c) => c switch
    {
        '<' => "&lt;",
        '>' => "&gt;",
        '&' => "&amp;",
        '"' => "&quot;",
        _ => new string(c, 1)
    };

    // Helper method for [label](target "title") starting at a [, null when there isn't one there
    private static (string Label, string Target, int End)? LinkAt(string text, int open)
    {
        int depth = 0, close = -1;
        for (int at = open; at < text.Length; at++)
        {
            if (text[at] == '\\') { at++; continue; }
            if (text[at] == '[') depth++;
            else if (text[at] == ']' && --depth == 0) { close = at; break; }
        }

        if (close < 0 || close + 1 >= text.Length || text[close + 1] != '(')
            return null;
        int end = text.IndexOf(')', close + 2);
        if (end < 0)
            return null;
        string target = text[(close + 2)..end].Trim();
        if (target.StartsWith('<') && target.IndexOf('>') is > 0 and var shut)
            target = target[1..shut];
        else if (target.IndexOf(' ') is > 0 and var space)
            target = target[..space];
        return (text[(open + 1)..close], target, end + 1);
    }

    // Helper method for a picture markdown shows, out of the cell's attachments or already in the page, never fetched
    private static string Picture(string alt, string target, JsonObject? attachments)
    {
        if (target.StartsWith("attachment:", StringComparison.OrdinalIgnoreCase))
        {
            string name = Uri.UnescapeDataString(target["attachment:".Length..]);
            if (attachments?[name] is JsonObject bundle)
            {
                if (bundle["image/svg+xml"] is { } svg && SvgImage(NotebookFile.Text(svg), alt, null) is { } vector)
                    return vector;
                foreach (string mime in RASTERS)
                {
                    if (bundle[mime] is { } raster && RasterImage(mime, NotebookFile.Text(raster), alt, null) is { } picture)
                        return picture;
                }
            }

            return $"<span class=\"missing\">[{Encode(alt.Length > 0 ? alt : name)}, attachment {Encode(name)} is missing]</span>";
        }

        if (EmbeddedImage(target))
            return $"<img class=\"picture\" src=\"{Encode(target)}\" alt=\"{Encode(alt)}\">";
        string title = SafeLink(target) ? $" title=\"{Encode(target)}\"" : string.Empty;
        return $"<span class=\"missing\"{title}>[{Encode(alt.Length > 0 ? alt : "image")}, not embedded in the notebook]</span>";
    }

    [GeneratedRegex(@"&(#[0-9]{1,7}|#[xX][0-9a-fA-F]{1,6}|[A-Za-z][A-Za-z0-9]{1,31});")]
    private static partial Regex Entity();

    [GeneratedRegex(@"(\*\*|__)(?=\S)(.+?)(?<=\S)\1", RegexOptions.Singleline)]
    private static partial Regex Strong();

    [GeneratedRegex(@"~~(?=\S)(.+?)(?<=\S)~~", RegexOptions.Singleline)]
    private static partial Regex Struck();

    [GeneratedRegex(@"\*(?=[^\s*])(.+?)(?<=[^\s*])\*", RegexOptions.Singleline)]
    private static partial Regex Emphasis();

    [GeneratedRegex(@"(?<![\p{L}\p{N}_])_(?=[^\s_])(.+?)(?<=[^\s_])_(?![\p{L}\p{N}_])", RegexOptions.Singleline)]
    private static partial Regex Underscored();

    [GeneratedRegex("\u0001([0-9]+)\u0002")]
    private static partial Regex OpaquePattern();
}
