using System.Text;
using System.Text.Json.Nodes;

namespace Hex.Core.Notebooks;

/// <summary>The code of a cell asking for something typed (input(), getpass()), and what it said asking.</summary>
internal sealed record NotebookInput(NotebookCell Cell, string Prompt, bool Password, JupyterMessage Request);

/// <summary>
/// What a kernel says as cells run, made into the cells' outputs the way Jupyter does. Each cell sent is remembered by the
/// id of its execute_request, so what comes back (on iopub and the reply on shell) goes to the cell it's about. Streams
/// run on into the last stream of the same name, a carriage return taking the line back to its start (a progress bar
/// drawn over itself), a display with an id can be updated in place later from any cell, and clear_output clears the
/// cell now or, told to wait, as the next output comes.
/// </summary>
internal sealed class NotebookRun
{
    private readonly Dictionary<string, NotebookCell> sent = [];
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<NotebookCell, ExecutionOutcome> outcomes = new();
    private sealed record ExecutionOutcome(string Status);

    public bool Succeeded(NotebookCell cell) => !IsQueued(cell) && outcomes.TryGetValue(cell, out var outcome) && outcome.Status == "ok";

    /// <summary>Whether the cell's last run ended in an error (an exception, an interrupt), false while it runs or never ran.</summary>
    public bool Failed(NotebookCell cell) => !IsQueued(cell) && outcomes.TryGetValue(cell, out var outcome) && outcome.Status is "error" or "aborted";

    // When the kernel started on a cell (its execute_input) and how long the run took once it finished, in milliseconds of
    // Environment.TickCount64, for the time under each cell's count. Kept with the cell, not written into the file
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<NotebookCell, Timing> timings = new();
    private sealed class Timing
    {
        public long Started;
        public long Took = -1;
    }

    /// <summary>When the kernel started running the cell, null while it waits its turn, has finished or never ran.</summary>
    public long? RunningSince(NotebookCell cell) => timings.TryGetValue(cell, out Timing? timing) && timing.Took < 0 && IsQueued(cell) ? timing.Started : null;

    /// <summary>How long the cell's last run took in milliseconds, null while it runs or when it hasn't run since it was opened.</summary>
    public long? Took(NotebookCell cell) => timings.TryGetValue(cell, out Timing? timing) && timing.Took >= 0 ? timing.Took : null;
    private readonly Dictionary<string, List<JsonObject>> displays = [];
    private readonly HashSet<NotebookCell> clearing = [];
    private readonly HashSet<string> replied = [], idle = [], errored = [];
    private readonly Dictionary<string, JsonObject> fallbackErrors = [];
    private readonly Queue<string> completed = [];
    private readonly Dictionary<JsonObject, NotebookCell> owners = [];

    /// <summary>Monotonic counter incremented when queued/running/input state changes.</summary>
    public int StateRevision { get; private set; }

    /// <summary>The cells sent and not finished, in the order they were sent.</summary>
    public List<NotebookCell> Queued { get; } = [];

    /// <summary>The code asking for something typed, null while nothing is.</summary>
    public NotebookInput? Input { get; private set; }

    /// <summary>A cell sent to run, as the request it went as. Its outputs go, they're about to be made again.</summary>
    public void Sent(NotebookCell cell, string requestId)
    {
        RemoveSentEntries(cell);
        outcomes.Remove(cell);
        timings.Remove(cell);
        sent[requestId] = cell;
        Queued.Remove(cell);
        Queued.Add(cell);
        ClearOutputs(cell);
        clearing.Remove(cell);
        cell.ExecutionCount = null;
        StateRevision++;
    }

    /// <summary>Whether a cell's waiting to run or running.</summary>
    public bool IsQueued(NotebookCell cell) => Queued.Contains(cell);

    /// <summary>Removes a cell from active run tracking, clearing its outputs, pending input, and queued state.</summary>
    public void DropCell(NotebookCell cell)
    {
        RemoveSentEntries(cell);
        Queued.Remove(cell);
        outcomes.Remove(cell);
        timings.Remove(cell);
        if (Input?.Cell == cell)
            Input = null;
        ClearOutputs(cell);
        StateRevision++;
    }

    private void RemoveSentEntries(NotebookCell cell)
    {
        foreach (string old in sent.Where(pair => pair.Value == cell).Select(pair => pair.Key).ToList())
        {
            sent.Remove(old);
            replied.Remove(old);
            idle.Remove(old);
            errored.Remove(old);
            fallbackErrors.Remove(old);
        }
    }

