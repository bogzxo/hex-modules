using System.Numerics;
using System.Text.Json.Nodes;

using Hex.Shell;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// Pictures an agent draws in its chat as SVG, a fenced ```svg block or an <svg> on lines of its own in what it says, or a
// file hex_show_graphic was given. The shared renderer draws sanitised SVG at the screen's density and redraws when
// that density changes. The chat keeps textures while their rows are nearby. A click opens the picture full screen.
// If drawing fails or Graphics is off, the row shows the source and the reason.
internal sealed partial class AgenticController
{
    private const float SVG_RENDER_SECONDS = 2.0f;

    // The most sources kept a key for, past that the keys start again (a texture is only found again by its key)
    private const int SVG_KEYS_KEPT = 64;

    // The chat's SVG pictures that are drawn or on their way, so their textures aren't freed while a row shows them
    private readonly List<NotebookPicture> chatSvgPictures = [];

    // A key a source, so the same picture made again (a row made again while streaming, or for a new width) is found
    // among the textures rendered and not drawn again
    private readonly Dictionary<string, JsonNode> chatSvgKeys = new(StringComparer.Ordinal);

    /// <summary>
    /// An agent's Markdown written after what <paramref name="written"/> has, its SVG blocks as pictures between the words.
    /// What thinks is never drawn, it stays words.
    /// </summary>
    private void WriteAgentMarkdown(StackPanel written, string text, bool thinking)
    {
        if (thinking || !HexAgentSvg.MayHave(text))
        {
            WriteMarkdown(written, WithPlaces(text), string.Empty, append: true);
            return;
        }

        foreach (HexAgentSvg.Piece piece in HexAgentSvg.Split(text))
        {
            if (piece.Svg)
                written.Add(SvgBlock(piece.Text, null, written));
            else if (!string.IsNullOrWhiteSpace(piece.Text))
                WriteMarkdown(written, WithPlaces(piece.Text), string.Empty, append: true);
        }
    }

