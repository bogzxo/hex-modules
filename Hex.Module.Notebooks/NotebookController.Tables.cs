using System.Numerics;

using Hex.Core.Notebooks;
using Hex.Dawn;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;

namespace Hex.Module.Notebooks;

/// <summary>A table a notebook shows; base <see cref="Table"/> defers <see cref="Table.FitColumns"/> and yields Ctrl+Wheel.</summary>
internal sealed class NotebookTableView : Table
{
    public bool Fitted { get; set; }
}

// Markdown written out with its tables drawn as tables, and a DataFrame's HTML as one too. Text round a table stays a
// label of markdown, each table between is the engine's Table, as tall as its rows up to a few dozen and scrolled past that
internal sealed partial class NotebookController
{
    private static IEnumerable<UIComponent> Descendants(UIComponent of)
    {
        foreach (UIComponent child in of.Children)
        {
            yield return child;
            foreach (UIComponent inside in Descendants(child))
                yield return inside;
        }
    }

    // How many rows a table shows before it scrolls, how tall each is and the size of its text
    private const int TABLE_ROWS = 15;
    private const float TABLE_ROW = 24.0f;
    private const float TABLE_TEXT = 0.13f;

    // Helper method for some markdown as labels and tables, into a panel that's emptied first, or after what it has when
    // append is set (a streamed reply written as its settled paragraphs and then its tail, the second write must not wipe the first)
    public void WriteMarkdown(StackPanel into, string markdown, string language, List<NotebookPicture>? pictures = null, System.Text.Json.Nodes.JsonObject? attachments = null, bool tools = true, bool append = false)
    {
        WriteMarkdownPieces(into, markdown, language, pictures, attachments, append);

        // A table in prose (a markdown cell's) is part of the writing, its CSV strip is for the tables a cell put out, it
        // stays on the table's right click
        if (!tools)
        {
            foreach (UIComponent piece in into.Children)
            {
                if (piece is NotebookTablePanel table)
                    table.Strip.Visible = false;
            }
        }
    }

    private void WriteMarkdownPieces(StackPanel into, string markdown, string language, List<NotebookPicture>? pictures, System.Text.Json.Nodes.JsonObject? attachments, bool append = false)
    {
        markdown = NotebookMarkdown.Normalize(markdown);
        if (!append)
        {
            foreach (UIComponent child in into.Children.ToList())
                into.Remove(child);
        }

        if (attachments is not null && pictures is not null)
        {
            foreach (var piece in NotebookAttachments.Split(markdown))
            {
                if (piece.Name is { } name && attachments[name] is System.Text.Json.Nodes.JsonObject bundle)
                {
                    NotebookPicture? image = null;
                    if (GraphicsRender.Enabled && bundle["image/svg+xml"] is { } svg)
                        image = RenderedPicture(svg, density => GraphicsRender.Svg(NotebookFile.Text(svg), density), pictures, zoomed: true);
                    foreach (string mime in new[] { "image/png", "image/jpeg", "image/gif" })
                        if (image is null && bundle[mime] is { } data)
                            image = OutputPicture(data, NotebookFile.Text(data), null, pictures);
                    if (image is not null) into.Add(image);
                    else into.Add(MarkdownLabel(piece.Text, language));
                }
                else
                {
                    var block = new StackPanel { Direction = UIDirection.Vertical, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Spacing = 4 };
                    WriteMarkdown(block, piece.Text, language, pictures);
                    into.Add(block);
                }
            }
            return;
        }

        if (pictures is not null && NotebookMermaid.MayHave(markdown))
        {
            foreach (NotebookMermaid.Piece piece in NotebookMermaid.Split(markdown))
            {
                if (piece.Mermaid)
                {
                    if (MermaidBlock(piece.Text, language, pictures) is { } diagram)
                        into.Add(diagram);
                    else
                        into.Add(MarkdownLabel(NotebookMermaid.ToFencedBlock(piece.Text), language));
                }
                else if (!string.IsNullOrWhiteSpace(piece.Text))
                {
                    WriteTableAndMathMarkdown(into, piece.Text, language, pictures);
                }
            }
            return;
        }

        WriteTableAndMathMarkdown(into, markdown, language, pictures);
    }