    /// <summary>Everything forgotten (the kernel restarted or went), nothing's running any more.</summary>
    public void Forget()
    {
        sent.Clear();
        outcomes.Clear();
        Queued.Clear();
        clearing.Clear();
        displays.Clear();
        owners.Clear();
        replied.Clear();
        idle.Clear();
        errored.Clear();
        fallbackErrors.Clear();
        completed.Clear();
        Input = null;
        StateRevision++;
    }

    /// <summary>The input asked for answered, it's no longer asked.</summary>
    public void Answered()
    {
        if (Input is null)
            return;
        Input = null;
        StateRevision++;
    }

    /// <summary>Takes in one thing the kernel said, and says which cell's outputs it changed, null for none.</summary>
    public NotebookCell? Take(KernelEvent said)
    {
        JupyterMessage message = said.Message;
        JsonObject content = message.Content;
        if (message.Type == "status" && content["execution_state"]?.GetValue<string>() == "dead")
        {
            AbortOnDeath();
            return null;
        }

        string id = message.ParentId;
        if (!sent.TryGetValue(id, out NotebookCell? cell))
        {
            if (message.Type == "update_display_data")
                return Update(message);

            if (id.Length == 0 && ActiveExecution() is { } active)
            {
                if (message.Type is "execute_reply" or "stream" or "error" or "display_data" or "execute_result" or "clear_output" or "input_request")
                    (id, cell) = active;
                else
                    return null;
            }
            else
            {
                return null;
            }
        }

        switch (message.Type)
        {
            case "execute_input":
                FinishEarlierQueued(cell);
                cell.ExecutionCount = Count(content);
                timings.AddOrUpdate(cell, new Timing { Started = Environment.TickCount64 });
                StateRevision++;
                return cell;

            case "stream":
                Clear(cell);
                Stream(cell, content["name"]?.GetValue<string>() ?? "stdout", content["text"]?.GetValue<string>() ?? string.Empty);
                return cell;

            case "display_data":
            case "execute_result":
            {
                Clear(cell);
                var output = new JsonObject
                {
                    ["output_type"] = message.Type,
                    ["data"] = content["data"]?.DeepClone() ?? new JsonObject(),
                    ["metadata"] = content["metadata"]?.DeepClone() ?? new JsonObject()
                };
                if (message.Type == "execute_result")
                    output["execution_count"] = Count(content);
                cell.Outputs.Add(output);
                cell.OutputsRevision++;
                owners[output] = cell;

                if (content["transient"]?["display_id"]?.GetValue<string>() is { Length: > 0 } displayId)
                {
                    if (!displays.TryGetValue(displayId, out var shown))
                        displays[displayId] = shown = [];
                    shown.Add(output);
                }
                return cell;
            }

            case "update_display_data":
                return Update(message) ?? cell;

            case "error":
            {
                if (id.Length > 0 && fallbackErrors.Remove(id, out JsonObject? fallback) && cell.Outputs.Contains(fallback))
                {
                    fallback["ename"] = content["ename"]?.GetValue<string>() ?? string.Empty;
                    fallback["evalue"] = content["evalue"]?.GetValue<string>() ?? string.Empty;
                    fallback["traceback"] = content["traceback"]?.DeepClone() ?? new JsonArray();
                    cell.OutputsRevision++;
                    return cell;
                }

                if (id.Length > 0 && !errored.Add(id))
                    return cell;

                Clear(cell);
                cell.Outputs.Add(new JsonObject
                {
                    ["output_type"] = "error",
                    ["ename"] = content["ename"]?.GetValue<string>() ?? string.Empty,
                    ["evalue"] = content["evalue"]?.GetValue<string>() ?? string.Empty,
                    ["traceback"] = content["traceback"]?.DeepClone() ?? new JsonArray()
                });
                cell.OutputsRevision++;
                return cell;
            }

            case "clear_output":
                if (content["wait"]?.GetValue<bool>() == true)
                    clearing.Add(cell);
                else
                {
                    clearing.Remove(cell);
                    ClearOutputs(cell);
                }
                return cell;

            case "input_request":
                Input = new NotebookInput(cell, content["prompt"]?.GetValue<string>() ?? string.Empty, content["password"]?.GetValue<bool>() == true, message);
                StateRevision++;
                return cell;

            case "execute_reply":
                FinishEarlierQueued(cell);
                outcomes.AddOrUpdate(cell, new(content["status"]?.GetValue<string>() ?? "unknown"));
                if (Count(content) is { } count)
                    cell.ExecutionCount = count;
                if (Input?.Cell == cell)
                    Input = null;
                if (id.Length > 0)
                {
                    replied.Add(id);
                    if (content["status"]?.GetValue<string>() == "aborted")
                        idle.Add(id);
                    Finish(id, cell);
                }
                else
                {
                    FinishWithoutId(cell);
                }

                // An error the reply says that iopub didn't (a kernel that only says it in its reply)
                if (content["status"]?.GetValue<string>() == "error"
                    && (id.Length == 0 || errored.Add(id))
                    && !cell.Outputs.Any(output => output["output_type"]?.GetValue<string>() == "error"))
                {
                    var fallback = new JsonObject
                    {
                        ["output_type"] = "error",
                        ["ename"] = content["ename"]?.GetValue<string>() ?? "Error",
                        ["evalue"] = content["evalue"]?.GetValue<string>() ?? string.Empty,
                        ["traceback"] = content["traceback"]?.DeepClone() ?? new JsonArray()
                    };
                    cell.Outputs.Add(fallback);
                    if (id.Length > 0)
                        fallbackErrors[id] = fallback;
                    cell.OutputsRevision++;
                }
                StateRevision++;
                return cell;

            case "status":
                if (content["execution_state"]?.GetValue<string>() == "idle")
                {
                    if (id.Length > 0)
                    {
                        idle.Add(id);
                        Finish(id, cell);
                    }
                    StateRevision++;
                    return cell;
                }
                break;
        }

        return null;
    }

