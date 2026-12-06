using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Hex.Core.Notebooks;
using Hex.Dawn;
using Horizon.Graphics;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.Notebooks;

internal sealed partial class NotebookController
{
    private sealed class NotebookRenderJob(JsonNode data, Func<GraphicPixels> render, float density)
    {
        public JsonNode Data { get; } = data;
        public Func<GraphicPixels> Render { get; } = render;
        public float Density { get; } = density;
        public List<NotebookPicture> Waiting { get; } = [];
    }

    // How big every picture that was rendered came out and at what density, for one shown again from what was kept
    private readonly ConditionalWeakTable<JsonNode, StrongBox<(Vector2 Natural, float Density)>> renderedSizes = new();

    /// <summary>
    /// How many pixels a unit of the layout is rendered at for a picture shown at so much of the code's zoom (a cell's
    /// output) or at its own size (math in prose, which is rendered at the zoom already), a pixel of the picture to a
    /// pixel of the screen.
    /// </summary>
    public float PictureDensity(bool zoomed) =>
        Math.Clamp(compositor.UIScale * (zoomed ? settings.CodeZoom : 1.0f), GraphicsRender.LeastDensity, GraphicsRender.MostDensity);

    private readonly Dictionary<JsonNode, NotebookRenderJob> notebookRenders = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<NotebookRenderJob> notebookRenderQueue = [];
    private readonly Queue<(NotebookRenderJob Job, GraphicPixels? Pixels, string? Error)> notebookRendered = [];
    private bool notebookRenderWorker;
    private readonly SemaphoreSlim notebookRenderUploaded = new(0);
    private readonly Dictionary<(string Latex, float Width, float Zoom), JsonNode> proseMathKeys = [];
    private readonly Dictionary<string, JsonNode> displayMathKeys = new(StringComparer.Ordinal);
    private const int MATH_KEYS_MOST = 512;

    private JsonNode ProseMathKey(string latex, float width, float zoom)
    {
        var id = (latex, width, zoom);
        if (!proseMathKeys.TryGetValue(id, out JsonNode? key))
        {
            if (proseMathKeys.Count >= MATH_KEYS_MOST)
                proseMathKeys.Clear();
            proseMathKeys[id] = key = JsonValue.Create(latex)!;
        }
        return key;
    }

    private JsonNode DisplayMathKey(string latex)
    {
        if (!displayMathKeys.TryGetValue(latex, out JsonNode? key))
        {
            if (displayMathKeys.Count >= MATH_KEYS_MOST)
                displayMathKeys.Clear();
            displayMathKeys[latex] = key = JsonValue.Create(latex)!;
        }
        return key;
    }

    /// <param name="render">How the picture is rendered at a density, see <see cref="PictureDensity"/>.</param>
    /// <param name="zoomed">Whether it's shown at the code's zoom (an output) or at its own size, see PictureDensity.</param>
    /// <param name="keepDense">Whether it renders itself again at another density as it's fitted (see NotebookPicture.KeepDense), math in prose does it as it reflows instead.</param>
    public NotebookPicture? RenderedPicture(JsonNode data, Func<float, GraphicPixels> render, List<NotebookPicture> pictures, bool zoomed, string? fallback = null, bool mathInk = false, bool keepDense = true, bool deferUntilVisible = false)
    {
        if (Horizon.Engine.GameEngine.Instance?.WindowManager?.Graphics is null) return null;
        float density = PictureDensity(zoomed);
        if (!deferUntilVisible && outputPictures.TryGetValue(data, out var texture) && renderedSizes.TryGetValue(data, out var rendered) && rendered.Value.Density == density)
        {
            var cached = new NotebookPicture(rendered.Value.Natural)
            {
                Texture = texture, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, MathInk = mathInk, Density = density
            };
            if (keepDense)
                cached.KeepDense = () => KeepDense(cached, data, render, zoomed);
            pictures.Add(cached);
            return cached;
        }
        var picture = new NotebookPicture(new Vector2(360, 28))
        {
            Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, MathInk = mathInk,
            RenderWhenVisible = deferUntilVisible, FullWidth = deferUntilVisible
        };
        picture.RenderFallback = fallback;
        picture.RenderStatus = picture.Add(new Label
        {
            Text = "Rendering…", TextScale = 0.13f, Dim = true, Wrap = true,
            Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Size = new Vector2(352, 28), Align = Origin.TopLeft
        });
        picture.Tooltip = NotebookFile.Text(data);
        if (keepDense)
            picture.KeepDense = () => KeepDense(picture, data, render, zoomed);
        if (!deferUntilVisible)
        {
            picture.Density = density;
            pictures.Add(picture);
            QueueNotebookRender(data, () => render(density), picture, density);
        }
        return picture;
    }

