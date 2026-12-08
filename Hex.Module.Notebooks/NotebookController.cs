using System.Numerics;

using Hex.Core.Modules;
using Hex.Core.Notebooks;
using Hex.Dawn;

using Horizon.Engine;
using Horizon.Graphics;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Scripting;

namespace Hex.Module.Notebooks;

// Jupyter notebooks, natively. A .ipynb opens as a document of text like any other (its JSON is what's saved, backed up,
// reloaded from disk and shown by the Code view) and comes up on its Notebook view, the cells one under the other, code
// typed into an editor of its own with the language's colours, markdown written out, and under each code cell what
// running it came to. The cells are read out of the JSON as the notebook comes up and whenever the JSON changes from
// under them, and written back into it a moment after they change, so saving, undo, the dirty dot and the disk all work
// as they do for every file. Running goes through a kernel Hex talks to itself (Hex.Core.Notebooks).
internal sealed partial class NotebookController(INotebookHost host) : INotebookModuleService, INotebookTestSurface
{
    private readonly INotebookHost host = host;
    private DawnContext Context => host.Context;
    private HexDocument document => Context.Documents.Current;
    private HexSettings settings => Context.Settings.Values;
    private UICompositor compositor => Context.Window.Compositor;
    private UIModule chrome => Context.Window.Chrome;
    private UILayout layout => Context.Window.Layout;
    private HexLanguages languages => host.Languages;
    private bool unloaded => host.Unloaded;
    private Texture? backdropPicture => host.BackdropPicture;
    private UIWrapShape? backdropShape => host.BackdropShape;
    private float CODE_TEXT => host.CodeTextScale;
    private float CaretGlide => host.CaretGlide;

    private string? lastKernelError;

    private string Said(string key, params (string Name, string Value)[] filled) => Context.Strings.Said(key, filled);
    private void Say(string message, bool error = false)
    {
        if (error)
            lastKernelError = message;
        Context.Notices.Say(message, error);
    }
    private UINotification Notify(string message, bool error = false, params (string Label, Action Pressed)[] actions)
    {
        if (error)
            lastKernelError = message;
        return Context.Notices.Notify(message, error, actions);
    }
    private bool Open(string path) => Context.Documents.Open(path);
    private void OpenAt(string path, int line, int column) => Context.Documents.OpenAt(path, line, column);
    private void Rewrite(HexDocument of, string text) => Context.Documents.Rewrite(of, text);
    private void SwitchView(HexView view) => Context.Window.SwitchView(view);
    private void InBackground<T>(string doing, Func<T> work, Action<T> done, bool quiet = false) => Context.Work.InBackground(doing, work, done, quiet);
    private void OffThread(string doing, Action work) => DawnScene.OffThread(doing, work);
    private void Ask(Task<string?> asked, Action<string> picked) => Context.Windows.Pick(asked, picked);
    private void ChooseFrom(string title, string message, List<(string Text, Action Picked)> choices) => Context.Windows.Choose(title, message, choices);
    private void WakeWindowSafe() => GameEngine.Instance?.WindowManager?.Wake();

    /// <summary>A new empty notebook, opened when created from File &gt; New.</summary>
    private void WarmMarkdownGrammarOnce() => host.WarmMarkdownGrammarOnce();

    private Action<float>? outputPicturesMade;
    private bool documentClosedHooked;

    // How long after the last change to the cells their JSON is written, and how tall the bar over them is
    private const float NOTEBOOK_WRITE_AFTER = 0.3f;
    private const float NOTEBOOK_BAR = 34.0f;

    private Panel notebookView = null!;
    private NotebookBackdrop notebookBackdrop = null!;
    private StackPanel notebookBar = null!;
    private ScrollPanel notebookScroll = null!;
    private StackPanel notebookCells = null!;
    private Button kernelButton = null!;
    private Label notebookProblem = null!;

    private readonly Dictionary<HexDocument, HexNotebook> notebooks = [];