    private (string Id, NotebookCell Cell)? ActiveExecution()
    {
        if (Queued.Count == 0)
            return null;

        NotebookCell? target = Queued.FirstOrDefault(cell => timings.TryGetValue(cell, out Timing? timing) && timing.Took < 0)
            ?? (Queued.Count == 1 ? Queued[0] : null);
        if (target is null)
            return null;

        foreach (var (requestId, cell) in sent)
        {
            if (ReferenceEquals(cell, target))
                return (requestId, target);
        }

        return null;
    }

    private void FinishEarlierQueued(NotebookCell current)
    {
        int index = Queued.IndexOf(current);
        if (index <= 0)
            return;

        for (int i = index - 1; i >= 0; i--)
        {
            NotebookCell earlier = Queued[i];
            if (!outcomes.TryGetValue(earlier, out _))
                outcomes.AddOrUpdate(earlier, new("aborted"));
            FinishWithoutId(earlier);
        }
    }

    private void FinishWithoutId(NotebookCell cell)
    {
        if (timings.TryGetValue(cell, out Timing? timing) && timing.Took < 0)
            timing.Took = Math.Max(0, Environment.TickCount64 - timing.Started);
        Queued.Remove(cell);
        RemoveSentEntries(cell);
    }

    private void AbortOnDeath()
    {
        foreach (NotebookCell cell in Queued)
        {
            if (!outcomes.TryGetValue(cell, out _))
                outcomes.AddOrUpdate(cell, new("aborted"));
            if (timings.TryGetValue(cell, out Timing? timing) && timing.Took < 0)
                timing.Took = Math.Max(0, Environment.TickCount64 - timing.Started);
        }

        sent.Clear();
        Queued.Clear();
        clearing.Clear();
        displays.Clear();
        owners.Clear();
        replied.Clear();
        idle.Clear();
        errored.Clear();
        fallbackErrors.Clear();
        completed.Clear();
        Input = null;
        StateRevision++;
    }

    // Helper method for clear_output(wait=True), the clearing done as the next output comes
    private void Clear(NotebookCell cell)
    {
        if (clearing.Remove(cell))
            ClearOutputs(cell);
    }

    public void ClearOutputs(NotebookCell cell)
    {
        clearing.Remove(cell);
        foreach (JsonObject output in cell.Outputs)
            owners.Remove(output);
        foreach (string id in displays.Keys.ToList())
        {
            displays[id].RemoveAll(output => !owners.ContainsKey(output));
            if (displays[id].Count == 0) displays.Remove(id);
        }
        if (cell.Outputs.Count > 0)
            cell.OutputsRevision++;
        cell.Outputs.Clear();
    }

