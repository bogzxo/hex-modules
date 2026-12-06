using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

using Hex.Core.Notebooks;
using Hex.Dawn;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Scripting;

namespace Hex.Module.Notebooks;

/// <summary>A highlighter that colours nothing, for what a cell printed, its colours are its own (its ANSI escapes).</summary>
internal sealed class PlainHighlighter : ICodeHighlighter
{
    public static readonly PlainHighlighter Instance = new();

    public string Name => "output";

    public List<SyntaxSpan>[] Read(string code, int lineCount, CodeLineStart[]? starts = null, List<HidlSwatch>? swatches = null, List<HidlArt>? art = null)
    {
        var lines = new List<SyntaxSpan>[lineCount];
        for (int i = 0; i < lineCount; i++)
            lines[i] = [];
        return lines;
    }

    public List<SyntaxSpan> ReadLine(string line, in CodeLineStart start) => [];
}

// What running a code cell came to, under it. Text (what it printed, a result's text, an error's traceback) in an editor
// of the code's font that can be selected and copied, in the colours its ANSI escapes say drawn in the terminal's own
// sixteen, as tall as it is up to a screenful and scrolled past that. A picture (PNG, JPEG) drawn as it came, markdown
// written out, a DataFrame's table a table. Of the forms a result comes in the one Hex shows best is shown, other HTML
// and widgets fall back to the rest
internal sealed partial class NotebookController
{
    // How many rows of text an output shows before it scrolls, and the most of its text that's put in an editor at all
    private const int OUTPUT_ROWS = 30;
    private const int OUTPUT_MOST = 200_000;
    private const int OUTPUT_WHOLE_ROWS = 100_000;

    /// <summary>A number that's the same while a cell's outputs and prompt state haven't changed.</summary>
    private static int OutputsSignature(NotebookCell cell, NotebookInput? asking) =>
        HashCode.Combine(cell.OutputsRevision, asking?.Cell == cell ? RuntimeHelpers.GetHashCode(asking) : 0);

    // Helper method for a cell's outputs drawn again, as they are now
    private void DrawOutputs(HexNotebook notebook, NotebookCellView view)
    {
        notebookFitStamp++;
        view.OutputsDrawn = OutputsSignature(view.Cell, notebook.Run.Input);
        List<NotebookPicture> was = cellPictures.TryGetValue(view, out var kept) ? kept : [];
        var now = new List<NotebookPicture>();

        NotebookInput? asked = notebook.Run.Input is { } current && current.Cell == view.Cell ? current : null;
        TextBox? keptBox = asked is not null && ReferenceEquals(view.InputShown, asked) && view.InputBox is { } existing && ReferenceEquals(existing.Parent, view.Outputs)
            ? existing : null;
        bool keptFocused = keptBox?.IsFocused ?? false;

        foreach (UIComponent child in view.Outputs.Children.ToList())
        {
            if (!ReferenceEquals(child, keptBox))
                view.Outputs.Remove(child);
        }

        foreach (JsonObject output in view.Cell.Outputs)
        {
            // An error says what it was first, in a line of its own with the way to the line it failed on
            if (output["output_type"]?.GetValue<string>() == "error")
                view.Outputs.Add(ErrorHeader(notebook, view, output));

            if (DrawOutput(notebook, output, now) is not { } drawn)
                continue;
            view.Outputs.Add(drawn);

            // Text longer than an output shows says so under it, with all of it a press away
            if (drawn is CodeEditor text && OutputFooter(view, output, text) is { } footer)
                view.Outputs.Add(footer);
        }

        // The code asking for something typed (input()), a box under what it printed with its prompt, Enter sends it
        if (asked is not null)
        {
            if (keptBox is not null)
            {
                if (view.Outputs.Children.Count > 1)
                    view.Outputs.MoveChild(keptBox, view.Outputs.Children.Count - 1);
                if (keptFocused && !keptBox.IsFocused)
                    keptBox.Focus();
            }
            else
            {
                var box = view.Outputs.Add(new TextBox
                {
                    Placeholder = asked.Prompt.Length > 0 ? asked.Prompt.Trim() : Said("notebook.input_placeholder"),
                    Tooltip = Said("notebook.input_placeholder"),
                    MaxLength = 4096,
                    Secret = asked.Password,
                    Anchor = Origin.TopLeft,
                    Pivot = Origin.TopLeft,
                    Size = new Vector2(360.0f, 28.0f)
                });
                box.OnSubmitted = typed => AnswerInput(notebook, typed);
                box.Focus();
                view.InputShown = asked;
                view.InputBox = box;
            }
        }
        else
        {
            view.InputShown = null;
            view.InputBox = null;
        }

        // What it showed before let go of once it's the new list that's kept. Looked for in the old one, nothing was ever freed
        cellPictures[view] = now;
        ReleaseNotebookPictures(was);
        view.Outputs.Visible = view.Outputs.Children.Count > 0;
    }