    // The notebook whose cells are on screen, null while none is
    private HexNotebook? notebookShown;
    private bool notebookViewBuilt;
    private int notebookFitStamp;
    private int notebookUiStamp;
    private (HexNotebook? Notebook, Vector2 Size, float Zoom, bool Wrap, float Flow, int Cells, float BgScale, float BgAcross, float BgUp, float BgStretch, float BgOpacity, float BgMargin, object? BgShape, Horizon.Graphics.Texture? BgPicture, int Stamp) lastNotebookFit;
    private (UIRect BackdropBounds, UIRect FrameBounds, float ScrollOffset, float Flow, int Stamp) lastNotebookWrapFit;

    /// <summary>Whether a file is a Jupyter notebook, by its name.</summary>
    internal static bool IsNotebookFile(string? path) => path is not null && path.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a document is a notebook that can be shown as its cells (not a diff of one, not a picture, and Notebooks module enabled).</summary>
    internal static bool IsNotebook(HexDocument of) => HexModules.IsEnabled(HexModuleId.Notebooks) && of.IsText && of.Picture is null && of.DiffOf is null && IsNotebookFile(of.Path);

    /// <summary>Whether the notebook view is what's on screen.</summary>
    public bool NotebookShown => notebookViewBuilt && notebookShown is not null && notebookView.Visible;

    public UIComponent? NotebookViewComponent => notebookViewBuilt && notebookView is { Visible: true } ? notebookView : null;
    public UIComponent? MarkdownPreviewComponent => markdownPreviewBuilt && markdownPreview is { Visible: true } ? markdownPreview : null;

    public void BuildNotebookView(Panel notebookView, Button notebookButton)
    {
        this.notebookView = notebookView;
        this.notebookView.Visible = false;
        notebookButton.Visible = false;
        if (HexModules.IsEnabled(HexModuleId.Notebooks))
            notebookButton.OnPressed = () => SwitchView(HexView.Notebook);
    }

    /// <summary>Subscribes the exclusive-phase picture upload hook once for notebooks, Markdown preview, and Quick Look.</summary>
    public void EnsurePicturesHook()
    {
        if (outputPicturesMade is not null)
            return;

        if (GameEngine.Instance?.WindowManager is { } window)
            window.Exclusive += outputPicturesMade = _ => MakeOutputPictures();
    }

    public void HideViews()
    {
        if (notebookView is not null)
            notebookView.Visible = false;
        if (markdownPreview is not null)
            markdownPreview.Visible = false;
    }

    public void StopAllKernels()
    {
        foreach (HexNotebook notebook in notebooks.Values.ToList())
        {
            try { StopKernel(notebook); }
            catch (Exception e) { Horizon.Logging.Log.Error($"[Notebooks] Stopping kernel: {e.Message}"); }
        }
    }

    public void ResizeNotebookView(Vector2 size)
    {
        if (notebookView is not null)
            notebookView.Size = size;
    }

    public void ResizeMarkdownPreview(Vector2 size)
    {
        if (markdownPreview is not null)
            markdownPreview.Size = size;
    }

    public void SyncBackdrop(Texture? picture, float scale, Vector2 offset, float stretch, float opacity)
    {
        if (notebookBackdrop is not null)
        {
            notebookBackdrop.Picture = picture;
            notebookBackdrop.PictureScale = scale;
            notebookBackdrop.PictureOffset = offset;
            notebookBackdrop.PictureStretch = stretch;
            notebookBackdrop.PictureOpacity = opacity;
        }
        foreach (NotebookCellView view in cellViews)
            view.Editor.Color = CellEditorColor;
    }

    public void PreserveNotebookScrollCentre()
    {
        if (NotebookShown && notebookScroll is NotebookScrollPanel scroll)
            scroll.PreserveCentre(cellViews.Select(cell => (UIComponent)cell.Card));
    }

    public void SyncCellEditorsZoom(float textScale)
    {
        foreach (NotebookCellView cell in cellViews)
            cell.Editor.TextScale = textScale;
    }

    public void Dispose()
    {
        StopAllKernels();
        if (outputPicturesMade is not null)
        {
            if (GameEngine.Instance?.WindowManager is { } window)
                window.Exclusive -= outputPicturesMade;
            outputPicturesMade = null;
        }
        if (documentClosedHooked)
        {
            Context.Documents.Closed -= CloseNotebook;
            documentClosedHooked = false;
        }
    }

