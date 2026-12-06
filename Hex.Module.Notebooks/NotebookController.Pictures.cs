using System.Collections.Concurrent;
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

// Pictures decoded or rendered for notebook outputs, markdown previews, and agent chat SVG blocks.
// GPU texture creation runs inside WindowManager.Exclusive; UI component updates and texture cache bookkeeping
// are posted back to the simulation thread.
internal sealed partial class NotebookController
{
    private readonly record struct RenderedPictureResult(NotebookRenderJob Job, Texture? Texture, Vector2 Natural, string? Error);

    // The pictures of the outputs on screen, by the data they came out of, kept while it's the same data
    private readonly ConditionalWeakTable<JsonNode, Texture> outputPictures = new();
    private readonly Dictionary<NotebookCellView, List<NotebookPicture>> cellPictures = [];
    private readonly Dictionary<NotebookCellView, List<NotebookPicture>> markdownPictures = [];

    // Pictures decoded and waiting for their textures, which are only made while nothing draws (see MakeOutputPictures),
    // by the data they came out of, with the outputs waiting to show them
    private readonly Dictionary<JsonNode, (ImagePixels Pixels, List<NotebookPicture> Waiting)> picturesToMake = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentQueue<(JsonNode Data, Texture Texture, List<NotebookPicture> Waiting)> decodedToSim = new();
    private readonly ConcurrentQueue<RenderedPictureResult> renderedToSim = new();

    // Helper method for a picture out of its base64, decoded once for as long as it's the same data. Its texture is made
    // later while nothing draws, the picture shows it from then on
    private NotebookPicture? OutputPicture(JsonNode data, string encoded, JsonObject? size, List<NotebookPicture> pictures)
        => OutputPicture(data, () =>
        {
            byte[] bytes = Convert.FromBase64String(encoded);
            return ImageFile.Load(new MemoryStream(bytes));
        }, size, pictures);

    private NotebookPicture? OutputPicture(JsonNode data, Func<ImagePixels> decode, JsonObject? size, List<NotebookPicture> pictures, float density = 1)
    {
        if (Horizon.Engine.GameEngine.Instance?.WindowManager?.Graphics is null)
            return null;

        Texture? made = outputPictures.TryGetValue(data, out Texture? kept) ? kept : null;
        (ImagePixels Pixels, List<NotebookPicture> Waiting) waiting = default;
        float natural, tallness;
        if (made is not null)
        {
            (natural, tallness) = (made.Width, made.Height);
        }
        else
        {
            lock (picturesToMake)
            {
                if (!picturesToMake.TryGetValue(data, out waiting))
                {
                    try
                    {
                        waiting = (decode(), []);
                    }
                    catch (Exception e) when (e is FormatException or InvalidOperationException or IOException or ArgumentException or System.Xml.XmlException)
                    {
                        return null;
                    }

                    picturesToMake[data] = waiting;
                    Horizon.Engine.GameEngine.Instance?.WindowManager?.RequestExclusive();
                }
            }

            (natural, tallness) = (waiting.Pixels.Width, waiting.Pixels.Height);
        }

        float width = size?["width"] is JsonValue w && w.TryGetValue(out float wanted) && wanted > 0 && float.IsFinite(wanted) ? wanted : natural / density;
        float height = size?["height"] is JsonValue h && h.TryGetValue(out float tall) && tall > 0 && float.IsFinite(tall) ? tall : tallness * (width / MathF.Max(1.0f, natural));
        var picture = new NotebookPicture(new Vector2(width, height)) { Texture = made, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Size = new Vector2(width, height) };
        if (made is null)
        {
            lock (picturesToMake)
                waiting.Waiting!.Add(picture);
        }

        pictures.Add(picture);
        return picture;
    }

    /// <summary>
    /// Uploads decoded and rendered pixel buffers into GPU textures on the render thread during WindowManager.Exclusive,
    /// then hands texture assignments back to the simulation thread.
    /// </summary>
    private void MakeOutputPictures()
    {
        MakeRenderedNotebookPictures();
        List<(JsonNode Data, ImagePixels Pixels, List<NotebookPicture> Waiting)> making;
        lock (picturesToMake)
        {
            if (picturesToMake.Count == 0)
                return;
            making = [.. picturesToMake.Select(entry => (entry.Key, entry.Value.Pixels, entry.Value.Waiting))];
            picturesToMake.Clear();
        }

        if (unloaded)
            return;

        foreach (var (data, pixels, waiting) in making)
        {
            Texture texture = Texture.FromPixels((uint)pixels.Width, (uint)pixels.Height, pixels.Pixels, TextureDefinition.RgbaUnsignedBytePicture);
            decodedToSim.Enqueue((data, texture, waiting));
        }
        WakeWindowSafe();
    }

    /// <summary>Applies uploaded textures and render completions on the simulation thread.</summary>
    public void ApplyOutputPictureResults()
    {
        bool decodedAny = false;
        while (decodedToSim.TryDequeue(out var made))
        {
            decodedAny = true;
            outputPictures.AddOrUpdate(made.Data, made.Texture);
            foreach (NotebookPicture picture in made.Waiting)
                picture.Texture = made.Texture;

            // Its cell ran again before it was made, nothing shows it
            FreeOutputPicture(made.Texture);
        }

        if (decodedAny)
        {
            notebookFitStamp++;
            markdownFitStamp++;
        }

        ApplyRenderedNotebookPictures();
    }

    private void WakeUploadWindowSafe() => WakeWindowSafe();

    /// <summary>A cell's outputs let go of, its pictures freed once nothing on screen has them.</summary>
    private void ForgetOutputs(NotebookCellView view)
    {
        if (markdownPictures.Remove(view, out var written))
            ReleaseNotebookPictures(written);
        if (!cellPictures.Remove(view, out var pictures))
            return;
        ReleaseNotebookPictures(pictures);
    }

    // Helper method to free a picture an output had, on the thread that draws and a few frames later, the way a closed
    // picture's tab is (see FreePicture), when no other output on screen shows it
    public void FreeOutputPicture(Texture picture)
    {
        if (cellPictures.Values.Any(shown => shown.Exists(output => ReferenceEquals(output.Texture, picture))))
            return;
        if (markdownPictures.Values.Any(shown => shown.Exists(output => ReferenceEquals(output.Texture, picture))))
            return;
        if (previewPictures.Any(output => ReferenceEquals(output.Texture, picture))) return;
        // An agent's SVG still in its chat (DawnScene.AgentsPanel.Svg)
        if (host.IsAgentPictureInUse(picture)) return;

        foreach (var (data, kept) in outputPictures.ToList())
        {
            if (ReferenceEquals(kept, picture))
                outputPictures.Remove(data);
        }

        host.ReleaseTextureLater(picture);
    }
}