    // Helper method for a picture rendered again, in its place, once what it's shown on wants another density of it.
    // Nothing is made while the density stays what it was, it's asked every tick a cell is fitted
    private void KeepDense(NotebookPicture picture, JsonNode data, Func<float, GraphicPixels> render, bool zoomed) =>
        SetPictureDensity(picture, data, render, PictureDensity(zoomed));

    public void SetPictureDensity(NotebookPicture picture, JsonNode data, Func<float, GraphicPixels> render, float density)
    {
        if (density == picture.Density)
            return;

        picture.Density = density;
        if (picture.RenderWhenVisible && outputPictures.TryGetValue(data, out var texture)
            && renderedSizes.TryGetValue(data, out var rendered) && rendered.Value.Density == density)
        {
            Texture? old = picture.Texture;
            picture.Texture = texture;
            if (!picture.FullWidth)
                picture.Natural = rendered.Value.Natural;
            if (picture.RenderStatus is { } status)
                status.Visible = false;
            if (old is not null && !ReferenceEquals(old, texture))
                FreeOutputPicture(old);
            picture.Rendered?.Invoke();
            return;
        }
        QueueDenseNotebookRender(data, render, picture, density);
    }

    // Keep the capturing closure out of the idle density check: the compiler allocates
    // a closure at method entry even when that method returns before the lambda.
    private void QueueDenseNotebookRender(JsonNode data, Func<float, GraphicPixels> render, NotebookPicture picture, float density) =>
        QueueNotebookRender(data, () => render(density), picture, density);

    private void QueueNotebookRender(JsonNode data, Func<GraphicPixels> render, NotebookPicture picture, float density)
    {
        EnsurePicturesHook();
        lock (notebookRenders)
        {
            // One on its way at another density is let go of, the worker drops what it finishes for a job that's gone
            if (!notebookRenders.TryGetValue(data, out var job) || job.Density != density)
            {
                notebookRenders[data] = job = new NotebookRenderJob(data, render, density);
                notebookRenderQueue.Enqueue(job);
            }
            job.Waiting.Add(picture);
            if (!notebookRenderWorker)
            {
                notebookRenderWorker = true;
                _ = Task.Run(RenderNotebookQueue);
            }
        }
    }

    private NotebookPicture? ProseMathPicture(string latex, List<NotebookPicture> pictures)
    {
        float width = Math.Clamp(MarkdownShown ? markdownPreview.Size.X - 48 : notebookView.Size.X - CELL_GUTTER - 40, 120, 1400);
        float zoom = settings.CodeZoom;
        float firstWidth = width, firstZoom = zoom;
        JsonNode key = ProseMathKey(latex, firstWidth, firstZoom);
        var picture = RenderedPicture(key, density => GraphicsRender.MarkdownMath(latex, density, firstWidth, firstZoom), pictures, zoomed: false, mathInk: true, keepDense: false);
        if (picture is null) return null;
        picture.RenderKey = key;
        picture.Reflow = (available, requestedZoom) =>
        {
            available = Math.Clamp(MathF.Floor(available / 8) * 8, 40, 1400);
            if (MathF.Abs(available - width) < 8 && requestedZoom == zoom && picture.Density == PictureDensity(zoomed: false)) return;
            width = available;
            zoom = requestedZoom;
            ReflowProseMath(picture, latex, width, zoom);
        };
        return picture;
    }

    // Keep the capturing render delegate outside the per-tick callback. A nested lambda allocated its closure even
    // when the width/zoom guard returned immediately, making otherwise cached notebook fitting allocate every tick.
    private void ReflowProseMath(NotebookPicture picture, string latex, float width, float zoom)
    {
        lock (notebookRenders)
        {
            foreach (var pending in notebookRenders.Values.ToList())
            {
                pending.Waiting.Remove(picture);
                if (pending.Waiting.Count == 0) notebookRenders.Remove(pending.Data);
            }
        }
        JsonNode key = ProseMathKey(latex, width, zoom);
        picture.RenderKey = key;
        float density = PictureDensity(zoomed: false);
        picture.Density = density;
        if (outputPictures.TryGetValue(key, out Texture? texture) && renderedSizes.TryGetValue(key, out var rendered) && rendered.Value.Density == density)
        {
            Texture? old = picture.Texture;
            picture.Texture = texture;
            picture.Natural = rendered.Value.Natural;
            if (picture.RenderStatus is { } status)
                status.Visible = false;
            if (old is not null && !ReferenceEquals(old, texture))
                FreeOutputPicture(old);
            picture.Rendered?.Invoke();
            notebookFitStamp++;
            markdownFitStamp++;
            return;
        }
        QueueNotebookRender(key, () => GraphicsRender.MarkdownMath(latex, density, width, zoom), picture, density);
    }