    /// <summary>Builds the notebook view's child controls and hooks lazily on first notebook view open.</summary>
    private void EnsureNotebookView()
    {
        if (notebookViewBuilt || !HexModules.IsEnabled(HexModuleId.Notebooks))
            return;
        notebookViewBuilt = true;

        EnsurePicturesHook();

        // The picture behind the code, behind the cells too, first so everything is drawn over it
        notebookBackdrop = notebookView.Add(new NotebookBackdrop
        {
            Anchor = Origin.TopLeft,
            Pivot = Origin.TopLeft,
            Position = new Vector2(0.0f, -NOTEBOOK_BAR),
            Picture = backdropPicture,
            PictureScale = settings.BackdropScale,
            PictureOffset = new Vector2(settings.BackdropAcross, settings.BackdropUp),
            PictureStretch = settings.BackdropStretch,
            PictureOpacity = settings.BackdropOpacity
        });

        notebookBar = notebookView.Add(new StackPanel
        {
            Direction = UIDirection.Horizontal,
            Anchor = Origin.TopLeft,
            Pivot = Origin.TopLeft,
            Position = new Vector2(8.0f, -4.0f),
            Spacing = 2.0f
        });
        notebookStatus = notebookView.Add(new StackPanel
        {
            Direction = UIDirection.Horizontal,
            Anchor = Origin.TopRight,
            Pivot = Origin.TopRight,
            Position = new Vector2(-12.0f, -4.0f),
            Spacing = 10.0f
        });
        BuildNotebookBar();

        // What an empty notebook says under its one cell, how to go on from there
        notebookHint = new Label
        {
            Text = Said("notebook.empty_hint"),
            Wrap = true,
            Markdown = true,
            Align = Origin.TopLeft,
            Anchor = Origin.TopLeft,
            Pivot = Origin.TopLeft,
            TextScale = 0.14f,
            Visible = false
        };
        notebookHintRow = new StackPanel { Direction = UIDirection.Horizontal, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Visible = false };
        notebookHintRow.Add(new Spacer { Size = new Vector2(CELL_GUTTER + 4.0f + CELL_RAIL + CELL_RAIL_GAP + CELL_FRAME * 2.0f + 6.0f, 1.0f) });
        notebookHintRow.Add(notebookHint);

        notebookScroll = notebookView.Add(new NotebookScrollPanel
        {
            Zoom = steps => host.ZoomCode(host.CodeZoomFactor(steps), smooth: MathF.Abs(steps) < 1.0f),
            Pinch = factor => host.PinchZoomOn(notebookScroll, factor),
            SmartZoom = () => host.SmartZoomOn(notebookScroll),
            Anchor = Origin.TopLeft,
            Pivot = Origin.TopLeft,
            Position = new Vector2(0.0f, -NOTEBOOK_BAR),
            Clip = true
        });
        notebookCells = notebookScroll.Add(new StackPanel
        {
            Direction = UIDirection.Vertical,
            Anchor = Origin.TopLeft,
            Pivot = Origin.TopLeft,
            Padding = new UIEdges(10.0f, 10.0f, 8.0f, 60.0f),
            Spacing = 6.0f
        });

        // What's wrong with JSON that can't be read as a notebook, in place of its cells
        notebookProblem = notebookView.Add(new Label
        {
            Anchor = Origin.TopLeft,
            Pivot = Origin.TopLeft,
            Position = new Vector2(16.0f, -NOTEBOOK_BAR - 12.0f),
            Wrap = true,
            Align = Origin.TopLeft,
            TextScale = 0.15f,
            Visible = false
        });

        if (!documentClosedHooked)
        {
            documentClosedHooked = true;
            Context.Documents.Closed += CloseNotebook;
        }
    }

    private List<string> KernelWorkspaceFolders(HexDocument? doc = null)
    {
        var folders = new List<string>();
        if (doc?.Path is { } path && Path.GetDirectoryName(Path.GetFullPath(path)) is { } folder)
            folders.Add(folder);
        foreach (string root in Context.Workspace.Folders)
            folders.Add(root);
        return folders;
    }

