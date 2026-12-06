using System.Text.Json.Nodes;

using Hex.Core.Notebooks;
using Hex.Dawn;

using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Scripting;

namespace Hex.Module.Notebooks;

internal sealed partial class NotebookController
{
    // ---- Edit prediction bridge ----

    public (HexDocument Document, CodeEditor Editor, object Notebook, object Cell)? GetSelectedPredictionCell(HexDocument doc)
    {
        if (!NotebookShown || notebookShown is not { } notebook)
            return null;
        if (notebook.Document == doc && !notebook.Remake && notebook.Unreadable is null
            && notebook.Selected >= 0 && notebook.Selected < cellViews.Count
            && cellViews[notebook.Selected] is { } view && view.Notebook == notebook
            && view.Cell.Kind is CellKind.Code or CellKind.Markdown)
        {
            return (view.Notebook.Document, view.Editor, view.Notebook, view.Cell);
        }
        return null;
    }

    public bool IsPredictionTargetValid(HexDocument doc, object? notebookObj, object? cellObj)
    {
        if (notebookObj is not HexNotebook notebook)
            return true;
        return NotebookShown && notebookShown == notebook && !notebook.Remake && (cellObj as NotebookCell)?.Kind != CellKind.Raw;
    }

    public string? GetPredictionCellKind(object? cellObj) =>
        (cellObj as NotebookCell)?.Kind switch
        {
            CellKind.Code => "code",
            CellKind.Markdown => "markdown",
            CellKind.Raw => "raw",
            _ => null
        };

    public string? GetPredictionCellLanguage(object? notebookObj, object? cellObj)
    {
        if (cellObj is not NotebookCell cell)
            return null;
        if (notebookObj is HexNotebook notebook && cell.Kind == CellKind.Code)
            return notebook.Spec?.Language ?? notebook.Model.Language;
        return cell.Kind == CellKind.Markdown ? "markdown" : null;
    }

    public string GetPredictionCellSentPath(string baseSent, object notebookObj, object cellObj)
    {
        if (cellObj is not NotebookCell cell)
            return baseSent;
        string sent = baseSent + "#cell-" + Uri.EscapeDataString(cell.Id);
        if (notebookObj is HexNotebook notebook)
            notebook.PredictionPaths.Add(sent);
        return sent;
    }

    public void RecordPredictionPath(object notebookObj, string sentPath)
    {
        if (notebookObj is HexNotebook notebook)
            notebook.PredictionPaths.Add(sentPath);
    }

    public PredictionNotebookContext? CapturePredictionContext(object notebookObj, object cellObj) =>
        notebookObj is HexNotebook notebook && cellObj is NotebookCell cell
            ? NotebookPredictionContext.Capture(notebook.Model, cell)
            : null;

    public void ForEachCellEditor(Action<CodeEditor, HexDocument, object, object> action)
    {
        foreach (NotebookCellView view in cellViews)
            action(view.Editor, view.Notebook.Document, view.Notebook, view.Cell);
    }

    // ---- Self-test bridge ----

    public INotebookTestSurface Tests => this;

    private sealed class CellTestViewWrapper(NotebookCellView view) : INotebookCellTestView
    {
        public UIComponent Card => view.Card;
        public CodeEditor Editor => view.Editor;
        public StackPanel? Written => view.Written;
        public StackPanel OutputRow => view.OutputRow;
        public StackPanel Outputs => view.Outputs;
        public Panel? InputRail => view.InputRail;
        public Panel OutputRail => view.OutputRail;
        public Button RunButton => view.RunButton;
        public Label Count => view.Count;
        public Label Took => view.Took;
        public Button OutputHidden => view.OutputHidden;
        public Button? InputHidden => view.InputHidden;
        public string CellKindName => view.Cell.Kind.ToString().ToLowerInvariant();
        public string CellSource => view.Cell.Source;
        public int? ExecutionCount => view.Cell.ExecutionCount;
        public int OutputsCount => view.Cell.Outputs.Count;
        public bool IsRunning => view.Notebook.Run.RunningSince(view.Cell) is not null;
        public bool IsFailed => view.Notebook.Run.Failed(view.Cell);
    }

