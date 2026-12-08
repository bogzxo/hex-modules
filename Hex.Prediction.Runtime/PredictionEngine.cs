using System.Text;

namespace Hex.Core;

/// <summary>
/// The life of a prediction, with no thread or clock of its own. The editor's thread says a document was edited and
/// asks every tick; once the typing has paused for the debounce, a snapshot of the document is taken and a task off the
/// thread builds the prompt, looks in the cache, asks the provider and reads its answer, stopping as soon as the answer
/// is settled. The editor's thread takes the finished prediction, never one for a version the document has moved past.
/// One request at a time: a newer edit cancels the one in flight, which closes its connection.
/// </summary>
internal sealed partial class PredictionEngine(TimeProvider time)
{
    // Requests that fail in a row before they're only tried every half minute
    private const int FAILURES_TO_WAIT = 3;
    private static readonly TimeSpan retry = TimeSpan.FromSeconds(30);

    private readonly Lock gate = new();

    // The document being typed in, its version, and what's wanted of it; guarded by gate
    private object? document;
    private int version;
    private bool pending, immediate, dismissed, manual;
    private long editedAt;

    // Failures in a row and when the next try may be; guarded by gate
    private int failures;
    private long retryAt;

    // The request in flight, and the finished prediction waiting to be taken; flight and running guarded by gate
    private CancellationTokenSource? flight;
    private Task running = Task.CompletedTask;
    private PredictionResult? ready;

    // The provider made for the options it was made for
    private IPredictionProvider? provider;
    private PredictionOptions? providerFor;

    private int requests, cancelled;

    private CancellationTokenSource? preload;
    private Task preloadTask = Task.CompletedTask;
    private PredictionOptions? warmedFor;

    /// <summary>
    /// Set while an instruction edit (Ctrl+I) is being made: nothing is asked for beside it, the priority being instruction
    /// edit, then near the caret, then far.
    /// </summary>
    public bool InstructActive { get; set; }

    /// <summary>Whether the window has the user's attention; far questions are not asked while it hasn't. Asked on the editor's thread.</summary>
    public Func<bool> Active { get; set; } = static () => true;

    /// <summary>What the settings say, null when predictions are off; asked on the editor's thread.</summary>
    public Func<PredictionOptions?> Options { get; set; } = () => null;