    // Helper method for one output, null for one with nothing Hex can show
    private UIComponent? DrawOutput(HexNotebook notebook, JsonObject output, List<NotebookPicture> pictures)
    {
        string type = output["output_type"]?.GetValue<string>() ?? string.Empty;
        switch (type)
        {
            case "stream":
                return OutputText(NotebookFile.Text(output["text"]), output["name"]?.GetValue<string>() == "stderr", output, tail: true);

            case "error":
            {
                string traceback = output["traceback"] is JsonArray lines ? string.Join('\n', lines.Select(line => line?.GetValue<string>() ?? string.Empty)) : string.Empty;
                if (traceback.Length == 0)
                    traceback = $"{output["ename"]?.GetValue<string>()}: {output["evalue"]?.GetValue<string>()}";
                return OutputText(traceback, error: true, output);
            }

            case "execute_result":
            case "display_data":
                if (output["data"] is not JsonObject data)
                    return null;
                return OutputData(notebook, data, output["metadata"] as JsonObject, pictures);
        }

        return null;
    }

    // Helper method for the best of the forms a result came in, a picture, a table, markdown, then text
    private UIComponent? OutputData(HexNotebook notebook, JsonObject data, JsonObject? metadata, List<NotebookPicture> pictures)
    {
        if (data["image/svg+xml"] is { } svg && RenderedPicture(svg, density => GraphicsRender.Svg(NotebookFile.Text(svg), density), pictures, zoomed: true, NotebookFile.Text(data["text/plain"])) is { } vector)
        {
            OfferSaveImage(vector, "image/svg+xml", svg);
            return vector;
        }

        foreach (string mime in (string[])["image/png", "image/jpeg", "image/gif", "image/bmp"])
        {
            if (data[mime] is JsonValue value && value.TryGetValue(out string? encoded) && OutputPicture(data[mime]!, encoded, metadata?[mime] as JsonObject, pictures) is { } picture)
            {
                OfferSaveImage(picture, mime, data[mime]!);
                return picture;
            }
        }

        // A DataFrame's HTML is drawn as a table rather than its text/plain's columns of spaces
        if (data["text/html"] is { } html && OutputHtmlTable(NotebookFile.Text(html)) is { } table)
            return table;

        if (data["text/latex"] is { } formula && RenderedPicture(formula, density => GraphicsRender.Math(NotebookFile.Text(formula), density, transparent: true), pictures, zoomed: true, NotebookFile.Text(data["text/plain"]), mathInk: true) is { } math)
            return math;

        if (data["text/markdown"] is { } markdown)
            return OutputMarkdown(notebook, NotebookFile.Text(markdown), pictures);

        // Other HTML and JSON only when the text is no more than the object's name, IPython's HTML and JSON and a
        // class with only a _repr_html_ said "<IPython.core.display.HTML object>" and nothing else
        string? plain = data["text/plain"] is { } said ? NotebookFile.Text(said) : null;
        if (plain is null || NotebookHtml.IsBareRepr(plain))
        {
            if (data["text/html"] is { } other)
                return OutputMarkdown(notebook, NotebookHtml.ToMarkdown(NotebookFile.Text(other)), pictures);
            if (data["application/json"] is { } json)
                return OutputText(json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), error: false);
        }

