using System.Text;
using System.Text.Json.Nodes;

using Hex.Core.Notebooks;
using Hex.Dawn;

namespace Hex.Module.Notebooks;

// MCP tools for Jupyter notebooks (hex_notebook, hex_notebook_edit, hex_notebook_run, hex_notebook_kernel, hex_notebook_new).
internal sealed partial class NotebookController
{
    private const int MCP_MOST_OUTPUT = 20_000;
    private const float MCP_RUN_PATIENCE = 600.0f;

    public bool TryHandleMcpTool(string toolName, JsonObject arguments, out IEnumerable<McpToolResult?> result)
    {
        switch (toolName)
        {
            case "hex_notebook":
                result = NotebookCells(arguments);
                return true;
            case "hex_notebook_edit":
                result = NotebookEdit(arguments);
                return true;
            case "hex_notebook_run":
                result = NotebookRun(arguments);
                return true;
            case "hex_notebook_kernel":
                result = NotebookKernel(arguments);
                return true;
            case "hex_notebook_new":
                result = NotebookNew(arguments);
                return true;
            default:
                result = Array.Empty<McpToolResult?>();
                return false;
        }
    }

    private HexNotebook? McpNotebook(out string? why)
    {
        why = null;
        if (!IsNotebook(document))
        {
            why = "The file on screen isn't a Jupyter notebook, open one with hex_open.";
            return null;
        }

        if (document.View != HexView.Notebook)
            SwitchView(HexView.Notebook);
        HexNotebook notebook = NotebookOf(document);
        if (notebook.Unreadable is { } broken)
            why = $"The notebook's JSON can't be read, {broken}";
        return why is null ? notebook : null;
    }

    private static List<int> McpCells(string? named, int count)
    {
        var cells = new List<int>();
        if (string.IsNullOrWhiteSpace(named) || named.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            return [.. Enumerable.Range(0, count)];

        foreach (string part in named.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] ends = part.Split('-', 2, StringSplitOptions.TrimEntries);
            if (!int.TryParse(ends[0], out int from))
                continue;
            int to = ends.Length > 1 && int.TryParse(ends[1], out int last) ? last : from;
            for (int cell = from; cell <= to; cell++)
            {
                if (cell >= 1 && cell <= count && !cells.Contains(cell - 1))
                    cells.Add(cell - 1);
            }
        }

        return cells;
    }

    private static void McpCell(StringBuilder said, NotebookCell cell, int index, bool outputs)
    {
        string kind = cell.Kind.ToString().ToLowerInvariant();
        said.Append($"## Cell {index + 1}, {kind}{(cell.ExecutionCount is { } count ? $", run {count}" : string.Empty)}\n");
        said.Append(cell.Source.Length > 0 ? cell.Source : "(empty)");
        said.Append('\n');
        if (!outputs || cell.Outputs.Count == 0)
            return;

        said.Append("Outputs:\n");
        foreach (JsonObject output in cell.Outputs)
            said.Append(McpOutput(output)).Append('\n');
    }

    private static string McpOutput(JsonObject output)
    {
        string text = (output["output_type"]?.GetValue<string>() ?? string.Empty) switch
        {
            "stream" => NotebookFile.Text(output["text"]),
            "error" => output["traceback"] is JsonArray lines ? string.Join('\n', lines.Select(line => line?.GetValue<string>() ?? string.Empty)) : $"{output["ename"]}: {output["evalue"]}",
            _ when output["data"] is JsonObject data => data["image/png"] is not null || data["image/jpeg"] is not null
                ? $"[a picture{(data["text/plain"] is { } plain ? ", " + NotebookFile.Text(plain) : string.Empty)}]"
                : data["text/markdown"] is { } markdown ? NotebookFile.Text(markdown)
                : data["text/plain"] is { } said ? NotebookFile.Text(said)
                : $"[{string.Join(", ", data.Select(pair => pair.Key))}]",
            _ => string.Empty
        };

        text = AnsiText.Read(text).Text.TrimEnd('\n');
        return text.Length > MCP_MOST_OUTPUT ? text[..MCP_MOST_OUTPUT] + "\n(cut short)" : text;
    }