    int INotebookTestSurface.PendingRenderCount => notebookRenders.Count;
    bool INotebookTestSurface.HtmlExportActive => htmlExecution is not null || htmlExport is not null;
    object? INotebookTestSurface.CurrentNotebook => notebookShown;
    Panel? INotebookTestSurface.NotebookView => notebookViewBuilt ? notebookView : null;
    ScrollPanel? INotebookTestSurface.NotebookScroll => notebookViewBuilt ? notebookScroll : null;
    StackPanel? INotebookTestSurface.NotebookCells => notebookViewBuilt ? notebookCells : null;
    UIComponent? INotebookTestSurface.NotebookBackdrop => notebookViewBuilt ? notebookBackdrop : null;
    StackPanel? INotebookTestSurface.NotebookBar => notebookViewBuilt ? notebookBar : null;
    StackPanel? INotebookTestSurface.NotebookStatus => notebookViewBuilt ? notebookStatus : null;
    Label? INotebookTestSurface.NotebookHint => notebookViewBuilt ? notebookHint : null;
    Label? INotebookTestSurface.NotebookMode => notebookViewBuilt ? notebookMode : null;
    Button? INotebookTestSurface.KernelButton => notebookViewBuilt ? kernelButton : null;
    StackPanel? INotebookTestSurface.CellTools => notebookViewBuilt ? cellTools : null;
    int INotebookTestSurface.ToolsOnIndex => toolsOn is null ? -1 : cellViews.IndexOf(toolsOn);
    StackPanel? INotebookTestSurface.MarkdownWritten => markdownPreviewBuilt ? markdownWritten : null;
    IReadOnlyList<NotebookPicture> INotebookTestSurface.PreviewPictures => previewPictures;
    IReadOnlyList<INotebookCellTestView> INotebookTestSurface.CellViews => [.. cellViews.Select(static view => new CellTestViewWrapper(view))];
    IReadOnlyList<NotebookPicture> INotebookTestSurface.AllCellAndMarkdownPictures =>
        [.. cellPictures.Values.Concat(markdownPictures.Values).SelectMany(static list => list)];
    IReadOnlyList<NotebookPicture> INotebookTestSurface.MarkdownPictures =>
        [.. markdownPictures.Values.SelectMany(static list => list)];

    int INotebookTestSurface.SelectedCell
    {
        get => notebookShown?.Selected ?? -1;
        set { if (notebookShown is not null) notebookShown.Selected = value; }
    }
    bool INotebookTestSurface.IsEditing => notebookShown?.Editing ?? false;
    bool INotebookTestSurface.IsChanged => notebookShown?.Changed ?? false;
    bool INotebookTestSurface.IsUnreadable => notebookShown?.Unreadable is not null;
    bool INotebookTestSurface.HasKernel => notebookShown?.Kernel is not null;
    bool INotebookTestSurface.IsStarting => notebookShown?.Starting ?? false;
    int INotebookTestSurface.QueuedCount => notebookShown?.Run.Queued.Count ?? 0;
    bool INotebookTestSurface.HasKernelOn(HexDocument doc) => NotebookOf(doc).Kernel is not null;

    string? INotebookTestSurface.CellOutputText(int cellIndex, int outputIndex)
    {
        if (notebookShown is null || cellIndex < 0 || cellIndex >= notebookShown.Model.Cells.Count) return null;
        var outputs = notebookShown.Model.Cells[cellIndex].Outputs;
        if (outputIndex < 0 || outputIndex >= outputs.Count) return null;
        return NotebookFile.Text(outputs[outputIndex]["text"]);
    }

    string? INotebookTestSurface.CellOutputType(int cellIndex, int outputIndex)
    {
        if (notebookShown is null || cellIndex < 0 || cellIndex >= notebookShown.Model.Cells.Count) return null;
        var outputs = notebookShown.Model.Cells[cellIndex].Outputs;
        if (outputIndex < 0 || outputIndex >= outputs.Count) return null;
        return outputs[outputIndex]["output_type"]?.GetValue<string>() ?? outputs[outputIndex]["ename"]?.GetValue<string>();
    }

    string? INotebookTestSurface.CellOutputPlainData(int cellIndex, int outputIndex)
    {
        if (notebookShown is null || cellIndex < 0 || cellIndex >= notebookShown.Model.Cells.Count) return null;
        var outputs = notebookShown.Model.Cells[cellIndex].Outputs;
        if (outputIndex < 0 || outputIndex >= outputs.Count) return null;
        return outputs[outputIndex]["data"]?["text/plain"]?.GetValue<string>();
    }

    bool INotebookTestSurface.IsCellEditorComponent(UIComponent? component) => component is NotebookCellEditor;

    void INotebookTestSurface.PickCell(int index, bool edit)
    {
        if (notebookShown is not null)
            PickCell(notebookShown, index, edit);
    }

    void INotebookTestSurface.EditCell(int index)
    {
        if (notebookShown is not null)
            EditCell(notebookShown, index);
    }

    void INotebookTestSurface.StopEditing()
    {
        if (notebookShown is not null)
            StopEditing(notebookShown);
    }

