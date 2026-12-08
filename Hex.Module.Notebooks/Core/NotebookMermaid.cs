using System.Globalization;
using System.Numerics;
using System.Text;
using Horizon.UI.Skinning;

namespace Hex.Core.Notebooks;

internal enum MermaidDiagramKind
{
    Flowchart,
    Sequence,
    State
}

internal readonly record struct MermaidSvg(string Svg, float Width, float Height, MermaidDiagramKind Kind);

internal readonly record struct MermaidAccent(string SubgraphFill, string SubgraphBorder, string SubgraphHeader);

/// <summary>
/// Theme palette for rendered Mermaid SVG diagrams, resolved live from <see cref="UISkin"/> / <see cref="UISkinTokens"/>
/// so Dark and Light themes stay consistent with the surrounding Markdown page.
/// </summary>
internal sealed record MermaidTheme(
    bool IsDark,
    string CanvasFill,
    string CanvasBorder,
    string NodeFill,
    string NodeBorder,
    string NodeText,
    string MutedText,
    string Accent,
    string EdgeStroke,
    string EdgeLabelFill,
    string EdgeLabelBorder,
    string EdgeLabelText,
    string LifelineStroke,
    string NoteFill,
    string NoteBorder,
    string NoteText,
    string ActivationFill,
    string ActivationBorder,
    string FrameFill,
    string FrameBorder,
    string FrameLabelFill,
    MermaidAccent[] SubgraphAccents,
    string FontFamily = "Segoe UI, Inter, Helvetica, Arial, sans-serif")
{
    public static MermaidTheme Dark { get; } = Create(
        isDark: true,
        field: new Vector4(0.11f, 0.12f, 0.15f, 1.0f),
        panel: new Vector4(0.14f, 0.16f, 0.20f, 1.0f),
        raised: new Vector4(0.18f, 0.20f, 0.25f, 1.0f),
        border: new Vector4(0.86f, 0.90f, 0.96f, 0.16f),
        text: new Vector4(0.91f, 0.93f, 0.96f, 1.0f),
        dimText: new Vector4(0.66f, 0.71f, 0.78f, 1.0f),
        accent: new Vector4(0.36f, 0.65f, 0.98f, 1.0f),
        info: new Vector4(0.38f, 0.74f, 1.0f, 1.0f),
        success: new Vector4(0.36f, 0.82f, 0.56f, 1.0f),
        warning: new Vector4(0.95f, 0.74f, 0.34f, 1.0f));

    public static MermaidTheme Light { get; } = Create(
        isDark: false,
        field: new Vector4(0.98f, 0.98f, 0.99f, 1.0f),
        panel: new Vector4(0.94f, 0.95f, 0.97f, 1.0f),
        raised: new Vector4(1.0f, 1.0f, 1.0f, 1.0f),
        border: new Vector4(0.12f, 0.15f, 0.20f, 0.16f),
        text: new Vector4(0.12f, 0.14f, 0.18f, 1.0f),
        dimText: new Vector4(0.38f, 0.43f, 0.50f, 1.0f),
        accent: new Vector4(0.16f, 0.46f, 0.86f, 1.0f),
        info: new Vector4(0.12f, 0.52f, 0.78f, 1.0f),
        success: new Vector4(0.16f, 0.56f, 0.36f, 1.0f),
        warning: new Vector4(0.76f, 0.48f, 0.10f, 1.0f));

    public static MermaidTheme FromSkin(UISkin? skin)
    {
        if (skin is null)
            return Dark;

        UISkinTokens tokens = skin.Tokens;
        UIPalette palette = skin.Palette;
        bool isDark = tokens.IsDark;

        UISurfaceRecipe canvas = tokens.ResolveSurface(UISurfaceRole.Canvas);
        UISurfaceRecipe card = tokens.ResolveSurface(UISurfaceRole.Card);
        UISurfaceRecipe raised = tokens.ResolveSurface(UISurfaceRole.Raised);

        Vector4 field = Opaque(canvas.Fill, isDark ? new Vector4(0.11f, 0.12f, 0.15f, 1.0f) : new Vector4(0.98f, 0.98f, 0.99f, 1.0f));
        Vector4 panel = Composite(card.Fill, field);
        Vector4 nodeSurface = Composite(raised.Fill, panel);
        Vector4 border = card.Border.W > 0.0f ? card.Border : palette.Border;
        Vector4 text = Opaque(tokens.ResolveInk(UIInkRole.Primary), isDark ? Vector4.One : new Vector4(0.1f, 0.1f, 0.12f, 1.0f));
        Vector4 muted = Composite(tokens.ResolveInk(UIInkRole.Muted), panel);

        return Create(
            isDark,
            field,
            panel,
            nodeSurface,
            border,
            text,
            muted,
            Opaque(tokens.ResolveInk(UIInkRole.Accent), Dark.IsDark ? new Vector4(0.36f, 0.65f, 0.98f, 1.0f) : new Vector4(0.16f, 0.46f, 0.86f, 1.0f)),
            Opaque(tokens.ResolveInk(UIInkRole.Info), palette.Info),
            Opaque(tokens.ResolveInk(UIInkRole.Success), palette.Success),
            Opaque(tokens.ResolveInk(UIInkRole.Warning), palette.Warning));
    }

    private static MermaidTheme Create(
        bool isDark,
        Vector4 field,
        Vector4 panel,
        Vector4 raised,
        Vector4 border,
        Vector4 text,
        Vector4 dimText,
        Vector4 accent,
        Vector4 info,
        Vector4 success,
        Vector4 warning)
    {
        Vector4 canvasFill = Mix(field, panel, isDark ? 0.55f : 0.45f);
        Vector4 canvasBorder = Composite(border.W > 0.0f ? border : (text with { W = isDark ? 0.14f : 0.16f }), canvasFill);

        // Ensure node cards have subtle but unmistakable elevation against the canvas in both themes.
        Vector4 nodeFill = isDark
            ? Mix(raised, text, 0.03f)
            : Mix(raised, Vector4.One, 0.65f);
        Vector4 nodeBorder = Mix(canvasBorder, text, isDark ? 0.16f : 0.14f);

        Vector4 edgeStroke = Mix(dimText, text, isDark ? 0.30f : 0.22f);
        Vector4 edgeLabelFill = Mix(canvasFill, nodeFill, 0.70f);
        Vector4 edgeLabelBorder = canvasBorder;
        Vector4 edgeLabelText = Mix(text, dimText, 0.18f);

        Vector4 lifelineStroke = Mix(canvasFill, dimText, isDark ? 0.42f : 0.45f);
        Vector4 noteFill = Mix(canvasFill, warning, isDark ? 0.14f : 0.12f);
        Vector4 noteBorder = Mix(canvasFill, warning, isDark ? 0.48f : 0.44f);
        Vector4 activationFill = Mix(canvasFill, accent, isDark ? 0.24f : 0.18f);
        Vector4 activationBorder = Mix(canvasFill, accent, isDark ? 0.68f : 0.60f);
        Vector4 frameFill = Mix(canvasFill, text, isDark ? 0.03f : 0.025f);
        Vector4 frameBorder = Mix(canvasFill, dimText, isDark ? 0.40f : 0.36f);
        Vector4 frameLabelFill = Mix(canvasFill, accent, isDark ? 0.20f : 0.14f);

        Vector4[] tones = [accent, info, success, warning];
        var accents = new MermaidAccent[tones.Length];
        for (int i = 0; i < tones.Length; i++)
        {
            Vector4 tone = tones[i];
            Vector4 subFill = Mix(canvasFill, tone, isDark ? 0.09f : 0.065f);
            Vector4 subBorder = Mix(canvasFill, tone, isDark ? 0.42f : 0.38f);
            Vector4 subHeader = isDark
                ? Mix(tone, text, 0.36f)
                : Mix(tone, text, 0.30f);
            accents[i] = new MermaidAccent(Hex(subFill), Hex(subBorder), Hex(subHeader));
        }

        return new MermaidTheme(
            IsDark: isDark,
            CanvasFill: Hex(canvasFill),
            CanvasBorder: Hex(canvasBorder),
            NodeFill: Hex(nodeFill),
            NodeBorder: Hex(nodeBorder),
            NodeText: Hex(text),
            MutedText: Hex(dimText),
            Accent: Hex(accent),
            EdgeStroke: Hex(edgeStroke),
            EdgeLabelFill: Hex(edgeLabelFill),
            EdgeLabelBorder: Hex(edgeLabelBorder),
            EdgeLabelText: Hex(edgeLabelText),
            LifelineStroke: Hex(lifelineStroke),
            NoteFill: Hex(noteFill),
            NoteBorder: Hex(noteBorder),
            NoteText: Hex(text),
            ActivationFill: Hex(activationFill),
            ActivationBorder: Hex(activationBorder),
            FrameFill: Hex(frameFill),
            FrameBorder: Hex(frameBorder),
            FrameLabelFill: Hex(frameLabelFill),
            SubgraphAccents: accents);
    }

    public MermaidAccent SubgraphAccentAt(int index) =>
        SubgraphAccents.Length > 0 ? SubgraphAccents[Math.Abs(index) % SubgraphAccents.Length] : new(CanvasFill, CanvasBorder, NodeText);

    private static Vector4 Opaque(Vector4 color, Vector4 fallback) =>
        color.W > 0.01f ? color with { W = 1.0f } : fallback with { W = 1.0f };

    private static Vector4 Composite(Vector4 fg, Vector4 bg)
    {
        float a = Math.Clamp(fg.W, 0.0f, 1.0f);
        return new Vector4(
            fg.X * a + bg.X * (1.0f - a),
            fg.Y * a + bg.Y * (1.0f - a),
            fg.Z * a + bg.Z * (1.0f - a),
            1.0f);
    }

    private static Vector4 Mix(Vector4 a, Vector4 b, float t)
    {
        t = Math.Clamp(t, 0.0f, 1.0f);
        return new Vector4(
            a.X + (b.X - a.X) * t,
            a.Y + (b.Y - a.Y) * t,
            a.Z + (b.Z - a.Z) * t,
            1.0f);
    }

    internal static string Hex(Vector4 color)
    {
        int r = Math.Clamp((int)MathF.Round(color.X * 255.0f), 0, 255);
        int g = Math.Clamp((int)MathF.Round(color.Y * 255.0f), 0, 255);
        int b = Math.Clamp((int)MathF.Round(color.Z * 255.0f), 0, 255);
        return string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");
    }
}