    /// <summary>
    /// A picture of an agent's SVG with its source under it, hidden until asked for, and on its right click Show source,
    /// Copy SVG and Save as. <paramref name="written"/> is what it's in, fitted again once its pixels come.
    /// </summary>
    private UIComponent SvgBlock(string source, string? alt, StackPanel written)
    {
        var block = new StackPanel { Fill = UIFill.Horizontal, Spacing = 4, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft };
        var note = block.Add(new Label { Text = string.Empty, TextScale = 0.125f, Dim = true, Wrap = true, Fill = UIFill.Horizontal, Align = Origin.TopLeft, Visible = false });
        var code = block.Add(new StackPanel { Fill = UIFill.Horizontal, Spacing = 4, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Visible = false });
        string fence = source.Contains("```", StringComparison.Ordinal) ? "~~~~" : "```";
        WriteMarkdown(code, $"{fence}svg\n{source}\n{fence}", string.Empty);

        if (!GraphicsRender.Enabled)
        {
            note.Text = Said("agents_panel.svg_graphics_off");
            note.Visible = true;
            code.Visible = true;
            block.Insert(1, new Button
            {
                Label = Said("agents_panel.svg_open_modules"), Style = "button_flat", Icon = "settings",
                Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Size = new Vector2(130, 28),
                OnPressed = () =>
                {
                    OpenSettings(EditorSettingsCatalog.MODULES);
                    RevealSetting("module_graphics");
                }
            });
            return block;
        }

        void Failed(string why)
        {
            note.Text = UIRichText.Literal(Said("agents_panel.svg_not_drawn", ("why", why)));
            note.Visible = true;
            code.Visible = true;
        }

        string? colour = Skin is { } skin ? HexColour(skin.TextColor) : null;
        if (HexAgentSvg.Sanitize(source, colour, out string? error) is not { } clean)
        {
            Failed(error ?? "?");
            return block;
        }

        if (!chatSvgKeys.TryGetValue(clean.Svg, out JsonNode? key))
        {
            if (chatSvgKeys.Count >= SVG_KEYS_KEPT)
                chatSvgKeys.Clear();
            chatSvgKeys[clean.Svg] = key = JsonValue.Create(clean.Svg)!;
        }

        string svg = clean.Svg;
        Vector2 size = clean.Size;
        GraphicPixels Render(float density) => GraphicsRender.Svg(svg, density);
        NotebookPicture? picture = RenderedPicture(key, Render, chatSvgPictures, zoomed: false, keepDense: false, deferUntilVisible: true);
        if (picture is null)
        {
            Failed(Said("agents_panel.svg_no_window"));
            return block;
        }

        picture.Natural = size;
        picture.KeepDense = () =>
        {
            if (picture.Module is null || !picture.Visible || picture.Size.X <= 0)
                return;

            float pixelsWide = MathF.Max(1, MathF.Round(picture.Size.X * PictureDensity(zoomed: false)));
            float density = HexAgentSvg.DensityFor(size, pixelsWide / size.X);
            if (picture.Density != density)
            {
                if (picture.Density == 0)
                    chatSvgPictures.Add(picture);
                picture.RenderBy = System.Environment.TickCount64 + (long)(SVG_RENDER_SECONDS * 1000);
                Engine.WindowManager.RequestTickIn(SVG_RENDER_SECONDS);
                SetPictureDensity(picture, key, Render, density);
            }
            else if (picture.RenderBy != 0 && System.Environment.TickCount64 >= picture.RenderBy)
            {
                // Cancel queued work and ignore a late result from a renderer already inside its native call.
                picture.RenderBy = 0;
                ReleaseNotebookPictures([picture]);
                if (picture.Texture is null)
                {
                    picture.Tooltip = Said("agents_panel.svg_timeout");
                    picture.Rendered?.Invoke();
                }
            }
        };
        picture.Tooltip = alt is { Length: > 0 } ? alt : Said("agents_panel.svg_open");
        // The picture over its note and source
        block.Remove(note);
        block.Remove(code);
        block.Add(picture);
        block.Add(note);
        block.Add(code);

        picture.Rendered = () =>
        {
            picture.RenderBy = 0;
            if (picture.Texture is null)
            {
                picture.Visible = false;
                string said = picture.Tooltip ?? string.Empty;
                int line = said.IndexOf('\n');
                Failed(line > 0 ? said[..line] : said);
            }
            Engine.WindowManager.NoteChange();
        };

        // A press shows it full screen to zoom, as a picture pasted or linked in the chat is
        picture.Add(new Button
        {
            Style = "button_flat", Fill = UIFill.Both, Label = string.Empty, Animated = false, Tooltip = picture.Tooltip,
            OnPressed = () =>
            {
                if (picture.Texture is { } texture)
                    ShowPictureFull(texture, alt is { Length: > 0 } ? alt : "SVG", null);
            }
        });

        void ToggleSource()
        {
            code.Visible = !code.Visible;
            FitWritten(written, MathF.Max(32, AgentsWidth() - 14), keepWidth: true);
            Engine.WindowManager.NoteChange();
        }
        void SaveAs() =>
            Ask(HexDialogs.SaveFile(browseDirectory, "picture.svg", [("SVG", "*.svg")], DialogHost), target =>
            {
                string path = Path.HasExtension(target) ? target : target + ".svg";
                try
                {
                    File.WriteAllText(path, svg);
                    Say(Said("agents_panel.svg_saved", ("path", path)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Say(e.Message, error: true);
                }
            });
        block.OnContextMenu = _ =>
        {
            var menu = new Menu("svg");
            menu.Add(Said(code.Visible ? "agents_panel.svg_hide_source" : "agents_panel.svg_show_source"), ToggleSource, icon: "code");
            menu.Add(Said("agents_panel.svg_copy"), () => UIClipboard.Copy(svg), icon: "copy");
            menu.Add(Said("agents_panel.svg_save"), SaveAs, icon: "save");
            ContextMenu.ShowAt(chrome, compositor.Pointer.Position, menu);
        };
        picture.OnContextMenu = block.OnContextMenu;
        return block;
    }

    /// <summary>
    /// What hex_show_graphic showed, under its call: its title and caption, then each picture its answer links, an SVG
    /// or a raster image, both fitted to the chat's content width. Null when it showed nothing.
    /// </summary>
    private UIComponent? GraphicStrip(string output)
    {
        var strip = new StackPanel { Fill = UIFill.Horizontal, Spacing = 4, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Padding = new UIEdges(6, 4, 8, 4) };
        // The attachment follows the optional Markdown caption. Links in the caption are ordinary Markdown.
        var matches = GraphicLink().Matches(output);
        if (matches.Count == 0)
            return null;

        var match = matches[^1];
        string words = output[..match.Index].Trim();
        if (words.Length > 0)
            WriteMarkdown(strip, WithPlaces(words), string.Empty, append: true);

        string alt = match.Groups["alt"].Value;
        if (Uri.TryCreate(match.Groups["path"].Value, UriKind.Absolute, out Uri? uri) && uri.IsFile)
        {
            string path = uri.LocalPath;
            if (path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                string source;
                try
                {
                    source = new FileInfo(path).Length > HexAgentSvg.MOST_CHARS * 2L ? string.Empty : File.ReadAllText(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    source = string.Empty;
                }
                if (source.Length == 0)
                    strip.Add(new Label { Text = UIRichText.Literal(Said("images.not_read", ("name", Path.GetFileName(path)))), TextScale = 0.125f, Dim = true, Fill = UIFill.Horizontal, Align = Origin.TopLeft });
                else
                    strip.Add(SvgBlock(source, alt, strip));
            }
            else if (ChatContentPicture(path, alt) is { } picture)
                strip.Add(picture);
        }

        if (strip.Children.Count == 0)
            return null;
        WireAgentMarkdownChildren(strip, 0, thinking: false);
        FollowWidth(width => FitWritten(strip, MathF.Max(32, width - 14), keepWidth: true));
        return strip;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"!\[(?<alt>[^\]]*)\]\((?<path>[^)\s]+)\)")]
    private static partial System.Text.RegularExpressions.Regex GraphicLink();

    // A recycled row can come back from the chat cache. Keep its layout and release its GPU texture and pending work.
    private void ReleaseChatSvgPictures(UIComponent? row = null)
    {
        List<NotebookPicture>? gone = null;
        for (int i = chatSvgPictures.Count - 1; i >= 0; i--)
        {
            NotebookPicture picture = chatSvgPictures[i];
            if (row is not null && !IsInRow(picture, row))
                continue;
            chatSvgPictures.RemoveAt(i);
            (gone ??= []).Add(picture);
        }
        if (gone is null)
            return;

        ReleaseNotebookPictures(gone);
        foreach (NotebookPicture picture in gone)
        {
            picture.Texture = null;
            picture.Density = 0;
            picture.RenderBy = 0;
            if (picture.RenderStatus is { } status && picture.Visible)
                status.Visible = true;
        }

        static bool IsInRow(UIComponent component, UIComponent row)
        {
            for (UIComponent? current = component; current is not null; current = current.Parent)
                if (ReferenceEquals(current, row))
                    return true;
            return false;
        }
    }
}