    void INotebookTestSurface.RunAllCells()
    {
        if (notebookShown is not null)
            RunCells(notebookShown, notebookShown.Model.Cells);
    }

    void INotebookTestSurface.RunCell(int index)
    {
        if (notebookShown is not null && index >= 0 && index < notebookShown.Model.Cells.Count)
            RunCells(notebookShown, [notebookShown.Model.Cells[index]]);
    }

    void INotebookTestSurface.RunCellsRange(int[] indices)
    {
        if (notebookShown is null) return;
        RunCells(notebookShown, indices.Where(i => i >= 0 && i < notebookShown.Model.Cells.Count).Select(i => notebookShown.Model.Cells[i]));
    }

    void INotebookTestSurface.InterruptKernel()
    {
        if (notebookShown is not null)
            InterruptKernel(notebookShown);
    }

    void INotebookTestSurface.RestartKernel()
    {
        if (notebookShown is not null)
            RestartKernel(notebookShown);
    }

    void INotebookTestSurface.StopKernel()
    {
        if (notebookShown is not null)
            StopKernel(notebookShown);
    }

    void INotebookTestSurface.AddCell(string kind, string source, bool remake, bool notifyNow)
    {
        if (notebookShown is null) return;
        var k = kind switch { "markdown" => CellKind.Markdown, "raw" => CellKind.Raw, _ => CellKind.Code };
        notebookShown.Model.Cells.Add(new NotebookCell { Kind = k, Source = source });
        notebookShown.Remake = remake;
        if (notifyNow)
            NotebookChanged(notebookShown, now: true);
    }

    void INotebookTestSurface.RemoveLastCell(bool remake, bool notifyNow)
    {
        if (notebookShown is null || notebookShown.Model.Cells.Count == 0) return;
        notebookShown.Model.Cells.RemoveAt(notebookShown.Model.Cells.Count - 1);
        notebookShown.Remake = remake;
        if (notifyNow)
            NotebookChanged(notebookShown, now: true);
    }

    void INotebookTestSurface.SetCellSource(int index, string source, bool remake, bool notifyNow)
    {
        if (notebookShown is null || index < 0 || index >= notebookShown.Model.Cells.Count) return;
        notebookShown.Model.Cells[index].Source = source;
        if (remake)
            notebookShown.Remake = true;
        if (notifyNow)
            NotebookChanged(notebookShown, now: true);
    }

    void INotebookTestSurface.AppendCellSource(int index, string suffix, bool remake, bool notifyNow)
    {
        if (notebookShown is null || index < 0 || index >= notebookShown.Model.Cells.Count) return;
        notebookShown.Model.Cells[index].Source += suffix;
        notebookShown.Remake = remake;
        if (notifyNow)
            NotebookChanged(notebookShown, now: true);
    }

    void INotebookTestSurface.NotifyChanged(bool now)
    {
        if (notebookShown is not null)
            NotebookChanged(notebookShown, now);
    }

    void INotebookTestSurface.BeginHtmlExport(string title, string target)
    {
        if (notebookShown is not null)
            BeginHtmlExport(notebookShown, title, target);
    }

    void INotebookTestSurface.RedrawOutputs(int cellIndex)
    {
        if (notebookShown is not null && cellIndex >= 0 && cellIndex < cellViews.Count)
            DrawOutputs(notebookShown, cellViews[cellIndex]);
    }

    void INotebookTestSurface.UpdateCellViews()
    {
        if (notebookShown is not null)
            UpdateCellViews(notebookShown);
    }

    void INotebookTestSurface.FitNotebook() => FitNotebook();

    void INotebookTestSurface.ScrollZoom(float steps)
    {
        if (notebookScroll is NotebookScrollPanel panel)
            panel.Zoom?.Invoke(steps);
    }

    int? INotebookTestSurface.FailingLine(string trace, int? cell) => FailingLine(trace, cell);

    List<(string Text, bool Fence)> INotebookTestSurface.FencedParagraphs(string markdown) => FencedParagraphs(markdown);

    int INotebookTestSurface.CountKernels(string? language)
    {
        var all = KernelSpecs.Find();
        return language is null ? all.Count : all.Count(spec => spec.Language == language);
    }

    string INotebookTestSurface.KernelNamesList() => string.Join(", ", KernelSpecs.Find().Select(spec => spec.Name));