/// <summary>
/// NativeAOT-safe Mermaid diagram splitter, parser, layout engine, and SVG generator for Markdown previews and notebooks.
/// Supports <c>flowchart</c>/<c>graph</c> (<c>LR</c>, <c>RL</c>, <c>TD</c>/<c>TB</c>, <c>BT</c>), <c>sequenceDiagram</c>,
/// and <c>stateDiagram</c>/<c>stateDiagram-v2</c>, returning <c>false</c> cleanly on unsupported or malformed input so
/// callers can fall back to a styled fenced code block.
/// </summary>
internal static partial class NotebookMermaid
{
    internal const int MaxSourceChars = 128_000;
    internal const int MaxNodes = 512;
    internal const int MaxEdges = 2048;

    /// <summary>A slice of Markdown, either ordinary prose/markup or the body of a closed fenced mermaid block.</summary>
    public readonly record struct Piece(string Text, bool Mermaid);

    /// <summary>Fast pre-check before scanning lines for fenced mermaid blocks.</summary>
    public static bool MayHave(string markdown) =>
        markdown.Contains("mermaid", StringComparison.OrdinalIgnoreCase)
        && (markdown.Contains("```", StringComparison.Ordinal) || markdown.Contains("~~~", StringComparison.Ordinal));

    /// <summary>
    /// Splits Markdown into alternating prose and closed <c>```mermaid</c> / <c>~~~mermaid</c> fenced blocks.
    /// Outer fences (such as a <c>```mermaid</c> example inside a <c>````markdown</c> fence) and unclosed fences are
    /// preserved verbatim as Markdown text.
    /// </summary>
    public static List<Piece> Split(string markdown)
    {
        var pieces = new List<Piece>();
        if (!MayHave(markdown))
        {
            pieces.Add(new Piece(markdown, false));
            return pieces;
        }

        string normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        var text = new StringBuilder();
        int i = 0;

        void Flush()
        {
            if (text.Length > 0)
            {
                pieces.Add(new Piece(text.ToString(), false));
                text.Clear();
            }
        }

        void Keep(int from, int to)
        {
            for (int k = from; k < to; k++)
            {
                text.Append(lines[k]);
                if (k < lines.Length - 1)
                    text.Append('\n');
            }
        }

        while (i < lines.Length)
        {
            string line = lines[i];
            string trimmed = line.TrimStart(' ');
            int indent = line.Length - trimmed.Length;
            if (indent < 4 && TryOpenFence(trimmed, out char marker, out int length, out string info))
            {
                int close = i + 1;
                while (close < lines.Length && !IsCloseFence(lines[close].Trim(), marker, length))
                    close++;

                if (close < lines.Length && info.Equals("mermaid", StringComparison.OrdinalIgnoreCase))
                {
                    Flush();
                    string body = close > i + 1
                        ? string.Join('\n', lines[(i + 1)..close])
                        : string.Empty;
                    pieces.Add(new Piece(body, true));
                    i = close + 1;
                    continue;
                }

                // Non-mermaid fence or unclosed fence stays verbatim so nested fences are never split.
                int end = close < lines.Length ? close + 1 : lines.Length;
                Keep(i, end);
                i = end;
                continue;
            }

            Keep(i, i + 1);
            i++;
        }

        Flush();
        return pieces;
    }