    private IEnumerable<McpToolResult?> McpNotebookAt(JsonObject arguments)
    {
        if (arguments.String("path") is not { Length: > 0 } asked)
            yield break;

        string path = host.McpPath(asked);
        if (document.Path is { } shown && PlatformPaths.Same(Path.GetFullPath(shown), path))
            yield break;

        if (!File.Exists(path))
        {
            yield return McpToolResult.Error($"There's no notebook at {path}, hex_notebook_new makes one.");
            yield break;
        }

        if (!Open(path))
        {
            yield return McpToolResult.Error($"Hex couldn't open {path}, the status bar says \"{host.StatusBarMessage}\".");
            yield break;
        }

        yield return null;
        yield return null;
    }

    private IEnumerable<McpToolResult?> NotebookNew(JsonObject arguments)
    {
        string path = host.McpPath(arguments.String("path") ?? string.Empty);
        if (!IsNotebookFile(path))
            path += ".ipynb";

        bool made = false;
        if (!File.Exists(path))
        {
            Notebook notebook = Notebook.Empty();
            string language = arguments.String("language") is { Length: > 0 } said ? said : "python";
            List<string> folders = [Path.GetDirectoryName(Path.GetFullPath(path))!, .. Context.Workspace.Folders];
            if (KernelSpecs.For(KernelSpecs.Find(folders), null, language) is { } spec)
                notebook.UseKernel(spec, []);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, NotebookFile.Write(notebook));
            made = true;
        }

        if (!Open(path))
        {
            yield return McpToolResult.Error($"Hex couldn't open {path}, the status bar says \"{host.StatusBarMessage}\".");
            yield break;
        }