    string INotebookTestSurface.CreateNotebookJson(IEnumerable<(string Kind, string Source, string? StreamStdout)> cells, bool withPythonKernelSpec)
    {
        var model = new Notebook();
        foreach (var (kind, source, streamStdout) in cells)
        {
            var cell = new NotebookCell
            {
                Kind = kind switch { "markdown" => CellKind.Markdown, "raw" => CellKind.Raw, _ => CellKind.Code },
                Source = source
            };
            if (streamStdout is not null)
                cell.Outputs.Add(new JsonObject { ["output_type"] = "stream", ["name"] = "stdout", ["text"] = streamStdout });
            model.Cells.Add(cell);
        }
        if (withPythonKernelSpec)
            model.Metadata["kernelspec"] = new JsonObject { ["display_name"] = "Python 3 (ipykernel)", ["language"] = "python", ["name"] = "python3" };
        return NotebookFile.Write(model);
    }

    string INotebookTestSurface.EmptyNotebookJson() => NotebookFile.Write(Notebook.Empty());

    int INotebookTestSurface.ReadNotebookCellCount(string json) => NotebookFile.Read(json).Cells.Count;

    void INotebookTestSurface.EnsureLoaded(HexDocument doc) => NotebookOf(doc);

    void INotebookTestSurface.PressInputRail(int cellIndex)
    {
        if (cellIndex >= 0 && cellIndex < cellViews.Count)
            cellViews[cellIndex].InputRail?.Pressed?.Invoke();
    }

    bool INotebookTestSurface.IsCellJupyterHidden(int cellIndex, string key) =>
        cellIndex >= 0 && cellIndex < cellViews.Count
        && cellViews[cellIndex].Cell.Metadata["jupyter"]?[key]?.GetValue<bool>() == true;

    bool INotebookTestSurface.HasCellMetadata(int cellIndex, string key) =>
        cellIndex >= 0 && cellIndex < cellViews.Count && cellViews[cellIndex].Cell.Metadata[key] is not null;

    bool INotebookTestSurface.RunProgressVisible => notebookViewBuilt && runProgress.Visible;
    string INotebookTestSurface.RunProgressText => notebookViewBuilt ? runProgress.Text : string.Empty;
    bool INotebookTestSurface.InterruptButtonEnabled => notebookViewBuilt && interruptButton.Enabled;
    System.Numerics.Vector4 INotebookTestSurface.AccentColorNow => NotebookLookNow().Accent;
    float INotebookTestSurface.PictureDensity(bool zoomed) => PictureDensity(zoomed);

    bool INotebookTestSurface.AllCellOutputsContain(string needle) =>
        notebookShown is not null && notebookShown.Model.Cells.SelectMany(cell => cell.Outputs)
            .Any(output => NotebookFile.Text(output["text"]).Contains(needle, StringComparison.Ordinal));

    bool INotebookTestSurface.AnyCellHasErrorOutput() =>
        notebookShown is not null && notebookShown.Model.Cells.SelectMany(cell => cell.Outputs)
            .Any(output => output["output_type"]?.GetValue<string>() == "error");

    bool INotebookTestSurface.AnyCellOutputHasKey(int cellIndex, string key) =>
        notebookShown is not null && cellIndex >= 0 && cellIndex < notebookShown.Model.Cells.Count
        && notebookShown.Model.Cells[cellIndex].Outputs.Any(output => output[key] is not null);

    bool INotebookTestSurface.IsNotebookTracked(HexDocument doc) => notebooks.ContainsKey(doc);

    bool INotebookTestSurface.SavedFileMatches(string path, int? cellCount, string? kernelName, bool? hasPngInCell2, bool? hasSvgAny)
    {
        Notebook saved = NotebookFile.Read(File.ReadAllText(path));
        if (cellCount is { } count && saved.Cells.Count != count) return false;
        if (kernelName is { } kn && saved.KernelName != kn) return false;
        if (hasPngInCell2 == true && (saved.Cells.Count <= 2 || !saved.Cells[2].Outputs.Any(o => o["data"]?["image/png"] is not null))) return false;
        if (hasSvgAny == true && !saved.Cells.SelectMany(c => c.Outputs).Any(o => o["data"]?["image/svg+xml"] is not null)) return false;
        return true;
    }

    int INotebookTestSurface.TotalPictureCollectionsCount => cellPictures.Count + markdownPictures.Count;

