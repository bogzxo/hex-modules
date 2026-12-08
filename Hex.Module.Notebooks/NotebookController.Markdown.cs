using System.Numerics;
using Hex.Dawn;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.Notebooks;

internal sealed partial class NotebookController
{
    private Panel markdownPreview = null!;
    private NotebookScrollPanel markdownScroll = null!;
    private MarkdownPagePanel markdownWritten = null!;
    private const float PAGE_WIDTH = 800, PAGE_MARGIN = 24, PAGE_INNER = 48;
    private List<NotebookPicture> previewPictures = [];
    private HexDocument? markdownDocument;
    private int markdownVersion = -1;
    private Horizon.UI.Skinning.UISkin? markdownSkin;
    private int markdownFitStamp;
    private (HexDocument? Document, int Version, Vector2 Size, float Zoom, Horizon.UI.Skinning.UISkin? Skin, int Stamp) lastMarkdownFit;
    private float markdownDelay;
    private bool markdownPreviewBuilt;

    internal static bool IsMarkdownFile(string? path) => path is not null && Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown";
    internal static bool IsMarkdown(HexDocument file) => file.IsText && file.Picture is null && file.DiffOf is null && IsMarkdownFile(file.Path);
    public bool MarkdownShown => markdownPreviewBuilt && markdownPreview is { Visible: true };

    public void BuildMarkdownPreview(Panel markdownPreview, Button markdownButton)
    {
        this.markdownPreview = markdownPreview;
        this.markdownPreview.Visible = false;
        markdownButton.OnPressed = () => SwitchView(HexView.Markdown);
    }

    /// <summary>Builds the markdown preview scroll and page controls lazily on first Markdown preview open.</summary>
    private void EnsureMarkdownPreview()
    {
        if (markdownPreviewBuilt)
            return;
        markdownPreviewBuilt = true;

        EnsurePicturesHook();

        markdownScroll = markdownPreview.Add(new NotebookScrollPanel
        {
            Anchor = Origin.TopLeft, Pivot = Origin.TopLeft,
            Zoom = steps => host.ZoomCode(host.CodeZoomFactor(steps), smooth: MathF.Abs(steps) < 1.0f),
            Pinch = factor => host.PinchZoomOn(markdownScroll, factor),
            SmartZoom = () => host.SmartZoomOn(markdownScroll)
        });
        markdownWritten = markdownScroll.Add(new MarkdownPagePanel
        {
            Direction = UIDirection.Vertical, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft,
            Padding = new UIEdges(PAGE_INNER, 16 + 36, PAGE_INNER, 16 + 48), Spacing = 6
        });
    }

    public void ApplyMarkdownPreview()
    {
        bool show = document.View == HexView.Markdown && IsMarkdown(document);
        if (show)
        {
            EnsureMarkdownPreview();
            WarmMarkdownGrammarOnce();
        }
        markdownPreview.Visible = show;
        layout.Get<Button>("markdown_button").Visible = IsMarkdown(document);
        layout.Get<Button>("markdown_button").Selected = show;
        if (!markdownPreviewBuilt)
            return;
        if (!show || markdownDocument != document)
        {
            var old = previewPictures;
            previewPictures = [];
            ReleaseNotebookPictures(old);
            foreach (var child in markdownWritten.Children.ToList()) markdownWritten.Remove(child);
            markdownDocument = null;
            markdownVersion = -1;
            markdownSkin = null;
        }
        if (show && markdownDocument is null)
        {
            markdownDocument = document;
            markdownScroll.Offset = 0;
            markdownDelay = 0;
        }
    }

    public void UpdateMarkdownPreview(float dt)
    {
        ApplyOutputPictureResults();
        if (!MarkdownShown || markdownDocument != document) return;
        int version = document.Editor.Document.Version;
        bool skinChanged = !ReferenceEquals(markdownSkin, compositor.Skin);
        if (markdownVersion != version || skinChanged)
        {
            if (!skinChanged && (markdownDelay -= dt) > 0) return;
            var old = previewPictures;
            previewPictures = [];
            WriteMarkdown(markdownWritten, document.Editor.Text, "markdown", previewPictures);

            // A preview reads like the page it will be, no buttons over its tables, a right click has them
            foreach (var tools in markdownWritten.Children.OfType<NotebookTablePanel>())
                tools.Strip.Visible = false;
            ReleaseNotebookPictures(old);
            markdownVersion = version;
            markdownSkin = compositor.Skin;
            markdownDelay = 0.15f;
            markdownFitStamp++;
        }

        var fitKey = (markdownDocument, markdownVersion, markdownPreview.Size, settings.CodeZoom, compositor.Skin, markdownFitStamp);
        if (lastMarkdownFit == fitKey)
            return;
        lastMarkdownFit = fitKey;

        // The view is the desk, the page the field colour on it; the scroll panel spans the whole view so the wheel works anywhere
        markdownPreview.Color = compositor.Skin?.PanelColor;
        markdownWritten.Color = compositor.Skin?.FieldColor;
        markdownScroll.Size = markdownPreview.Size;
        float room = MathF.Max(120, markdownPreview.Size.X);
        float page = MathF.Min(PAGE_WIDTH * settings.CodeZoom, MathF.Max(120, room - PAGE_MARGIN * 2));
        float margin = MathF.Max(0, (room - page) / 2);
        float inner = MathF.Min(PAGE_INNER, page * 0.08f);
        markdownWritten.Margin = margin;
        markdownWritten.Padding = new UIEdges(margin + inner, markdownWritten.Padding.Top, margin + inner, markdownWritten.Padding.Bottom);
        FitWritten(markdownWritten, MathF.Max(80, page - inner * 2 - 14), settings.CodeZoom, keepWidth: true);
    }
}