        yield return null;
        yield return null;
        yield return McpToolResult.Text($"{(made ? "Made" : "There was already")} {path}, open now. hex_notebook_edit writes its cells, hex_notebook_run runs them.");
    }

    private IEnumerable<McpToolResult?> NotebookCells(JsonObject arguments)
    {
        foreach (McpToolResult? opening in McpNotebookAt(arguments))
        {
            yield return opening;
            if (opening is not null)
                yield break;
        }

        if (McpNotebook(out string? why) is not { } notebook)
        {
            yield return McpToolResult.Error(why!);
            yield break;
        }

        bool outputs = arguments.Flag("outputs", fallback: true);
        string where = document.Path ?? $"{document.Name} (not saved yet)";
        var said = new StringBuilder($"{where}{(document.Modified ? " (modified)" : string.Empty)}, {notebook.Model.Cells.Count} cells, kernel {KernelStatus(notebook)}.\n\n");
        foreach (int index in McpCells(arguments.String("cells"), notebook.Model.Cells.Count))
            McpCell(said, notebook.Model.Cells[index], index, outputs);
        yield return McpToolResult.Text(said.ToString());
    }

    private IEnumerable<McpToolResult?> NotebookEdit(JsonObject arguments)
    {
        foreach (McpToolResult? opening in McpNotebookAt(arguments))
        {
            yield return opening;
            if (opening is not null)
                yield break;
        }

        if (McpNotebook(out string? why) is not { } notebook)
        {
            yield return McpToolResult.Error(why!);
            yield break;
        }

        List<NotebookCell> cells = notebook.Model.Cells;
        int index = (arguments.Integer("cell") ?? 0) - 1;
        CellKind kind = arguments.String("kind") switch { "markdown" => CellKind.Markdown, "raw" => CellKind.Raw, _ => CellKind.Code };
        string action = arguments.String("action") ?? string.Empty;
        bool there = index >= 0 && index < cells.Count;

        switch (action)
        {
            case "set" when there:
                cells[index].Source = arguments.String("source") ?? string.Empty;
                notebook.Waiting.Remove(cells[index]);
                if (notebook.Run.IsQueued(cells[index]))
                    notebook.Run.DropCell(cells[index]);
                break;
            case "insert" when index >= 0:
                index = Math.Min(index, cells.Count);
                cells.Insert(index, new NotebookCell { Kind = kind, Source = arguments.String("source") ?? string.Empty });
                break;
            case "delete" when there:
                NotebookCell removed = cells[index];
                notebook.Waiting.Remove(removed);
                notebook.Run.DropCell(removed);
                cells.RemoveAt(index);
                if (cells.Count == 0)
                    cells.Add(new NotebookCell { Kind = CellKind.Code });
                index = Math.Min(index, cells.Count - 1);
                break;
            case "kind" when there:
                cells[index].Kind = kind;
                if (kind != CellKind.Code)
                {
                    notebook.Waiting.Remove(cells[index]);
                    notebook.Run.DropCell(cells[index]);
                    cells[index].ExecutionCount = null;
                }
                break;
            default:
                yield return McpToolResult.Error($"There's no cell {index + 1} to {action}, the notebook has {cells.Count}.");
                yield break;
        }

        if (notebook.Waiting.Count == 0 && notebook.Run.Queued.Count == 0)
            notebook.RunTotal = 0;

        notebook.Selected = Math.Clamp(index, 0, cells.Count - 1);
        notebook.Editing = false;
        notebook.Remake = true;
        NotebookChanged(notebook, now: true);
        yield return null;

        var said = new StringBuilder($"Done, the notebook has {cells.Count} cells.\n\n");
        if (action != "delete")
            McpCell(said, cells[index], index, outputs: false);
        yield return McpToolResult.Text(said.ToString());
    }

    private IEnumerable<McpToolResult?> NotebookRun(JsonObject arguments)
    {
        foreach (McpToolResult? opening in McpNotebookAt(arguments))
        {
            yield return opening;
            if (opening is not null)
                yield break;
        }

        if (McpNotebook(out string? why) is not { } notebook)
        {
            yield return McpToolResult.Error(why!);
            yield break;
        }

        List<int> picked = McpCells(arguments.String("cells"), notebook.Model.Cells.Count);
        var cells = picked.Select(index => notebook.Model.Cells[index]).Where(cell => cell.Kind == CellKind.Code).ToList();
        if (cells.Count == 0)
        {
            yield return McpToolResult.Error("None of those are code cells.");
            yield break;
        }

        lastKernelError = null;
        RunCells(notebook, cells);
        float patience = Math.Clamp((float)(arguments.Number("timeout") ?? 120.0), 1.0f, MCP_RUN_PATIENCE);
        long until = System.Environment.TickCount64 + (long)(patience * 1000.0f);
        while ((notebook.Starting || notebook.Waiting.Count > 0 || cells.Any(notebook.Run.IsQueued)) && System.Environment.TickCount64 < until)
            yield return null;

        bool finished = !notebook.Starting && notebook.Waiting.Count == 0 && !cells.Any(notebook.Run.IsQueued);
        if (notebook.Kernel is null or { State: KernelState.Dead })
        {
            string error = lastKernelError
                ?? (!string.IsNullOrWhiteSpace(host.StatusBarMessage) ? host.StatusBarMessage : "No kernel came up to run them in, see hex_problems or the status bar.");
            yield return McpToolResult.Error(error);
            yield break;
        }

        var said = new StringBuilder(finished ? "Ran them.\n\n" : $"Still running after {patience:0} seconds, what they came to so far.\n\n");
        foreach (int index in picked)
            McpCell(said, notebook.Model.Cells[index], index, outputs: true);
        yield return McpToolResult.Text(said.ToString());
    }

    private IEnumerable<McpToolResult?> NotebookKernel(JsonObject arguments)
    {
        foreach (McpToolResult? opening in McpNotebookAt(arguments))
        {
            yield return opening;
            if (opening is not null)
                yield break;
        }

        if (McpNotebook(out string? why) is not { } notebook)
        {
            yield return McpToolResult.Error(why!);
            yield break;
        }

        switch (arguments.String("action"))
        {
            case "interrupt":
                InterruptKernel(notebook);
                break;
            case "restart":
                RestartKernel(notebook);
                while (notebook.Starting)
                    yield return null;
                break;
            case "shutdown":
                StopKernel(notebook);
                break;
            default:
                yield return McpToolResult.Error("The action is interrupt, restart or shutdown.");
                yield break;
        }

        yield return null;
        yield return McpToolResult.Text($"The kernel is {KernelStatus(notebook)}.");
    }
}