        if (plain is not null)
            return OutputText(plain, error: false);

        if (data["text/latex"] is { } latex)
            return OutputText(NotebookFile.Text(latex), error: false);

        if (data["image/svg+xml"] is { } unsupportedSvg)
            return OutputText("SVG could not be rendered.\n" + NotebookFile.Text(unsupportedSvg), error: true);

        if (data.Count > 0)
            return OutputText("No static renderer for: " + string.Join(", ", data.Select(entry => entry.Key)), error: false);

        return null;
    }

    // Helper method for markdown written out, its tables drawn as tables
    private StackPanel OutputMarkdown(HexNotebook notebook, string markdown, List<NotebookPicture> pictures)
    {
        var written = new StackPanel { Direction = UIDirection.Vertical, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Spacing = 4.0f };
        WriteMarkdown(written, markdown, notebook.Model.Language, pictures);
        return written;
    }

    internal static string TruncateOutputText(string text, bool tail, int limit = OUTPUT_MOST)
    {
        if (text.Length <= limit)
            return text;

        if (!tail)
        {
            int end = limit;
            if (end > 0 && char.IsHighSurrogate(text[end - 1]))
                end--;
            return text[..end];
        }

        int start = text.Length - limit;
        start = SkipPartialAnsiEscape(text, start);
        while (start < text.Length && char.IsLowSurrogate(text[start]))
            start++;
        return text[start..];
    }

    private static int SkipPartialAnsiEscape(string text, int start)
    {
        int scanFrom = Math.Max(0, start - 64);
        for (int i = start - 1; i >= scanFrom; i--)
        {
            char c = text[i];
            if (c == '\n')
                break;
            if (c != '\x1b')
                continue;

            if (i + 1 < text.Length && text[i + 1] == '[')
            {
                int p = i + 2;
                while (p < text.Length && text[p] is >= '0' and <= '9' or ';' or '?')
                    p++;
                if (p < text.Length && p >= start && text[p] is >= '@' and <= '~')
                    return p + 1;
                if (p >= text.Length)
                    return text.Length;
            }
            else if (i == start - 1)
            {
                return start + 1 <= text.Length ? start + 1 : start;
            }
            break;
        }
        return start;
    }

    // Helper method for text in the code's font, its ANSI colours drawn in the terminal's
    private CodeEditor OutputText(string text, bool error, JsonObject? output = null, bool tail = false)
    {
        string? fullAnsi = text.Length > OUTPUT_MOST ? text : null;
        if (fullAnsi is not null)
            text = TruncateOutputText(text, tail);
        if (text.EndsWith('\n'))
            text = text[..^1];

        var (plain, colours) = AnsiText.Read(text);
        bool whole = output is not null && wholeOutputs.TryGetValue(output, out _);
        var editor = new NotebookTextOutput(plain)
        {
            Error = error,
            FullAnsiText = fullAnsi,
            ReadOnly = true,
            LineNumbers = false,
            Minimap = false,
            StickyScroll = false,
            CheckSyntax = false,
            FitRows = whole ? OUTPUT_WHOLE_ROWS : OUTPUT_ROWS,
            IndentGuides = false,
            WordWrap = true,
            LightOccurrences = false,
            Anchor = Origin.TopLeft,
            Pivot = Origin.TopLeft,
            TextScale = CODE_TEXT * settings.CodeZoom,
            Font = host.CodeFont,
            Padding = new UIEdges(6.0f, 2.0f, 6.0f, 2.0f),
            Highlighter = PlainHighlighter.Instance,
            Color = error && compositor.Skin is { } skin ? skin.ErrorColor with { W = 0.08f } : Vector4.Zero
        };
        if (compositor.Skin is { } palette)
            editor.AnsiColours = TerminalPalette.FromPalette(palette.Palette).Ansi;
        editor.SemanticSpans = colours;

        // A log longer than the output shows is shown at its end, the newest of it, the way a terminal is
        if (tail && !whole && editor.Document.LineCount > OUTPUT_ROWS)
            editor.GoTo(editor.Document.LineCount - 1);
        return editor;
    }

    // The outputs shown whole rather than OUTPUT_ROWS of them, by the output, for as long as it's the same output
    private readonly ConditionalWeakTable<JsonObject, object> wholeOutputs = new();

    // Helper method for the line under text longer than an output shows, how much of it there is, all of it or less of it,
    // and a copy of all of it. Null for text that fits
    private NotebookOutputStrip? OutputFooter(NotebookCellView view, JsonObject output, CodeEditor text)
    {
        int lines = text.Document.LineCount;
        if (lines <= OUTPUT_ROWS)
            return null;

        bool whole = wholeOutputs.TryGetValue(output, out _);
        string count = lines.ToString(System.Globalization.CultureInfo.CurrentCulture);
        var strip = new NotebookOutputStrip
        {
            Said = new Label
            {
                Text = whole ? Said("notebook.lines_all", ("count", count))
                    : Said(output["output_type"]?.GetValue<string>() == "stream" ? "notebook.lines_some" : "notebook.lines_first",("shown", OUTPUT_ROWS.ToString(System.Globalization.CultureInfo.CurrentCulture)), ("count", count)),
                Dim = true, TextScale = 0.12f, Align = Origin.Left, Anchor = Origin.Left
            }
        };
        strip.Add(strip.Said);
        var more = strip.Add(new Button
        {
            Icon = whole ? "fold" : "unfold", Label = Said(whole ? "notebook.show_less" : "notebook.show_all"), LabelScale = 0.12f,
            Size = new Vector2(0.0f, 22.0f)
        });
        more.OnPressed = () =>
        {
            if (!wholeOutputs.Remove(output))
                wholeOutputs.Add(output, output);
            view.Cell.OutputsRevision++;
            view.OutputsDrawn = -1;
        };
        var copy = strip.Add(new Button { Icon = "copy", Label = Said("notebook.copy_text"), LabelScale = 0.12f, Size = new Vector2(0.0f, 22.0f) });
        copy.OnPressed = () =>
        {
            string full = text is NotebookTextOutput { FullAnsiText: { } raw } ? AnsiText.Read(raw).Text : text.Text;
            if (text is NotebookTextOutput { FullAnsiText: not null } && full.EndsWith('\n'))
                full = full[..^1];
            UIClipboard.Copy(full);
            Say(Said("notebook.output_copied"));
        };
        return strip;
    }

    // Helper method for the line over an error's traceback, the kind of error and what it said in the error colour, and the
    // line of the cell it failed on a press away when the traceback says which
    private NotebookOutputStrip ErrorHeader(HexNotebook notebook, NotebookCellView view, JsonObject output)
    {
        string name = output["ename"]?.GetValue<string>() ?? string.Empty;
        string value = output["evalue"]?.GetValue<string>() ?? string.Empty;
        var strip = new NotebookOutputStrip
        {
            Error = true,
            // Match OutputText's left text inset (Padding.Left 6 + CodeEditor TEXT_PAD 4) so error header aligns with traceback lines
            Padding = new UIEdges(10.0f, 0.0f, 6.0f, 0.0f),
            Said = new Label
            {
                Text = UIRichText.Literal(value.Length > 0 ? $"{name}: {value}" : name),
                Bold = true, Wrap = true, TextScale = 0.15f, Align = Origin.TopLeft, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft,
                Color = compositor.Skin?.ErrorColor
            }
        };
        strip.Add(strip.Said);

        string traceback = output["traceback"] is JsonArray lines ? string.Join('\n', lines.Select(line => line?.GetValue<string>() ?? string.Empty)) : string.Empty;
        if (FailingLine(AnsiText.Read(traceback).Item1, view.Cell.ExecutionCount) is int line)
        {
            var go = strip.Add(new Button
            {
                Icon = "go-to-file", Label = Said("notebook.go_to_line", ("line", line.ToString(System.Globalization.CultureInfo.CurrentCulture))),
                LabelScale = 0.12f, Size = new Vector2(0.0f, 22.0f), Anchor = Origin.TopLeft, Pivot = Origin.TopLeft
            });
            go.OnPressed = () =>
            {
                int index = cellViews.IndexOf(view);
                if (index < 0)
                    return;
                HideSource(notebook, view.Cell, hide: false);
                EditCell(notebook, index);
                view.Editor.GoTo(Math.Max(0, line - 1));
            };
        }

        return strip;
    }

    /// <summary>
    /// The line of the cell an error happened on, out of IPython's traceback: the last "Cell In[n], line k" of this cell's
    /// run (the deepest frame that's in the cell), else the first "----> k" of an older IPython. Null when it doesn't say.
    /// </summary>
    internal static int? FailingLine(string traceback, int? count)
    {
        int? found = null;
        foreach (System.Text.RegularExpressions.Match match in CellLine().Matches(traceback))
        {
            if (count is null || match.Groups[1].Value == count.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                found = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        }

        if (found is null && ArrowLine().Match(traceback) is { Success: true } arrow)
            found = int.Parse(arrow.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return found is > 0 ? found : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"Cell In\s*\[(\d+)\],\s*line (\d+)")]
    private static partial System.Text.RegularExpressions.Regex CellLine();

    [System.Text.RegularExpressions.GeneratedRegex(@"^-+>\s*(\d+)", System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex ArrowLine();

    // Helper method for the outputs as wide as the cell, a picture no wider than it came or than there's room for
    private void FitOutputs(NotebookCellView view, float width, float zoom = 1)
    {
        for (int index = 0; index < view.Outputs.Children.Count; index++)
        {
            UIComponent output = view.Outputs.Children[index];
            switch (output)
            {
                case NotebookPicture picture:
                    picture.Reflow?.Invoke(width, zoom);
                    picture.KeepDense?.Invoke();
                    float scale = MathF.Min(picture.Reflow is null ? zoom : 1, width / MathF.Max(1.0f, picture.Natural.X));
                    picture.Size = picture.Natural * scale;
                    break;
                case Label label:
                    label.Size = label.Size with { X = width - 8.0f };
                    break;
                case NotebookOutputStrip strip:
                    strip.Fit(width, zoom);
                    break;
                case StackPanel written:
                    FitWrittenInternal(written, width, zoom);
                    break;
                case CodeEditor editor:
                    editor.TextScale = CODE_TEXT * zoom;
                    editor.Size = editor.Size with { X = width };
                    break;
                default:
                    output.Size = output.Size with { X = width };
                    break;
            }
        }
    }
}

/// <summary>
/// A line with an output, the error over a traceback or the count of lines under a long one: what it says, then its
/// buttons, the words as wide as the buttons leave.
/// </summary>
internal sealed class NotebookOutputStrip : StackPanel, INotebookOutputStrip
{
    public required Label Said { get; init; }

    /// <summary>Whether it says an error, its words in the skin's error colour.</summary>
    public bool Error { get; init; }

    public NotebookOutputStrip()
    {
        Direction = UIDirection.Horizontal;
        Anchor = Origin.TopLeft;
        Pivot = Origin.TopLeft;
        Spacing = 6.0f;
    }

    public void Fit(float width, float zoom)
    {
        float buttons = 0.0f;
        foreach (UIComponent child in Children)
        {
            if (child == Said || !child.Visible)
                continue;

            // A button sized to its words and icon, it says how wide it is only once it has been
            if (child is Button { Size.X: <= 0.0f } button)
                button.Size = button.Size with { X = 34.0f + button.Label.Length * button.LabelScale * 62.0f };
            buttons += child.Size.X + Spacing;
        }

        Said.Size = Said.Size with { X = MathF.Max(80.0f, width - Padding.Total.X - buttons - 4.0f) };
        Size = Size with { X = width };
    }
}

/// <summary>Text an output put out, in an editor that can be selected and copied, an error's traceback tinted the error colour.</summary>
internal sealed class NotebookTextOutput(string text) : CodeEditor(text)
{
    public bool Error { get; init; }
    public string? FullAnsiText { get; init; }
}