    private void WriteTableAndMathMarkdown(StackPanel into, string markdown, string language, List<NotebookPicture>? pictures)
    {
        if (!markdown.Contains('|'))
        {
            WriteMathMarkdown(into, markdown, language, pictures);
            return;
        }

        List<(string? Text, NotebookTable? Table)> pieces = NotebookTables.Split(markdown);
        if (pieces.Count == 1 && pieces[0].Table is null)
        {
            WriteMathMarkdown(into, pieces[0].Text ?? markdown, language, pictures);
            return;
        }

        foreach (var (text, table) in pieces)
        {
            if (table is not null)
                into.Add(table.MarkdownHeader is not null ? MarkdownTable(table, language, pictures) : TableView(table));
            else if (!string.IsNullOrWhiteSpace(text))
                WriteMathMarkdown(into, text, language, pictures);
        }
    }

    private void WriteMathMarkdown(StackPanel into, string markdown, string language, List<NotebookPicture>? pictures)
    {
        if (!GraphicsRender.Enabled || pictures is null)
        {
            into.Add(MarkdownLabel(markdown, language));
            return;
        }
        var pieces = NotebookMath.Split(markdown);
        if (!pieces.Any(piece => piece.Math))
        {
            into.Add(MarkdownLabel(markdown, language));
            return;
        }
        // Paragraph boundaries keep headings, lists, and fenced code on the existing Markdown path.
        var paragraph = new List<NotebookMath.Piece>();
        void Flush()
        {
            if (paragraph.Count == 0) return;
            string original = string.Concat(paragraph.Select(piece => piece.Math ? "$" + piece.Text + "$" : piece.Text));
            if (paragraph.Any(piece => piece.Math))
            {
                // A list item with math in it is drawn as a picture of prose, its marker a bullet as the label's are
                string trimmed = original.TrimStart();
                string prose = trimmed.Length > 2 && trimmed[0] is '-' or '*' or '+' && trimmed[1] == ' ' ? "• " + trimmed[2..] : original;
                if (ProseMathPicture(prose, pictures) is { } rendered)
                    into.Add(rendered);
                else
                    into.Add(MarkdownLabel(original, language));
            }
            else if (!string.IsNullOrWhiteSpace(original))
                into.Add(MarkdownLabel(original, language));
            paragraph.Clear();
        }
        foreach (var piece in pieces)
        {
            if (piece.Display)
            {
                Flush();
                var key = DisplayMathKey(piece.Text);
                if (RenderedPicture(key, density => GraphicsRender.Math(piece.Text, density, transparent: true), pictures, zoomed: true, mathInk: true) is { } rendered)
                    into.Add(rendered);
                else
                    into.Add(MarkdownLabel("$$" + piece.Text + "$$", language));
            }
            else if (!piece.Math)
            {
                var paragraphs = FencedParagraphs(piece.Text);
                for (int i = 0; i < paragraphs.Count; i++)
                {
                    // A block of code is a paragraph of its own, never glued to the math before or after it
                    if (i > 0 || paragraphs[i].Code) Flush();
                    paragraph.Add(new NotebookMath.Piece(paragraphs[i].Text));
                    if (paragraphs[i].Code) Flush();
                }
            }
            else paragraph.Add(piece);
        }
        Flush();
    }

    // Prose cut into paragraphs where MarkdownParagraphs cuts it, a fenced block of code (``` or ~~~) kept whole as a
    // paragraph of its own. A line starting with # inside a fence is code, cut there it was written out as a heading
    internal static List<(string Text, bool Code)> FencedParagraphs(string text)
    {
        var result = new List<(string Text, bool Code)>();
        var prose = new List<string>();
        void Prose()
        {
            if (prose.Count == 0) return;
            foreach (string part in MarkdownParagraphs().Split(string.Join('\n', prose)))
                result.Add((part, false));
            prose.Clear();
        }
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int length = Fence(lines[i], out char marker);
            if (length < 3)
            {
                prose.Add(lines[i]);
                continue;
            }
            // The fence, its code and the fence that closes it (or the end of the text) as one paragraph
            Prose();
            int end = i + 1;
            while (end < lines.Length && !(Fence(lines[end], out char closing) >= length && closing == marker && lines[end].Trim().Trim(marker).Length == 0))
                end++;
            end = Math.Min(end, lines.Length - 1);
            result.Add((string.Join('\n', lines[i..(end + 1)]), true));
            i = end;
        }
        Prose();
        return result;

