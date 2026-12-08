namespace Hex.Dawn;

/// <summary>A single reversible editor transaction recorded by <see cref="HorizonUndoStack"/>.</summary>
internal sealed class HorizonUndoEntry
{
    public string Label { get; }
    public string? CoalesceKey { get; }
    public long TimestampTicks { get; set; }
    public Func<Task> UndoAsync { get; }
    public Func<Task> RedoAsync { get; set; }

    public HorizonUndoEntry(string label, Func<Task> undoAsync, Func<Task> redoAsync, string? coalesceKey = null, long timestampTicks = 0)
    {
        Label = label;
        UndoAsync = undoAsync;
        RedoAsync = redoAsync;
        CoalesceKey = coalesceKey;
        TimestampTicks = timestampTicks;
    }
}

/// <summary>
/// Bounded NativeAOT-safe async Undo/Redo transaction stack for the Horizon 2D game engine editor.
/// Supports coalescing rapid continuous drags or slider scrubs with the same <c>CoalesceKey</c>
/// within a configurable window into a single undo step.
/// </summary>
internal sealed class HorizonUndoStack
{
    public const int MAX_ENTRIES = 100;
    private static readonly long COALESCE_WINDOW_TICKS = (long)(0.8 * System.Diagnostics.Stopwatch.Frequency);

    private readonly List<HorizonUndoEntry> _undo = [];
    private readonly List<HorizonUndoEntry> _redo = [];
    private readonly Dictionary<long, long> _idRemap = [];
    private readonly Lock _gate = new();
    private readonly Action<Action>? _marshalToUi;
    private int _executing;

    public HorizonUndoStack(Action<Action>? marshalToUi = null)
    {
        _marshalToUi = marshalToUi;
    }

    public event Action? Changed;

    private void NotifyChanged()
    {
        Action? handler = Changed;
        if (handler is null)
            return;

        if (_marshalToUi is not null)
            _marshalToUi(handler);
        else
            handler();
    }

    /// <summary>Records an entity/component ID remap when redo re-spawns an object under a new runtime ID.</summary>
    public void RemapId(long oldId, long newId)
    {
        if (oldId <= 0 || newId <= 0 || oldId == newId)
            return;

        lock (_gate)
        {
            _idRemap[oldId] = newId;
            foreach (long key in _idRemap.Keys.ToArray())
            {
                if (_idRemap[key] == oldId)
                    _idRemap[key] = newId;
            }
        }
    }

    /// <summary>Resolves the latest live runtime ID for <paramref name="id"/> after any undo/redo respawns.</summary>
    public long ResolveId(long id)
    {
        if (id <= 0)
            return id;

        lock (_gate)
        {
            long current = id;
            for (int hops = 0; hops < 32 && _idRemap.TryGetValue(current, out long next) && next != current; hops++)
                current = next;
            return current;
        }
    }

    public bool CanUndo { get { lock (_gate) return _undo.Count > 0; } }
    public bool CanRedo { get { lock (_gate) return _redo.Count > 0; } }
    public int UndoCount { get { lock (_gate) return _undo.Count; } }
    public int RedoCount { get { lock (_gate) return _redo.Count; } }

    public string UndoLabel { get { lock (_gate) return _undo.Count > 0 ? _undo[^1].Label : string.Empty; } }
    public string RedoLabel { get { lock (_gate) return _redo.Count > 0 ? _redo[^1].Label : string.Empty; } }

    /// <summary>Records an undoable action. Coalesces into the top entry when <paramref name="coalesceKey"/> matches within 0.8s.</summary>
    public void Push(string label, Func<Task> undoAsync, Func<Task> redoAsync, string? coalesceKey = null)
    {
        if (Volatile.Read(ref _executing) != 0)
            return;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _redo.Clear();

            if (!string.IsNullOrEmpty(coalesceKey) && _undo.Count > 0)
            {
                HorizonUndoEntry top = _undo[^1];
                if (string.Equals(top.CoalesceKey, coalesceKey, StringComparison.Ordinal) &&
                    now - top.TimestampTicks <= COALESCE_WINDOW_TICKS)
                {
                    // Keep original UndoAsync (state before drag/scrub began), update RedoAsync to latest value
                    top.RedoAsync = redoAsync;
                    top.TimestampTicks = now;
                    return;
                }
            }

            _undo.Add(new HorizonUndoEntry(label, undoAsync, redoAsync, coalesceKey, now));
            if (_undo.Count > MAX_ENTRIES)
                _undo.RemoveAt(0);
        }

        NotifyChanged();
    }

    public async Task<bool> UndoAsync()
    {
        if (Interlocked.CompareExchange(ref _executing, 1, 0) != 0)
            return false;

        try
        {
            HorizonUndoEntry? entry;
            lock (_gate)
            {
                if (_undo.Count == 0) return false;
                entry = _undo[^1];
                _undo.RemoveAt(_undo.Count - 1);
                _redo.Add(entry);
            }

            await entry.UndoAsync().ConfigureAwait(false);
            NotifyChanged();
            return true;
        }
        finally
        {
            Interlocked.Exchange(ref _executing, 0);
        }
    }

    public async Task<bool> RedoAsync()
    {
        if (Interlocked.CompareExchange(ref _executing, 1, 0) != 0)
            return false;

        try
        {
            HorizonUndoEntry? entry;
            lock (_gate)
            {
                if (_redo.Count == 0) return false;
                entry = _redo[^1];
                _redo.RemoveAt(_redo.Count - 1);
                _undo.Add(entry);
            }

            await entry.RedoAsync().ConfigureAwait(false);
            NotifyChanged();
            return true;
        }
        finally
        {
            Interlocked.Exchange(ref _executing, 0);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _undo.Clear();
            _redo.Clear();
            _idRemap.Clear();
        }
        NotifyChanged();
    }
}