    NotebookPicture? INotebookTestSurface.AddCanceledSvgRender(int cellIndex, ManualResetEventSlim started, ManualResetEventSlim release)
    {
        if (cellIndex < 0 || cellIndex >= cellViews.Count) return null;
        var pictures = cellPictures[cellViews[cellIndex]];
        NotebookPicture? canceled = RenderedPicture(JsonValue.Create("cancel-test")!, density =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return GraphicsRender.Svg("<svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'/>", density);
        }, pictures, zoomed: true);
        if (canceled is not null)
            cellViews[cellIndex].Outputs.Add(canceled);
        return canceled;
    }

    void INotebookTestSurface.AddEngineeringAttachmentAndBrokenCells()
    {
        if (notebookShown is null) return;
        var attachment = new NotebookCell { Kind = CellKind.Markdown, Source = "![beam](attachment:beam.svg)" };
        attachment.Rest["attachments"] = new JsonObject
        {
            ["beam.svg"] = new JsonObject { ["image/svg+xml"] = "<svg xmlns='http://www.w3.org/2000/svg' width='80' height='30'><rect width='80' height='30' fill='blue'/></svg>" }
        };
        var broken = new NotebookCell { Kind = CellKind.Code };
        broken.Outputs.Add(new JsonObject
        {
            ["output_type"] = "display_data",
            ["data"] = new JsonObject { ["image/svg+xml"] = "<broken", ["text/plain"] = "Readable fallback" }
        });
        notebookShown.Model.Cells.Add(attachment);
        notebookShown.Model.Cells.Add(broken);
        notebookShown.Remake = true;
    }

    string? INotebookTestSurface.SaveFirstSvgOutput()
    {
        if (notebookShown is null) return null;
        if (notebookShown.Model.Cells.SelectMany(c => c.Outputs).Select(o => o["data"]?["image/svg+xml"]).FirstOrDefault(svg => svg is not null) is { } svg)
        {
            string text = NotebookFile.Text(svg);
            SaveOutputImage("image/svg+xml", svg);
            return text;
        }
        return null;
    }

    bool INotebookTestSurface.HasOutputStripSayingError(int cellIndex, string needle, System.Numerics.Vector4 errorColor) =>
        cellIndex >= 0 && cellIndex < cellViews.Count
        && cellViews[cellIndex].Outputs.Children.OfType<NotebookOutputStrip>().FirstOrDefault() is { } header
        && header.Said.Text.Contains(needle, StringComparison.Ordinal)
        && header.Said.Color == errorColor;

    void INotebookTestSurface.AddAndExportCell(string source, string title, string target)
    {
        if (notebookShown is null) return;
        notebookShown.Model.Cells.Add(new NotebookCell { Kind = CellKind.Code, Source = source });
        NotebookChanged(notebookShown, now: true);
        BeginHtmlExport(notebookShown, title, target);
    }

    void INotebookTestSurface.UpdateLastCellAndExport(string source, string title, string target)
    {
        if (notebookShown is null || notebookShown.Model.Cells.Count == 0) return;
        notebookShown.Model.Cells[^1].Source = source;
        NotebookChanged(notebookShown, now: true);
        BeginHtmlExport(notebookShown, title, target);
    }

    bool INotebookTestSurface.LastCellFailed() =>
        notebookShown is not null && notebookShown.Model.Cells.Count > 0
        && notebookShown.Model.Cells[^1].Outputs.Any(o => o["output_type"]?.GetValue<string>() == "error");

    bool INotebookTestSurface.LastCellSucceededWithStdout(string expectedTrimmed) =>
        notebookShown is not null && notebookShown.Model.Cells.Count > 0
        && notebookShown.Model.Cells[^1] is { } last
        && notebookShown.Run.Succeeded(last)
        && last.Outputs.Any(o => o["text"]?.GetValue<string>()?.Trim() == expectedTrimmed);

    string INotebookTestSurface.PrepareSlowCellAndExport(string title, string target)
    {
        NotebookCell slow = notebookShown!.Model.Cells.First(c => c.Kind == CellKind.Code);
        string orig = slow.Source;
        slow.Source = "import time; time.sleep(10)";
        NotebookChanged(notebookShown, now: true);
        BeginHtmlExport(notebookShown, title, target);
        return orig;
    }

    bool INotebookTestSurface.IsFirstCodeCellQueued =>
        notebookShown is not null
        && notebookShown.Model.Cells.FirstOrDefault(c => c.Kind == CellKind.Code) is { } first
        && notebookShown.Run.IsQueued(first);

    void INotebookTestSurface.MutateFirstCodeCell(string source)
    {
        if (notebookShown?.Model.Cells.FirstOrDefault(c => c.Kind == CellKind.Code) is { } first)
            first.Source = source;
    }

    void INotebookTestSurface.RestoreFirstCodeCellAndExport(string originalSource, string title, string target, string suffixDuringExport)
    {
        if (notebookShown?.Model.Cells.FirstOrDefault(c => c.Kind == CellKind.Code) is not { } first) return;
        first.Source = originalSource;
        NotebookChanged(notebookShown, now: true);
        BeginHtmlExport(notebookShown, title, target);
        first.Source += suffixDuringExport;
    }
}