        // How long the run of ` or ~ a line starts with is, after no more than three spaces, 0 for a line that isn't a fence
        static int Fence(string line, out char marker)
        {
            string trimmed = line.TrimStart(' ');
            marker = trimmed.Length > 0 ? trimmed[0] : '\0';
            if (line.Length - trimmed.Length > 3 || marker is not ('`' or '~')) return 0;
            int run = 0;
            while (run < trimmed.Length && trimmed[run] == marker) run++;
            return run;
        }
    }

    // Where prose with math in it is cut into paragraphs, each written on its own: a blank line, a list item, and a heading,
    // the line before it and the line after it. A heading with its text on the next line, the usual way, was glued to that
    // text and written out as "# Heading text"
    [System.Text.RegularExpressions.GeneratedRegex(@"\n\n|\n(?=[ \t]*(?:[-*+] |\d+\. ))|\n(?=#{1,6} )|(?<=(?:^|\n)#{1,6} [^\n]*)\n")]
    private static partial System.Text.RegularExpressions.Regex MarkdownParagraphs();

    private static Label MarkdownLabel(string markdown, string language) => new()
    {
        Text = markdown,
        Markdown = true,
        Wrap = true,
        Align = Origin.TopLeft,
        Anchor = Origin.TopLeft,
        Pivot = Origin.TopLeft,
        TextScale = 0.16f,
        CodeLanguage = language,
        Document = true,
        CodeFont = MarkdownCodeFont
    };

    // The font code in markdown is written in, Hack the way the editor has it, so a block of code keeps its columns
    private static UIFont? MarkdownCodeFont => markdownCodeFont ??= UIFont.Shared(
        Path.Combine(Hex.Core.HexHost.ProgramFolder, "Assets", "fonts", HexCodeEditing.HACK), HexCodeEditing.HACK + ".ttf", HexCodeEditing.CODE_FONT_EM);
    private static UIFont? markdownCodeFont;

    // Helper method for a table drawn, as tall as its rows and its header up to TABLE_ROWS of them
    private NotebookTablePanel TableView(NotebookTable table)
    {
        int shown = Math.Min(table.Rows.Count, TABLE_ROWS);
        var view = new NotebookTableView
        {
            Columns = [.. table.Header.Select((title, i) => new UITableColumn(title) { Align = table.Align[i] switch { 'r' => 1.0f, 'c' => 0.5f, _ => 0.0f } })],
            Rows = [.. table.Rows.Select(row => row.Select(text => new UITableCell(text)).ToArray())],
            RowHeight = TABLE_ROW,
            TextScale = TABLE_TEXT,
            FreezeFirst = table.Header.Count > 2,
            Anchor = Origin.TopLeft,
            Pivot = Origin.TopLeft,
            Size = new Vector2(600.0f, (shown + 1) * TABLE_ROW + 10.0f)
        };
        view.Refresh();
        return TableWithTools(view);
    }

    private NotebookTablePanel MarkdownTable(NotebookTable table, string language, List<NotebookPicture>? pictures)
    {
        var grid = new NotebookMarkdownTable();
        var rows = new List<List<string>> { table.MarkdownHeader! };
        rows.AddRange(table.MarkdownRows!);
        grid.Weights = Enumerable.Range(0, table.Header.Count).Select(column =>
            Math.Clamp(MathF.Sqrt(rows.Max(row => row[column].Length) + 1), 1.5f, 14)).ToArray();
        grid.NaturalWidths = Enumerable.Range(0, table.Header.Count).Select(column =>
        {
            int maxChars = table.Header[column].Length;
            for (int r = 0; r < table.Rows.Count; r++)
            {
                if (column < table.Rows[r].Count)
                    maxChars = Math.Max(maxChars, table.Rows[r][column].Length);
            }
            return Math.Clamp(maxChars * 9.5f + 28.0f, 80.0f, 360.0f);
        }).ToArray();
        for (int r = 0; r < rows.Count; r++)
        {
            var row = grid.Add(new StackPanel { Direction = UIDirection.Horizontal, Stretch = true, Spacing = 1, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft });
            var cells = new StackPanel[table.Header.Count];
            for (int c = 0; c < cells.Length; c++)
            {
                cells[c] = row.Add(new StackPanel
                {
                    Direction = UIDirection.Vertical, Spacing = 2, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft,
                    Padding = new UIEdges(6), Color = compositor.Skin?.FieldColor ?? Vector4.Zero
                });
                string source = rows[r][c];
                WriteMathMarkdown(cells[c], r == 0 ? "**" + source + "**" : source, language, pictures);
                foreach (var label in Descendants(cells[c]).OfType<Label>())
                    label.Align = table.Align[c] switch { 'r' => Origin.TopRight, 'c' => Origin.Top, _ => Origin.TopLeft };
            }
            grid.Cells.Add(cells);
        }
        // The native table retains the plain export model; Markdown rows themselves remain document components.
        var export = new NotebookTableView
        {
            Columns = [.. table.Header.Select(title => new UITableColumn(title))],
            Rows = [.. table.Rows.Select(row => row.Select(text => new UITableCell(text)).ToArray())]
        };
        export.Refresh();
        return TableWithTools(export, grid);
    }

    internal static void FitNotebookMarkdownCell(StackPanel cell, float width, float zoom)
    {
        FitWrittenInternal(cell, width, zoom, keepWidth: true);
        // The cell's padding was already removed by its grid; document margins must not take it away again.
        foreach (var label in cell.Children.OfType<Label>())
            label.Size = label.Size with { X = width };
    }

    // Helper method for a DataFrame (or any HTML with a table in it) as a table with what pandas said under it, its
    // shape, null when there's no table to read out of it
    private StackPanel? OutputHtmlTable(string html)
    {
        if (NotebookTables.FromHtml(html, out string? caption) is not { } table)
            return null;

        var panel = new StackPanel { Direction = UIDirection.Vertical, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Spacing = 2.0f };
        panel.Add(TableView(table));
        if (caption is not null)
            panel.Add(new Label { Text = caption, Dim = true, Align = Origin.TopLeft, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, TextScale = 0.125f });
        return panel;
    }

    // Helper method for markdown and tables as wide as there's room for, a table no wider than its columns
    public void FitWritten(StackPanel written, float width, float zoom = 1, bool keepWidth = false)
        => FitWrittenInternal(written, width, zoom, keepWidth);

    private static void FitWrittenInternal(StackPanel written, float width, float zoom = 1, bool keepWidth = false)
    {
        if (!keepWidth) written.Size = written.Size with { X = width };
        for (int index = 0; index < written.Children.Count; index++)
        {
            UIComponent piece = written.Children[index];
            switch (piece)
            {
                case NotebookMarkdownTable markdown:
                    markdown.Fit(width, zoom);
                    break;
                case NotebookTablePanel tools:
                    bool compact = width < 232;
                    tools.CopyCsv.Label = compact ? string.Empty : tools.CopyLabel;
                    tools.ExportCsv.Label = compact ? string.Empty : tools.ExportLabel;
                    tools.CopyCsv.Size = tools.CopyCsv.Size with { X = compact ? 28 : 104 };
                    tools.ExportCsv.Size = tools.ExportCsv.Size with { X = compact ? 28 : 116 };
                    FitWrittenInternal(tools, width, zoom);
                    break;
                case NotebookPicture picture:
                    picture.Reflow?.Invoke(width, zoom);
                    if (picture.FullWidth)
                        picture.Size = picture.Natural * (width / picture.Natural.X);
                    else
                        picture.Size = picture.Natural * MathF.Min(picture.Reflow is null ? zoom : 1, width / MathF.Max(1, picture.Natural.X));
                    picture.KeepDense?.Invoke();
                    break;
                case NotebookTableView table:
                    if (table.TextScale != TABLE_TEXT * zoom)
                    {
                        table.TextScale = TABLE_TEXT * zoom;
                        table.RowHeight = TABLE_ROW * zoom;
                        table.Size = table.Size with { Y = (Math.Min(table.Rows.Count, TABLE_ROWS) + 1) * TABLE_ROW * zoom + 10 };
                        table.Fitted = false;
                    }
                    if (!table.Fitted)
                    {
                        table.FitColumns(48.0f * zoom, 280.0f * zoom);
                        table.Fitted = true;
                    }

                    // Avoid boxing the column enumerator in the native AOT build's idle layout path.
                    float columns = 12.0f;
                    for (int column = 0; column < table.Columns.Count; column++)
                        columns += table.Columns[column].Width;
                    table.Size = table.Size with { X = MathF.Min(width, columns) };
                    table.FreezeFirst = table.Columns.Count > 2 && width > table.Columns[0].Width + 80;
                    break;
                case Label label:
                    label.TextScale = (label.Dim ? 0.125f : 0.16f) * zoom;
                    label.Size = label.Size with { X = width - 8.0f };
                    break;
                case StackPanel inner:
                    FitWrittenInternal(inner, width, zoom);
                    break;
            }
        }
    }
}
