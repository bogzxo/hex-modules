using System.Collections.Concurrent;

using Hex.Core.Photos;

using Horizon.Core;
using Horizon.Graphics;

namespace Hex.Photos;

/// <summary>A picture on the GPU, what it was decoded from and how much of the picture it is.</summary>
internal sealed record PhotoTexture(PhotoJob Job, Texture Texture, PhotoFacts Facts)
{
    /// <summary>How many of the picture's pixels a texel is, more than one for a fitted first look.</summary>
    public float Scale => Texture.Width > 0 ? (float)Facts.Width / Texture.Width : 1.0f;

    /// <summary>What it weighs in GPU memory, its mipmaps a third more.</summary>
    public long Bytes => (long)Texture.Width * Texture.Height * 4 * 4 / 3;
}

/// <summary>
/// Decoded pixels made textures, and textures let go of, both on the thread that draws (the only one that may), inside
/// <see cref="WindowManager.Exclusive"/>. The simulation thread hands pixels in with <see cref="Upload"/> and takes the
/// textures made with <see cref="Made"/>; a texture let go of waits a few frames first, the two snapshots being drawn
/// from may still have it in them.
/// </summary>
internal sealed class PhotoTextures : IDisposable
{
    private const int FREE_AFTER_FRAMES = 4;

    private readonly WindowManager window;
    private readonly Action<float> exclusive;
    private readonly ConcurrentQueue<(PhotoJob Job, PhotoDecoded Decoded, TextureDefinition Definition)> uploads = new();
    private readonly List<(Texture Texture, int Frames)> retired = [];

    /// <summary>The textures made since the last time, for the simulation thread.</summary>
    public ConcurrentQueue<PhotoTexture> Made { get; } = new();

    /// <summary>How many textures wait to be freed, nothing should be asleep with any.</summary>
    public int Retiring
    {
        get
        {
            lock (retired)
                return retired.Count + uploads.Count + frameUploads.Count;
        }
    }

    public PhotoTextures(WindowManager window)
    {
        this.window = window;
        exclusive = _ => OnRenderThread();
        window.Exclusive += exclusive;
    }

    /// <summary>Pixels to be a texture, smooth (mipmapped, for a picture shown smaller) or every texel sharp.</summary>
    public void Upload(PhotoJob job, PhotoDecoded decoded, bool smooth)
    {
        uploads.Enqueue((job, decoded, smooth ? TextureDefinition.RgbaUnsignedBytePicture : TextureDefinition.RgbaUnsignedByteNearest));
        window.RequestExclusive();
    }

    /// <summary>An animation's frames made textures together, handed back whole in <see cref="MadeFrames"/>.</summary>
    public void UploadFrames(PhotoJob job, PhotoAnimation animation, bool smooth)
    {
        frameUploads.Enqueue((job, animation, smooth ? TextureDefinition.RgbaUnsignedBytePicture : TextureDefinition.RgbaUnsignedByteNearest));
        window.RequestExclusive();
    }

    private readonly ConcurrentQueue<(PhotoJob Job, PhotoAnimation Animation, TextureDefinition Definition)> frameUploads = new();

    /// <summary>The animations made textures since the last time, for the simulation thread.</summary>
    public ConcurrentQueue<(PhotoJob Job, Texture[] Frames, int[] Delays, int LoopCount)> MadeFrames { get; } = new();

    /// <summary>A texture nobody shows any more, freed a few frames from now.</summary>
    public void Free(Texture texture)
    {
        lock (retired)
            retired.Add((texture, FREE_AFTER_FRAMES));
        window.RequestExclusive();
    }

    private void OnRenderThread()
    {
        while (uploads.TryDequeue(out var upload))
        {
            PhotoPixels pixels = upload.Decoded.Pixels;
            Texture made = Texture.FromPixels((uint)pixels.Width, (uint)pixels.Height, pixels.Rgba, upload.Definition);
            if (made.IsValid)
                Made.Enqueue(new PhotoTexture(upload.Job, made, upload.Decoded.Facts));
        }
        while (frameUploads.TryDequeue(out var animation))
        {
            var textures = new Texture[animation.Animation.Frames.Count];
            bool valid = textures.Length > 0;
            for (int i = 0; i < textures.Length; i++)
            {
                PhotoPixels pixels = animation.Animation.Frames[i];
                Texture made = Texture.FromPixels((uint)pixels.Width, (uint)pixels.Height, pixels.Rgba, animation.Definition);
                if (!made.IsValid)
                {
                    for (int j = 0; j < i; j++)
                        textures[j].Dispose();
                    valid = false;
                    break;
                }
                textures[i] = made;
            }
            if (valid)
                MadeFrames.Enqueue((animation.Job, textures, [.. animation.Animation.Delays], animation.Animation.LoopCount));
        }
        if (!Made.IsEmpty || !MadeFrames.IsEmpty)
            window.Wake();

        lock (retired)
        {
            for (int i = retired.Count - 1; i >= 0; i--)
            {
                var (texture, frames) = retired[i];
                if (frames > 0)
                {
                    retired[i] = (texture, frames - 1);
                    continue;
                }
                texture.Dispose();
                retired.RemoveAt(i);
            }
            if (retired.Count > 0)
                window.RequestExclusive();
        }
    }

    public void Dispose()
    {
        window.Exclusive -= exclusive;
        while (uploads.TryDequeue(out _)) { }
        while (frameUploads.TryDequeue(out _)) { }
        while (Made.TryDequeue(out PhotoTexture? made))
        {
            if (made.Texture.IsValid)
                made.Texture.Dispose();
        }
        while (MadeFrames.TryDequeue(out var madeFrames))
        {
            foreach (Texture frame in madeFrames.Frames)
            {
                if (frame.IsValid)
                    frame.Dispose();
            }
        }
        lock (retired)
        {
            for (int i = 0; i < retired.Count; i++)
            {
                if (retired[i].Texture.IsValid)
                    retired[i].Texture.Dispose();
            }
            retired.Clear();
        }
    }
}