    /// <summary>Wraps Mermaid source back into a safe fenced Markdown code block for fallback display.</summary>
    public static string ToFencedBlock(string source)
    {
        string fence = source.Contains("```", StringComparison.Ordinal) ? "~~~~" : "```";
        return $"{fence}mermaid\n{source}\n{fence}";
    }

    /// <summary>
    /// Parses a Mermaid diagram source and renders it to a self-contained, theme-styled SVG document.
    /// Returns <c>false</c> with a diagnostic message when the syntax is unsupported or invalid.
    /// </summary>
    public static bool TryRenderSvg(string source, MermaidTheme? theme, out MermaidSvg result, out string? error)
    {
        result = default;
        error = null;
        if (string.IsNullOrWhiteSpace(source))
        {
            error = "Mermaid block is empty.";
            return false;
        }
        if (source.Length > MaxSourceChars)
        {
            error = $"Mermaid block exceeds the {MaxSourceChars} character limit.";
            return false;
        }

        MermaidTheme activeTheme = theme ?? MermaidTheme.Dark;
        List<string> lines = PreprocessLines(source);
        if (lines.Count == 0)
        {
            error = "Mermaid block contains no diagram statements.";
            return false;
        }

        string header = lines[0];
        if (IsFlowchartHeader(header))
            return TryRenderFlowchart(lines, activeTheme, out result, out error);

        if (header.Equals("sequenceDiagram", StringComparison.OrdinalIgnoreCase)
            || header.StartsWith("sequenceDiagram ", StringComparison.OrdinalIgnoreCase))
            return TryRenderSequence(lines, activeTheme, out result, out error);

        if (header.Equals("stateDiagram", StringComparison.OrdinalIgnoreCase)
            || header.Equals("stateDiagram-v2", StringComparison.OrdinalIgnoreCase)
            || header.StartsWith("stateDiagram ", StringComparison.OrdinalIgnoreCase)
            || header.StartsWith("stateDiagram-v2 ", StringComparison.OrdinalIgnoreCase))
            return TryRenderStateDiagram(lines, activeTheme, out result, out error);

        error = $"Unsupported Mermaid diagram type: '{header}'.";
        return false;
    }