    private void Finish(string id, NotebookCell cell)
    {
        if (!replied.Contains(id) || !idle.Contains(id)) return;
        if (timings.TryGetValue(cell, out Timing? timing) && timing.Took < 0)
            timing.Took = Math.Max(0, Environment.TickCount64 - timing.Started);
        Queued.Remove(cell);
        replied.Remove(id);
        idle.Remove(id);
        completed.Enqueue(id);
        // Retain recent parent IDs for asynchronous output after execution, without unbounded execution history.
        while (completed.Count > 256)
        {
            string old = completed.Dequeue();
            sent.Remove(old);
            replied.Remove(old);
            idle.Remove(old);
            errored.Remove(old);
            fallbackErrors.Remove(old);
        }
    }

    private static int? Count(JsonObject content) =>
        content["execution_count"] is JsonValue value && value.TryGetValue(out int count) ? count : null;

    // Helper method for update_display_data, every output shown with that id given what it says now, in place
    private NotebookCell? Update(JupyterMessage message)
    {
        if (message.Content["transient"]?["display_id"]?.GetValue<string>() is not { Length: > 0 } id || !displays.TryGetValue(id, out var shown))
            return null;

        NotebookCell? firstOwner = null;
        foreach (JsonObject output in shown)
        {
            output["data"] = message.Content["data"]?.DeepClone() ?? new JsonObject();
            output["metadata"] = message.Content["metadata"]?.DeepClone() ?? new JsonObject();
            if (owners.TryGetValue(output, out NotebookCell? owningCell))
            {
                owningCell.OutputsRevision++;
                firstOwner ??= owningCell;
            }
        }

        // Which cell doesn't matter much to whoever's drawing, they're all drawn again from their outputs
        return firstOwner;
    }

    // Helper method to run a stream on, into the last output when that's the same stream
    private static void Stream(NotebookCell cell, string name, string text)
    {
        if (cell.Outputs.Count > 0 && cell.Outputs[^1] is { } last && last["output_type"]?.GetValue<string>() == "stream" && last["name"]?.GetValue<string>() == name)
        {
            last["text"] = Carried(last["text"]?.GetValue<string>() ?? string.Empty, text);
            cell.OutputsRevision++;
            return;
        }

        cell.Outputs.Add(new JsonObject { ["output_type"] = "stream", ["name"] = name, ["text"] = Carried(string.Empty, text) });
        cell.OutputsRevision++;
    }

    /// <summary>
    /// Text written after text the way Jupyter shows it. A carriage return on a line has the line be only what comes after
    /// it (tqdm draws its bar over itself so), one at the very end is kept for the next text to write over, and a backspace
    /// takes off the character before it.
    /// </summary>
    public static string Carried(string was, string more)
    {
        if (was.IndexOf('\r') < 0 && was.IndexOf('\b') < 0 && more.IndexOf('\r') < 0 && more.IndexOf('\b') < 0)
        {
            if (more.Length == 0) return was;
            if (was.Length == 0) return more;
            return string.Concat(was, more);
        }

        var made = new StringBuilder(was.Length + more.Length);
        int lineStart = 0;
        bool pendingCr = false;

        void Feed(ReadOnlySpan<char> span)
        {
            for (int i = 0; i < span.Length; i++)
            {
                char c = span[i];
                if (pendingCr)
                {
                    if (c == '\n')
                    {
                        pendingCr = false;
                        made.Append('\n');
                        lineStart = made.Length;
                        continue;
                    }
                    if (c == '\r')
                        continue;

                    pendingCr = false;
                    made.Length = lineStart;
                }

                if (c == '\r')
                    pendingCr = true;
                else if (c == '\n')
                {
                    made.Append('\n');
                    lineStart = made.Length;
                }
                else if (c == '\b')
                {
                    if (made.Length > lineStart)
                        made.Length--;
                }
                else
                {
                    made.Append(c);
                }
            }
        }

        int lastNewline = was.LastIndexOf('\n');
        if (lastNewline >= 0 && was.AsSpan(0, lastNewline + 1).IndexOfAny('\r', '\b') < 0)
        {
            made.Append(was, 0, lastNewline + 1);
            lineStart = lastNewline + 1;
            Feed(was.AsSpan(lastNewline + 1));
        }
        else
        {
            Feed(was);
        }

        Feed(more);
        if (pendingCr)
            made.Append('\r');
        return made.ToString();
    }
}