    // A single worker bounds peak CPU and raster memory. Closing or replacing a cell cancels queued work.
    private async Task RenderNotebookQueue()
    {
        while (true)
        {
            NotebookRenderJob job;
            lock (notebookRenders)
            {
                if (!notebookRenderQueue.TryDequeue(out job!))
                {
                    notebookRenderWorker = false;
                    return;
                }
                if (job.Waiting.Count == 0 || !notebookRenders.TryGetValue(job.Data, out var current) || !ReferenceEquals(current, job))
                    continue;
            }
            GraphicPixels? pixels = null;
            string? error = null;
            try { pixels = job.Render(); }
            catch (Exception e) when (e is not OutOfMemoryException)
            { error = e.Message; }
            lock (notebookRenders)
                notebookRendered.Enqueue((job, pixels, error));
            Horizon.Engine.GameEngine.Instance?.WindowManager?.RequestExclusive();
            await notebookRenderUploaded.WaitAsync().ConfigureAwait(false);
        }
    }

    // Called only in the renderer's exclusive phase: uploads pixels to GPU textures and posts UI work to the sim thread.
    private void MakeRenderedNotebookPictures()
    {
        while (true)
        {
            (NotebookRenderJob Job, GraphicPixels? Pixels, string? Error) rendered;
            lock (notebookRenders)
            {
                if (!notebookRendered.TryDequeue(out rendered))
                    break;
            }

            try
            {
                var (job, pixels, error) = rendered;
                if (unloaded)
                    continue;

                if (pixels is { Pixels: var image, Natural: var natural })
                {
                    Texture texture = Texture.FromPixels((uint)image.Width, (uint)image.Height, image.Pixels, TextureDefinition.RgbaUnsignedBytePicture);
                    renderedToSim.Enqueue(new RenderedPictureResult(job, texture, natural, null));
                }
                else
                {
                    renderedToSim.Enqueue(new RenderedPictureResult(job, null, default, error));
                }
                WakeWindowSafe();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                renderedToSim.Enqueue(new RenderedPictureResult(rendered.Job, null, default, e.Message));
                WakeWindowSafe();
            }
            finally
            {
                notebookRenderUploaded.Release();
            }
        }
    }

    private void ApplyRenderedNotebookPictures()
    {
        bool anyChanged = false;
        while (renderedToSim.TryDequeue(out RenderedPictureResult result))
        {
            var (job, texture, natural, error) = result;
            bool active;
            lock (notebookRenders)
            {
                active = notebookRenders.TryGetValue(job.Data, out var current) && ReferenceEquals(current, job);
                if (active)
                    notebookRenders.Remove(job.Data);
            }

            if (!active)
            {
                if (texture is not null)
                    FreeOutputPicture(texture);
                continue;
            }

            job.Waiting.RemoveAll(static picture => picture.RenderBy != 0 && System.Environment.TickCount64 >= picture.RenderBy);
            if (job.Waiting.Count == 0)
            {
                if (texture is not null)
                    FreeOutputPicture(texture);
                continue;
            }

            anyChanged = true;
            if (texture is not null)
            {
                var replaced = new HashSet<Texture>();
                outputPictures.AddOrUpdate(job.Data, texture);
                renderedSizes.AddOrUpdate(job.Data, new StrongBox<(Vector2, float)>((natural, job.Density)));
                foreach (NotebookPicture picture in job.Waiting)
                {
                    if (picture.Texture is { } old)
                        replaced.Add(old);
                    picture.Texture = texture;
                    if (!picture.FullWidth)
                        picture.Natural = natural;
                    // A cached picture can be rerendered at a new density without a placeholder label.
                    if (picture.RenderStatus is { } status)
                        status.Visible = false;
                    picture.Rendered?.Invoke();
                }
                foreach (Texture old in replaced)
                    FreeOutputPicture(old);
                FreeOutputPicture(texture);
            }
            else
            {
                foreach (NotebookPicture picture in job.Waiting)
                {
                    picture.Tooltip = error + "\n" + NotebookFile.Text(job.Data);
                    // A cached picture still has its old texture if the higher-density render fails. Only the
                    // uncached placeholder has a status label to replace with the readable fallback.
                    if (picture.RenderStatus is { } status)
                    {
                        status.Text = string.IsNullOrWhiteSpace(picture.RenderFallback)
                            ? "Cannot render output. " + error + "\n" + NotebookFile.Text(job.Data) : picture.RenderFallback;
                        picture.Natural = new Vector2(600, 60);
                        status.Size = new Vector2(592, 60);
                    }
                    picture.Rendered?.Invoke();
                }
            }
        }

        if (anyChanged)
        {
            notebookFitStamp++;
            markdownFitStamp++;
        }
    }

    public void ReleaseNotebookPictures(List<NotebookPicture> pictures)
    {
        lock (notebookRenders)
        {
            foreach (var job in notebookRenders.Values.ToList())
            {
                job.Waiting.RemoveAll(pictures.Contains);
                if (job.Waiting.Count == 0) notebookRenders.Remove(job.Data);
            }
        }
        foreach (var texture in pictures.Select(picture => picture.Texture).OfType<Texture>().Distinct())
            FreeOutputPicture(texture);
    }
}