    /// <summary>The notebook of a document, read from its JSON the first time it's asked for.</summary>
    private HexNotebook NotebookOf(HexDocument of)
    {
        KernelSpecs.SetDefaultWorkspaceFolders(KernelWorkspaceFolders(of));
        if (!notebooks.TryGetValue(of, out HexNotebook? notebook))
        {
            notebooks[of] = notebook = new HexNotebook { Document = of };
            ReadNotebook(notebook);
        }

        return notebook;
    }

    // Helper method to read the cells out of the document's JSON, what's wrong with it said when it can't be
    private void ReadNotebook(HexNotebook notebook)
    {
        string json = notebook.Document.Editor.Text;
        try
        {
            notebook.Model = NotebookFile.Read(json);
            notebook.Unreadable = null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            notebook.Unreadable = e.Message;
        }

        CancelHtmlExecution(notebook, Said("notebook.html_changed"));
        notebook.Waiting.Clear();
        notebook.Run.Forget();
        notebook.RunTotal = 0;
        if (notebook.Kernel is null && !notebook.Starting)
            notebook.Spec = null;

        notebook.Json = json;
        notebook.JsonVersion = notebook.Document.Editor.Document.Version;
        notebook.Changed = false;
        notebook.Selected = Math.Clamp(notebook.Selected, 0, Math.Max(0, notebook.Model.Cells.Count - 1));
        notebook.Remake = true;
        notebookUiStamp++;
        CellsToServer(notebook, now: true);
    }

    /// <summary>The cells changed, their JSON written a moment from now (now, for a change that isn't typing).</summary>
    private void NotebookChanged(HexNotebook notebook, bool now = false)
    {
        MarkNotebookChanged(notebook, now, host.OnDocumentTabsDirty);
        notebookUiStamp++;
        CellsToServer(notebook, now);
    }

    internal static void MarkNotebookChanged(HexNotebook notebook, bool now, Action? onTabsDirty = null)
    {
        notebook.Changed = true;
        notebook.WriteIn = now ? 0.0f : NOTEBOOK_WRITE_AFTER;
        if (notebook.Unreadable is null && !notebook.Document.Modified)
        {
            notebook.Document.Modified = true;
            onTabsDirty?.Invoke();
        }
    }

    // The code cells as they are now, for the language's server to read as one file (HexLanguages.Notebooks), what it says
    // coming back under each cell's code
    private void CellsToServer(HexNotebook notebook, bool now)
    {
        if (notebook.Unreadable is not null || notebook.Document.Path is not { } path || notebook.Document.DiffOf is not null)
            return;

        languages.NotebookSaid ??= ShowCellDiagnostics;
        languages.NotebookChanged(notebook, path, ExtensionOfLanguage(notebook.Model.Language), CellsAsSent(notebook), now);
    }

    // The cells' text and kinds for the server. Every line a kernel prints says the notebook changed with no cell's code
    // different, and a new list made of them each time was garbage for nothing, so the last one is sent again while every
    // cell is still the same string of the same kind
    private static (string Source, bool Code)[] CellsAsSent(HexNotebook notebook)
    {
        IReadOnlyList<NotebookCell> cells = notebook.Model.Cells;
        (string Source, bool Code)[]? last = notebook.SentCells;
        bool same = last is not null && last.Length == cells.Count;
        var made = same ? last! : new (string Source, bool Code)[cells.Count];
        for (int i = 0; i < made.Length; i++)
        {
            (string Source, bool Code) cell = (cells[i].Source, cells[i].Kind == CellKind.Code);
            if (same && ReferenceEquals(last![i].Source, cell.Source) && last[i].Code == cell.Code)
                continue;

            // Another cell, so a list of its own, the last one is what the server may still be holding
            if (same)
            {
                made = [.. last!];
                same = false;
            }

            made[i] = cell;
        }

        return notebook.SentCells = made;
    }

    // What the server said of a notebook's cells, under each one's code when it's the notebook on screen
    private void ShowCellDiagnostics(object said)
    {
        if (notebookShown is not { } notebook || !ReferenceEquals(notebook, said))
            return;

        foreach (NotebookCellView view in cellViews)
            view.Editor.Diagnostics = languages.NotebookDiagnostics(notebook, notebook.Model.Cells.IndexOf(view.Cell));
    }

    // Helper method to write the cells into the document as its JSON, one step to undo, only when it's something else
    private void WriteNotebook(HexNotebook notebook) => FlushNotebookModel(notebook, Rewrite, host.OnDocumentTabsDirty);