    private static bool IsFlowchartHeader(string header)
    {
        string first = FirstWord(header);
        return first.Equals("flowchart", StringComparison.OrdinalIgnoreCase)
            || first.Equals("graph", StringComparison.OrdinalIgnoreCase);
    }

    internal static string FirstWord(string text)
    {
        int i = 0;
        while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != ';')
            i++;
        return text[..i];
    }

    /// <summary>
    /// Strips optional YAML frontmatter (<c>--- ... ---</c>), <c>%%</c> comments, and blank lines while keeping statement order.
    /// </summary>
    internal static List<string> PreprocessLines(string source)
    {
        string normalized = source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] raw = normalized.Split('\n');
        int start = 0;

        // Skip leading blank lines
        while (start < raw.Length && string.IsNullOrWhiteSpace(raw[start]))
            start++;

        // Skip optional YAML frontmatter (--- ... ---)
        if (start < raw.Length && raw[start].Trim() == "---")
        {
            int end = start + 1;
            while (end < raw.Length && raw[end].Trim() != "---")
                end++;
            if (end < raw.Length)
                start = end + 1;
        }

        var lines = new List<string>(raw.Length - start);
        for (int i = start; i < raw.Length; i++)
        {
            string cleaned = StripLineComment(raw[i]).Trim();
            if (cleaned.Length > 0)
                lines.Add(cleaned);
        }
        return lines;
    }

    internal static string StripLineComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"' && (i == 0 || line[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && c == '%' && i + 1 < line.Length && line[i + 1] == '%')
            {
                return line[..i];
            }
        }
        return line;
    }

    internal static string DecodeLabel(string raw)
    {
        string text = raw.Trim();
        if (text.Length >= 2 && ((text[0] == '"' && text[^1] == '"') || (text[0] == '\'' && text[^1] == '\'')))
            text = text[1..^1];

        text = text
            .Replace("\\\"", "\"", StringComparison.Ordinal)
            .Replace("\\n", "\n", StringComparison.Ordinal)
            .Replace("<br/>", "\n", StringComparison.OrdinalIgnoreCase)
            .Replace("<br />", "\n", StringComparison.OrdinalIgnoreCase)
            .Replace("<br>", "\n", StringComparison.OrdinalIgnoreCase)
            .Replace("#quot;", "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("&quot;", "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
            .Replace("&lt;", "<", StringComparison.OrdinalIgnoreCase)
            .Replace("&gt;", ">", StringComparison.OrdinalIgnoreCase);

        return text.Trim();
    }

    /* Proportional sans-serif text measurement and balanced line wrapping (no Skia dependency needed). */

    internal static float MeasureTextWidth(string text, float fontSize, bool bold = false)
    {
        if (string.IsNullOrEmpty(text))
            return 0.0f;

        float em = 0.0f;
        foreach (char c in text)
            em += CharWidthEm(c);

        float weight = bold ? 1.055f : 1.0f;
        // Slight safety factor prevents clipping across Segoe UI / Inter / Helvetica font metric differences.
        return em * fontSize * weight * 1.04f;
    }

    private static float CharWidthEm(char c) => c switch
    {
        ' ' => 0.28f,
        'i' or 'l' or 'I' or '!' or '|' or '.' or ',' or ':' or ';' or '\'' or '`' => 0.28f,
        'j' or 'f' or 't' or 'r' or '(' or ')' or '[' or ']' or '{' or '}' or '/' or '\\' or '-' => 0.36f,
        '1' or '"' => 0.42f,
        'm' or 'w' => 0.84f,
        'M' or 'W' => 0.90f,
        '@' or '%' => 0.88f,
        '&' or 'Q' or 'O' or 'G' or 'D' or 'C' or 'H' or 'N' or 'U' => 0.72f,
        >= 'A' and <= 'Z' => 0.66f,
        >= '0' and <= '9' => 0.56f,
        >= 'a' and <= 'z' => 0.55f,
        > '\u007F' => 0.82f,
        _ => 0.56f
    };

    /// <summary>
    /// Wraps <paramref name="label"/> into visually balanced lines whose measured widths fit inside
    /// <paramref name="maxWidth"/> (breaking on spaces, and softly after <c>/</c> or <c>-</c> for long compound tokens).
    /// </summary>
    internal static List<string> WrapText(string label, float fontSize, float maxWidth, bool bold = false)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(label))
        {
            result.Add(string.Empty);
            return result;
        }

        string[] paragraphs = label.Split('\n');
        foreach (string rawParagraph in paragraphs)
        {
            string paragraph = rawParagraph.Trim();
            if (paragraph.Length == 0)
            {
                result.Add(string.Empty);
                continue;
            }

            if (MeasureTextWidth(paragraph, fontSize, bold) <= maxWidth)
            {
                result.Add(paragraph);
                continue;
            }

            List<string> tokens = TokenizeForWrap(paragraph, fontSize, maxWidth, bold);
            List<string> greedy = GreedyWrap(tokens, fontSize, maxWidth, bold);
            if (greedy.Count <= 1)
            {
                result.AddRange(greedy);
                continue;
            }

            // Re-wrap with a balanced target width when the last line is noticeably shorter than the others,
            // keeping the exact same line count so boxes stay compact and visually symmetrical.
            float totalWidth = MeasureTextWidth(paragraph, fontSize, bold);
            float balancedTarget = MathF.Min(maxWidth, MathF.Max(maxWidth * 0.62f, (totalWidth / greedy.Count) * 1.14f));
            List<string> balanced = GreedyWrap(tokens, fontSize, balancedTarget, bold);
            result.AddRange(balanced.Count <= greedy.Count ? balanced : greedy);
        }

        if (result.Count == 0)
            result.Add(string.Empty);
        return result;
    }

    private static List<string> TokenizeForWrap(string paragraph, float fontSize, float maxWidth, bool bold)
    {
        var tokens = new List<string>();
        string[] words = paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string word in words)
        {
            if (MeasureTextWidth(word, fontSize, bold) <= maxWidth)
            {
                tokens.Add(word);
                continue;
            }

            // Split long compound words (e.g., "SAT/Poly/Capsule" or "Drag-and-Drop") after '/' or '-'.
            int start = 0;
            bool split = false;
            for (int i = 0; i < word.Length; i++)
            {
                if ((word[i] == '/' || word[i] == '-') && i > start && i < word.Length - 1)
                {
                    tokens.Add(word[start..(i + 1)]);
                    start = i + 1;
                    split = true;
                }
            }
            string tail = word[start..];
            if (split && tail.Length > 0)
            {
                AddHardWrappedToken(tokens, tail, fontSize, maxWidth, bold);
            }
            else
            {
                AddHardWrappedToken(tokens, word, fontSize, maxWidth, bold);
            }
        }
        return tokens;
    }

    private static void AddHardWrappedToken(List<string> tokens, string token, float fontSize, float maxWidth, bool bold)
    {
        if (MeasureTextWidth(token, fontSize, bold) <= maxWidth)
        {
            tokens.Add(token);
            return;
        }

        int start = 0;
        while (start < token.Length)
        {
            int end = start + 1;
            while (end < token.Length && MeasureTextWidth(token[start..(end + 1)], fontSize, bold) <= maxWidth)
                end++;
            tokens.Add(token[start..end]);
            start = end;
        }
    }

    private static List<string> GreedyWrap(List<string> tokens, float fontSize, float targetWidth, bool bold)
    {
        var lines = new List<string>();
        var current = new StringBuilder();
        bool lastEndedBreakChar = false;

        foreach (string token in tokens)
        {
            if (current.Length == 0)
            {
                current.Append(token);
                lastEndedBreakChar = token.EndsWith('/') || token.EndsWith('-');
                continue;
            }

            string candidate = lastEndedBreakChar ? current.ToString() + token : current.ToString() + " " + token;
            if (MeasureTextWidth(candidate, fontSize, bold) <= targetWidth)
            {
                if (!lastEndedBreakChar)
                    current.Append(' ');
                current.Append(token);
                lastEndedBreakChar = token.EndsWith('/') || token.EndsWith('-');
            }
            else
            {
                lines.Add(current.ToString());
                current.Clear();
                current.Append(token);
                lastEndedBreakChar = token.EndsWith('/') || token.EndsWith('-');
            }
        }

        if (current.Length > 0)
            lines.Add(current.ToString());
        return lines;
    }

    internal static float MaxLineWidth(IReadOnlyList<string> lines, float fontSize, bool bold = false)
    {
        float widest = 0.0f;
        for (int i = 0; i < lines.Count; i++)
            widest = MathF.Max(widest, MeasureTextWidth(lines[i], fontSize, bold));
        return widest;
    }

    /* Fence helpers */

    private static bool TryOpenFence(string trimmed, out char marker, out int length, out string info)
    {
        marker = '\0';
        length = 0;
        info = string.Empty;
        if (trimmed.Length < 3 || trimmed[0] is not ('`' or '~'))
            return false;

        marker = trimmed[0];
        while (length < trimmed.Length && trimmed[length] == marker)
            length++;
        if (length < 3)
            return false;

        string rest = trimmed[length..].Trim();
        if (marker == '`' && rest.Contains('`'))
            return false;

        int sep = rest.IndexOfAny([' ', '\t', '{']);
        info = sep < 0 ? rest : rest[..sep];
        return true;
    }

    private static bool IsCloseFence(string trimmed, char marker, int openLength)
    {
        if (trimmed.Length < openLength || trimmed[0] != marker)
            return false;
        int count = 0;
        while (count < trimmed.Length && trimmed[count] == marker)
            count++;
        return count >= openLength && count == trimmed.Length;
    }

    /* SVG emission helpers */

    internal static string Fmt(float value) =>
        MathF.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);

    internal static string EscapeXml(string text)
    {
        if (text.AsSpan().IndexOfAny("&<>\"'") < 0)
            return text;

        var sb = new StringBuilder(text.Length + 8);
        foreach (char c in text)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&#39;"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    internal static void AppendSvgHeader(StringBuilder sb, float width, float height, MermaidTheme theme)
    {
        string w = Fmt(width);
        string h = Fmt(height);
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(w)
          .Append("\" height=\"").Append(h)
          .Append("\" viewBox=\"0 0 ").Append(w).Append(' ').Append(h).Append("\">\n");
        sb.Append("<rect x=\"0.5\" y=\"0.5\" width=\"").Append(Fmt(width - 1.0f))
          .Append("\" height=\"").Append(Fmt(height - 1.0f))
          .Append("\" rx=\"8\" ry=\"8\" fill=\"").Append(theme.CanvasFill)
          .Append("\" stroke=\"").Append(theme.CanvasBorder)
          .Append("\" stroke-width=\"1\"/>\n");
    }

    internal static void AppendArrowHead(StringBuilder sb, Vector2 tip, Vector2 fromDirection, float length, float halfWidth, string fill)
    {
        Vector2 dir = fromDirection;
        float mag = dir.Length();
        if (mag < 0.0001f)
            return;
        dir /= mag;
        Vector2 perp = new(-dir.Y, dir.X);
        Vector2 baseCenter = tip - dir * length;
        Vector2 left = baseCenter + perp * halfWidth;
        Vector2 right = baseCenter - perp * halfWidth;

        sb.Append("<polygon points=\"")
          .Append(Fmt(tip.X)).Append(',').Append(Fmt(tip.Y)).Append(' ')
          .Append(Fmt(left.X)).Append(',').Append(Fmt(left.Y)).Append(' ')
          .Append(Fmt(right.X)).Append(',').Append(Fmt(right.Y))
          .Append("\" fill=\"").Append(fill).Append("\"/>\n");
    }

    internal static void AppendCenteredLines(
        StringBuilder sb,
        IReadOnlyList<string> lines,
        float centerX,
        float centerY,
        float fontSize,
        float lineHeight,
        string fill,
        string fontFamily,
        bool bold = false)
    {
        if (lines.Count == 0)
            return;

        float totalHeight = lines.Count * lineHeight;
        // Position each baseline explicitly (ascent offset ~0.72 * fontSize) for reliable Svg.Skia centering.
        float firstBaseline = centerY - totalHeight * 0.5f + (lineHeight - fontSize) * 0.5f + fontSize * 0.78f;

        for (int i = 0; i < lines.Count; i++)
        {
            if (string.IsNullOrEmpty(lines[i]))
                continue;
            float y = firstBaseline + i * lineHeight;
            sb.Append("<text x=\"").Append(Fmt(centerX))
              .Append("\" y=\"").Append(Fmt(y))
              .Append("\" text-anchor=\"middle\" font-family=\"").Append(EscapeXml(fontFamily))
              .Append("\" font-size=\"").Append(Fmt(fontSize)).Append('"');
            if (bold)
                sb.Append(" font-weight=\"600\"");
            sb.Append(" fill=\"").Append(fill).Append("\">")
              .Append(EscapeXml(lines[i]))
              .Append("</text>\n");
        }
    }

    internal static void AppendLeftText(
        StringBuilder sb,
        string text,
        float x,
        float baselineY,
        float fontSize,
        string fill,
        string fontFamily,
        bool bold = false)
    {
        sb.Append("<text x=\"").Append(Fmt(x))
          .Append("\" y=\"").Append(Fmt(baselineY))
          .Append("\" text-anchor=\"start\" font-family=\"").Append(EscapeXml(fontFamily))
          .Append("\" font-size=\"").Append(Fmt(fontSize)).Append('"');
        if (bold)
            sb.Append(" font-weight=\"600\"");
        sb.Append(" fill=\"").Append(fill).Append("\">")
          .Append(EscapeXml(text))
          .Append("</text>\n");
    }
}