    public bool ShortcutOnly
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            ShutDown();
            lock (gate)
            {
                immediate = false;
                SetStatus(PredictionStatus.Ok, "");
            }
        }
    }

    /// <summary>
    /// The document as it is, taken on the editor's thread when the debounce is over, null when nothing is to be asked
    /// for it now (the completion list open, text selected, the file excluded, the window not focused).
    /// </summary>
    public Func<object, PredictionSnapshot?> Snapshot { get; set; } = _ => null;

    /// <summary>The provider asked in place of the one the options make, for the tests.</summary>
    public IPredictionProvider? ProviderOverride { get; set; }

    /// <summary>The recent edits sent with each prompt; the glue notes accepted predictions and closed files here.</summary>
    public PredictionHistory History { get; } = new();

    /// <summary>The predictions already had, by the text round the caret.</summary>
    public PredictionCache Cache { get; } = new();

    /// <summary>How predictions stand, for the status bar.</summary>
    public PredictionStatus Status { get; private set; } = PredictionStatus.Off;

    /// <summary>The status in words: what went wrong, or where predictions come from.</summary>
    public string StatusText { get; private set; } = "";

    /// <summary>How long the last prediction took.</summary>
    public PredictionTiming LastTiming { get; private set; }

    /// <summary>Requests sent to the provider, the cache's answers not counted.</summary>
    public int Requests => Volatile.Read(ref requests);

    /// <summary>Requests cancelled because the document changed before they were answered.</summary>
    public int Cancelled => Volatile.Read(ref cancelled);

    /// <summary>The request in flight, or the last one, finished; for the tests to wait on.</summary>
    internal Task Running
    {
        get { lock (gate) return running; }
    }

    /// <summary>
    /// A document was edited (typing, not caret moves). Whatever was in flight or waiting for it is dropped and the
    /// debounce starts again, unless the edit typed through a prediction that's showing, which leaves it be. Allocates
    /// nothing.
    /// </summary>
    public void Edited(object document, int version, bool typedThrough = false)
    {
        lock (gate)
        {
            bool same = ReferenceEquals(this.document, document);
            this.document = document;
            this.version = version;
            dismissed = false;
            editedAt = time.GetTimestamp();
            immediate = false;
            manual = false;
            pending = !ShortcutOnly && !(typedThrough && same);
            // A keystroke ends the far questions: the ones in flight and the ones still to ask
            farQueue.Clear();
            farSnapshot = null;
            farNow = false;
            if (flight is not null)
            {
                Stop(counted: true);
                if (!pending && Status == PredictionStatus.Waiting)
                    SetStatus(PredictionStatus.Ok, "");
            }
            if (Volatile.Read(ref ready) is not null)
                Volatile.Write(ref ready, null);
        }
    }

    /// <summary>Asked every tick on the editor's thread. Allocates nothing while there's nothing to ask.</summary>
    public void Tick()
    {
        object? doc;
        bool isPending, isImmediate, isDismissed;
        long lastEditedAt, nextRetryAt;
        int failCount;
        lock (gate)
        {
            isPending = pending;
            doc = document;
            isImmediate = immediate;
            isDismissed = dismissed;
            lastEditedAt = editedAt;
            failCount = failures;
            nextRetryAt = retryAt;
        }
        if (!isPending || doc is null)
        {
            TickFar();
            return;
        }

        long now = time.GetTimestamp();
        if (failCount >= FAILURES_TO_WAIT && now < nextRetryAt)
            return;

        PredictionOptions? options = Options();
        if (options is not { On: true })
        {
            lock (gate)
            {
                pending = false;
                SetStatus(PredictionStatus.Off, "Edit predictions are off.");
            }
            return;
        }
        if (!isImmediate && time.GetElapsedTime(lastEditedAt, now).TotalMilliseconds < options.DebounceMs)
            return;

        // An instruction edit comes first: the request waits, and is asked for when it is over
        if (InstructActive)
            return;

        bool bypassCache;
        lock (gate)
        {
            pending = false;
            immediate = false;
            bypassCache = manual;
            manual = false;
            isDismissed = dismissed;
        }
        if (isDismissed || Snapshot(doc) is not { } snapshot)
            return;

        IPredictionProvider? asked = ProviderOverride ?? Provider(options);
        if (asked is null)
        {
            lock (gate)
                SetStatus(PredictionStatus.Off, "No provider is set up: the settings need a URL and a model.");
            return;
        }

        StartRun(snapshot, options, asked, bypassCache);
    }

    // Apart from Tick so the closure the run needs is made only when there is a run: a closure over what Tick holds would be
    // made at every tick, idle ones too
    private void StartRun(PredictionSnapshot snapshot, PredictionOptions options, IPredictionProvider asked, bool bypassCache)
    {
        var cancel = new CancellationTokenSource();
        lock (gate)
        {
            Stop(counted: true);
            flight = cancel;
            SetStatus(PredictionStatus.Waiting, "Waiting for a prediction.");
            running = Task.Run(() => Run(snapshot, options, asked, cancel, bypassCache));
        }
    }

    /// <summary>
    /// The finished prediction, once, on the editor's thread; null when there's none or it was made for a version or a
    /// document that's no longer the one being typed in. The glue still checks the caret hasn't moved.
    /// </summary>
    public PredictionResult? Take()
    {
        if (Volatile.Read(ref ready) is null)
            return null;
        lock (gate)
        {
            PredictionResult? result = Interlocked.Exchange(ref ready, null);
            if (result is null || !ReferenceEquals(result.Document, document) || result.Version != version)
                return null;
            return result;
        }
    }

    /// <summary>The serving device changed. Drop its result and any failure backoff.</summary>
    public void LinkSourceChanged()
    {
        lock (gate)
        {
            bool asking = flight is not null && !running.IsCompleted;
            Stop(counted: true);
            ClearFar(answers: true);
            Volatile.Write(ref ready, null);
            failures = 0;
            retryAt = 0;
            LastTiming = default;
            SetStatus(PredictionStatus.Off, "");
            pending |= asking && !ShortcutOnly;
        }
    }

    /// <summary>A prediction was taken: the next is asked for at once, without the debounce, while the hand is still on Tab.</summary>
    public void Accepted(object document)
    {
        lock (gate)
        {
            if (ShortcutOnly)
                return;
            this.document = document;
            editedAt = time.GetTimestamp();
            pending = true;
            immediate = true;
            manual = false;
            dismissed = false;
            farNow = true;
        }
    }

    /// <summary>A prediction was dismissed: nothing more is asked for until something is typed.</summary>
    public void Dismissed(object document)
    {
        lock (gate)
        {
            if (!ReferenceEquals(this.document, document))
                return;
            Stop(counted: true);
            ClearFar();
            Volatile.Write(ref ready, null);
            pending = false;
            manual = false;
            dismissed = true;
        }
    }

    /// <summary>A prediction asked for by hand: now, whatever was dismissed and however many failed.</summary>
    public void PredictNow(object document, bool bypassCache = false)
    {
        lock (gate)
        {
            this.document = document;
            pending = true;
            immediate = true;
            manual = bypassCache;
            dismissed = false;
            retryAt = 0;
        }
    }

    /// <summary>A document closed or left: what was in flight or waiting for it goes.</summary>
    public void Forget(object document)
    {
        lock (gate)
        {
            if (!ReferenceEquals(this.document, document))
                return;
            Stop(counted: false);
            ClearFar(answers: true);
            Volatile.Write(ref ready, null);
            this.document = null;
            pending = false;
            manual = false;
            if (Status == PredictionStatus.Waiting)
                SetStatus(PredictionStatus.Ok, "");
        }
    }

    /// <summary>
    /// Asked when predictions are about to be wanted (switched on, a code file on screen): an Ollama server is told to load
    /// the model, once per set of options, so the first keystroke doesn't wait for the load. A server or model that isn't
    /// there is the status at once, not only after the first request.
    /// </summary>
    public void Warm()
    {
        if (ShortcutOnly)
            return;
        PredictionOptions? options = Options();
        if (options is not { On: true })
            return;

        OllamaProvider? ollama;
        CancellationTokenSource warming;
        CancellationTokenSource? previous;
        Task previousTask;
        lock (gate)
        {
            if (options == warmedFor)
                return;
            warmedFor = options;
            ollama = (ProviderOverride ?? Provider(options)) as OllamaProvider;
            if (ProviderOverride is not null && ollama is null)
                return;

            warming = new CancellationTokenSource();
            previous = preload;
            previousTask = preloadTask;
            preload = warming;
            preloadTask = Task.Run(() => RunWarmAsync(options, ollama, warming));
        }
        if (previous is not null)
        {
            previous.Cancel();
            _ = DisposeAfterAsync(previous, previousTask);
        }
    }

    private async Task RunWarmAsync(PredictionOptions options, OllamaProvider? ollama, CancellationTokenSource warming)
    {
        try
        {
            Task? probe = ProviderOverride is null
                ? PredictionModels.Probe(PredictionProviders.Shared, options, warming.Token)
                : null;
            if (ollama is not null)
            {
                PredictionException? problem = await ollama.Preload(warming.Token).ConfigureAwait(false);
                lock (gate)
                {
                    if (!warming.IsCancellationRequested && warmedFor == options && Status is not PredictionStatus.Waiting)
                    {
                        if (problem is not null)
                            SetStatus(problem.Status, problem.Message);
                        else if (Status is PredictionStatus.Unreachable or PredictionStatus.NoSuchModel)
                            SetStatus(PredictionStatus.Ok, "");
                    }
                }
            }
            if (probe is not null)
                await probe.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (warming.IsCancellationRequested)
        {
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(preload, warming))
                {
                    preload = null;
                    preloadTask = Task.CompletedTask;
                    warming.Dispose();
                }
            }
        }
    }

    // Cancels the request in flight, which closes its connection. Called with the gate held.
    private void Stop(bool counted)
    {
        CancellationTokenSource? cancel = flight;
        if (cancel is null)
            return;
        flight = null;
        Task task = running;
        if (counted && !task.IsCompleted)
            Interlocked.Increment(ref cancelled);
        cancel.Cancel();
        _ = DisposeAfterAsync(cancel, task);
    }

    private static async Task DisposeAfterAsync(CancellationTokenSource cts, Task runningTask)
    {
        try
        {
            await runningTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        finally
        {
            cts.Dispose();
        }
    }

    public void ShutDown()
    {
        CancellationTokenSource? previousPreload;
        Task previousPreloadTask;
        lock (gate)
        {
            Stop(counted: false);
            ClearFar(answers: true);
            warmedFor = null;
            pending = false;
            manual = false;
            document = null;
            Volatile.Write(ref ready, null);
            previousPreload = preload;
            previousPreloadTask = preloadTask;
            preload = null;
            preloadTask = Task.CompletedTask;
        }
        if (previousPreload is not null)
        {
            previousPreload.Cancel();
            _ = DisposeAfterAsync(previousPreload, previousPreloadTask);
        }
    }

    private IPredictionProvider? Provider(PredictionOptions options)
    {
        if (provider is null || providerFor != options || provider is LinkProvider { IsCurrent: false })
        {
            provider = PredictionProviders.Make(options);
            providerFor = options;
        }
        return provider;
    }

    // Off the editor's thread: the prompt, the cache, the request and its answer
    private async Task Run(PredictionSnapshot snapshot, PredictionOptions options, IPredictionProvider asked, CancellationTokenSource cancelSource, bool bypassCache)
    {
        CancellationToken cancel = cancelSource.Token;
        long started = time.GetTimestamp();
        PredictionStrategy strategy = PredictionStrategy.For(options);
        IPredictionFormat format = strategy.Near;
        try
        {
            string text = string.Join('\n', snapshot.Lines);
            int caret = Offset(snapshot.Lines, snapshot.CaretLine, snapshot.CaretColumn);

            if (!cancel.IsCancellationRequested)
            {
                // Every edit is already noted soon by the glue; this settles those still waiting, then the text as asked for
                History.Flush();
                History.Note(snapshot.Path, text, snapshot.CaretLine);
            }
            var input = new PredictionInput(snapshot.Path, snapshot.Language, text, caret,
                History.Events(snapshot.Path), snapshot.Related?.Invoke() ?? [], snapshot.Notebook,
                History.Renames.Hint(snapshot.Path, text));

            PredictionCache? cache = asked is LinkProvider link ? link.Cache : Cache;
            string? key = cache is null
                ? null
                : PredictionCache.Key(
                    text,
                    caret,
                    options.Model,
                    format.Name,
                    snapshot.Path,
                    PredictionHistory.Hash(input.Events),
                    PredictionCache.ContextHash(snapshot.Language, input.Related, input.Rename, snapshot.Notebook));
            if (!bypassCache && cache is not null && key is not null && cache.TryGet(key, caret, out IReadOnlyList<PredictionEdit> cached, out int? cachedCaret))
            {
                var timing = new PredictionTiming(0, Elapsed(started), 0, 0);
                Finish(snapshot, text, caret, cached, cachedCaret, true, timing, format, cancel);
                ScheduleFar(snapshot, text, caret, strategy, options, cancel);
                return;
            }

            if (format.Build(input, options.MaxTokens) is not { } prompt)
            {
                Finish(snapshot, text, caret, [], null, false, default, format, cancel);
                return;
            }

            Interlocked.Increment(ref requests);
            var output = new StringBuilder();
            double first = 0;
            int pieces = 0;
            PredictionParsed? parsed = null;

            // Leaving the loop early disposes the provider's stream, which closes the connection
            await foreach (string piece in asked.Complete(prompt.Request, cancel).ConfigureAwait(false))
            {
                if (pieces++ == 0)
                    first = Elapsed(started);
                output.Append(piece);
                parsed = format.Parse(prompt, output.ToString(), false);
                if (parsed.Done)
                    break;
            }

            cancel.ThrowIfCancellationRequested();
            if (parsed is not { Done: true })
                parsed = format.Parse(prompt, output.ToString(), true);

            var took = new PredictionTiming(first, Elapsed(started), PredictionTokens.Of(prompt.Request.Prompt), pieces);
            if (key is not null)
                cache?.Put(key, caret, parsed.Edits, parsed.CaretAfter);
            Finish(snapshot, text, caret, parsed.Edits, parsed.CaretAfter, false, took, format, cancel, parsed.Note ?? "");
            ScheduleFar(snapshot, text, caret, strategy, options, cancel);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // A newer edit, a dismissal or a closed document: nothing to say
        }
        catch (PredictionException exception)
        {
            Fail(exception.Status, exception.Message, started, format, cancel);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Fail(PredictionStatus.BadAnswer, "The prediction failed: " + exception.GetType().Name + ".", started, format, cancel);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(flight, cancelSource))
                {
                    flight = null;
                    cancelSource.Dispose();
                }
            }
        }
    }

    // A prediction made: put where Take finds it, unless it was cancelled or changes nothing
    private void Finish(PredictionSnapshot snapshot, string text, int caret, IReadOnlyList<PredictionEdit> edits, int? caretAfter,
        bool fromCache, PredictionTiming timing, IPredictionFormat format, CancellationToken cancel, string note = "")
    {
        PredictionLog.Request(PredictionStatus.Ok, timing, fromCache, edits.Count, format.Name);
        lock (gate)
        {
            if (cancel.IsCancellationRequested)
                return;
            failures = 0;
            LastTiming = timing;
            SetStatus(PredictionStatus.Ok, note);
            if (edits.Count == 0)
                return;
            bool ghost = PredictionDiff.IsGhost(edits, text, caret);
            Volatile.Write(ref ready, new PredictionResult(snapshot.Document, snapshot.Version, edits, caretAfter, ghost, fromCache, timing));
        }
    }

    // A request that failed: its status shown, and after three in a row only one try every half minute
    private void Fail(PredictionStatus status, string message, long started, IPredictionFormat format, CancellationToken cancel)
    {
        PredictionLog.Request(status, new PredictionTiming(0, Elapsed(started), 0, 0), false, 0, format.Name);
        lock (gate)
        {
            if (cancel.IsCancellationRequested)
                return;
            failures++;
            if (failures >= FAILURES_TO_WAIT)
                retryAt = time.GetTimestamp() + (long)(retry.TotalSeconds * time.TimestampFrequency);
            SetStatus(status, message);
        }
    }

    private void SetStatus(PredictionStatus status, string text)
    {
        Status = status;
        StatusText = text;
    }

    private double Elapsed(long started) => time.GetElapsedTime(started).TotalMilliseconds;

    // The caret's offset into the lines joined with '\n'
    private static int Offset(string[] lines, int line, int column)
    {
        line = Math.Clamp(line, 0, Math.Max(0, lines.Length - 1));
        int offset = 0;
        for (int i = 0; i < line; i++)
            offset += lines[i].Length + 1;
        return lines.Length == 0 ? 0 : offset + Math.Clamp(column, 0, lines[line].Length);
    }
}