    internal static void FlushNotebookModel(HexNotebook notebook, Action<HexDocument, string> rewrite, Action? onTabsDirty = null)
    {
        notebook.Changed = false;
        if (notebook.Unreadable is not null)
            return;

        // Against what was last read or written, the document's own text is the whole of it made again
        string json = NotebookFile.Write(notebook.Model);
        if (!string.Equals(json, notebook.Json, StringComparison.Ordinal) || notebook.Document.Editor.Document.Version != notebook.JsonVersion)
        {
            rewrite(notebook.Document, json);
            notebook.Json = json;
            notebook.JsonVersion = notebook.Document.Editor.Document.Version;
        }
        notebook.Document.Modified = !notebook.Document.Editor.Document.TextEquals(notebook.Document.SavedCode) || notebook.Document.CrLf != notebook.Document.SavedCrLf;
        onTabsDirty?.Invoke();
    }

    /// <summary>Whatever the cells have that the JSON hasn't yet written into it, before the file's saved or closed.</summary>
    public void FlushNotebook(HexDocument of)
    {
        if (!notebooks.TryGetValue(of, out HexNotebook? notebook))
            return;

        if (notebook.Unreadable is null && ReferenceEquals(notebook, notebookShown))
        {
            foreach (NotebookCellView view in cellViews)
            {
                if (ReferenceEquals(view.Notebook, notebook) && !view.Editor.Document.TextEquals(view.Cell.Source))
                {
                    view.Cell.Source = view.Editor.Text;
                    notebook.Changed = true;
                }
            }
        }

        if (notebook.Changed)
            WriteNotebook(notebook);
    }

    /// <summary>A notebook's view put up or taken down as ApplyView decides what's in the middle.</summary>
    public void ApplyNotebookView(bool shown)
    {
        if (shown && !HexModules.IsEnabled(HexModuleId.Notebooks))
            shown = false;
        if (shown)
        {
            EnsureNotebookView();
            WarmMarkdownGrammarOnce();
        }
        notebookView.Visible = shown;
        HexNotebook? showing = shown ? NotebookOf(document) : null;
        if (showing != notebookShown)
        {
            if (notebookShown is not null)
                FlushNotebook(notebookShown.Document);
            notebookShown = showing;
            if (showing is not null)
                showing.Remake = true;
            else if (notebookViewBuilt)
                ClearCellViews();
        }

        layout.Get<Button>("notebook_button").Visible = IsNotebook(document);
        layout.Get<Button>("notebook_button").Selected = shown;
    }

    /// <summary>A notebook closed, its kernel stopped with it.</summary>
    private void CloseNotebook(HexDocument closed)
    {
        if (!notebooks.Remove(closed, out HexNotebook? notebook))
            return;

        // The hidden kernel button's memo must not retain the closed notebook and its document.
        if (ReferenceEquals(kernelShown.Item1, notebook)) kernelShown = default;

        if (notebook == notebookShown)
        {
            notebookShown = null;
            ClearCellViews();
        }

        if (host.PredictionSessionActive)
            host.OnNotebookPredictionPathsClosed(notebook.PredictionPaths);
        StopKernel(notebook);
        languages.NotebookClosed(notebook);
    }

    /// <summary>
    /// Every tick, what every kernel said taken in, and for the notebook on screen its JSON read again when it changed
    /// from under the cells, written when the cells changed, the cells made again when they have to be, and everything
    /// fitted to the width there is.
    /// </summary>
    public void UpdateNotebooks(float dt)
    {
        ApplyOutputPictureResults();
        if (htmlExecution is not null || htmlExport is not null)
            UpdateHtmlExport();
        if (notebooks.Count > 0)
        {
            foreach (HexNotebook notebook in notebooks.Values)
            {
                TakeKernelEvents(notebook);
                if (notebook.Changed && (notebook.WriteIn -= dt) <= 0.0f)
                    WriteNotebook(notebook);
            }
        }

        if (notebookShown is not { } shown || !notebookView.Visible)
            return;

        // The JSON changed from under the cells, typed in the Code view, an undo, or read again from the disk
        if (!shown.Changed && shown.Document.Editor.Document.Version != shown.JsonVersion)
            ReadNotebook(shown);

        notebookProblem.Visible = shown.Unreadable is not null;
        notebookScroll.Visible = shown.Unreadable is null;
        if (shown.Unreadable is { } why)
            notebookProblem.Text = Said("notebook.not_read", ("name", shown.Document.Name), ("why", why));

        ColourNotebook();
        if (shown.Remake)
            MakeCellViews(shown);

        UpdateCellViews(shown);
        UpdateNotebookBar(shown);
        FitNotebook();
    }

    // Helper method for the sizes of what's in the view, out of the size FitChrome gave it
    private void FitNotebook()
    {
        Vector2 size = notebookView.Size;
        var fitKey = (
            notebookShown,
            size,
            settings.CodeZoom,
            settings.WrapCode,
            settings.WrapFlow,
            cellViews.Count,
            settings.BackdropScale,
            settings.BackdropAcross,
            settings.BackdropUp,
            settings.BackdropStretch,
            settings.BackdropOpacity,
            settings.BackdropWrapMargin,
            (object?)backdropShape,
            backdropPicture,
            notebookFitStamp);
        bool wrapActive = backdropShape is not null && backdropPicture is { IsValid: true } && settings.BackdropOpacity > 0.0f;
        var wrapKey = (
            notebookBackdrop.Bounds,
            notebookBackdrop.Module?.Frame ?? default,
            notebookScroll.Offset,
            settings.WrapFlow,
            notebookFitStamp);

        if (lastNotebookFit == fitKey)
        {
            if (wrapActive && lastNotebookWrapFit != wrapKey)
            {
                lastNotebookWrapFit = wrapKey;
                for (int i = 0; i < cellViews.Count; i++)
                    FitNotebookWrap(cellViews[i].Editor);
            }
            return;
        }

        lastNotebookFit = fitKey;
        lastNotebookWrapFit = wrapKey;

        Vector2 scrollSize = new(size.X, MathF.Max(40.0f, size.Y - NOTEBOOK_BAR));
        if (notebookScroll.Size != scrollSize && NotebookShown)
            ((NotebookScrollPanel)notebookScroll).PreserveCentre(cellViews.Select(cell => (UIComponent)cell.Card));
        notebookScroll.Size = scrollSize;
        notebookBackdrop.Size = notebookScroll.Size;
        // Share the one viewport backdrop with the existing alpha-aware row wrapper.
        // WrapAreas are relative to each editor's text area, while the picture stays
        // fixed in the notebook viewport as cells scroll past it.
        for (int i = 0; i < cellViews.Count; i++)
            FitNotebookWrap(cellViews[i].Editor);
        notebookProblem.Size = notebookProblem.Size with { X = MathF.Max(100.0f, size.X - 32.0f) };
        float cells = MathF.Max(200.0f, size.X - notebookCells.Padding.Total.X - 14.0f);
        FitCellViews(cells);
        notebookHint.Size = notebookHint.Size with { X = MathF.Max(100.0f, cells - CELL_GUTTER - 48.0f) };
    }

    // Also called after each cell is arranged: scrolling changes the text origin after measurement.
    private void FitNotebookWrap(NotebookCellEditor editor)
    {
        if (backdropShape is { } shape && backdropPicture is { IsValid: true } picture &&
            settings.BackdropOpacity > 0 && editor.BackdropRoom is { } room)
        {
            editor.WrapAreas.Clear();
            editor.FlowRate = settings.WrapFlow;
            UIRect placed = CodeEditor.PlaceBackdrop(notebookBackdrop.Bounds,
                notebookBackdrop.Module?.Frame ?? notebookBackdrop.Bounds, picture,
                settings.BackdropScale, new Vector2(settings.BackdropAcross, settings.BackdropUp), settings.BackdropStretch);
            editor.WrapAreas.Add(new UIWrapArea(shape,
                new UIRect(placed.Min - room.Min, placed.Max - room.Min), settings.BackdropWrapMargin));
            return;
        }

        if (editor.WrapAreas.Count > 0)
            editor.WrapAreas.Clear();
        if (editor.FlowRate != settings.WrapFlow)
            editor.FlowRate = settings.WrapFlow;
    }

}
