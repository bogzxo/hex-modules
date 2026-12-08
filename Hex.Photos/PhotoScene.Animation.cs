using Hex.Core.Photos;

using Horizon.Graphics;

namespace Hex.Photos;

// An animated GIF or WebP played: its still comes up first as for any picture, then every frame is decoded (to the
// window's size, under a cap, PhotoLoader.FRAMES_CAP) and made a texture, and the frames go round by their delays. Held
// while the picture is dragged or the window is hidden, let go of when the walk goes on to another picture.
internal sealed partial class PhotoScene
{
    private const int MIN_FRAME_DELAY_MS = 10;

    private string? animatedPath;
    private Texture[] animationFrames = [];
    private int[] animationDelays = [];
    private int animationFrame;
    private double animationElapsed;
    private int animationLoopCount;
    private int animationLoopsDone;
    private bool animationFinished;

    // Pictures whose frames were asked for already (played, too heavy, or not animated after all), never asked again
    private readonly HashSet<string> framesTried = new(PhotoFolder.PathComparer);

    /// <summary>Whether the picture shown is playing.</summary>
    internal bool Animating => animationFrames.Length > 1 && PhotoFolder.PathComparer.Equals(animatedPath, folder?.Current);

    /// <summary>The frames job for the picture shown, once its whole still is up and says it has more than one frame.</summary>
    private void WantFrames(string current, List<PhotoJob> jobs)
    {
        if (!PhotoDecoder.CanAnimate(current) || framesTried.Contains(current) || Animating)
            return;
        if (!textures.TryGet(Key(current, PhotoQuality.Full), out PhotoTexture? still) || still.Facts.Frames < 2)
            return;
        System.Numerics.Vector2 room = Engine.WindowManager.ViewportSize;
        jobs.Add(new PhotoJob(current, PhotoQuality.Frames, new PhotoFit(Math.Max(64, (int)room.X), Math.Max(64, (int)room.Y), MaxSide)));
    }

    /// <summary>A frames result: no frames is the still staying, frames go up to the GPU together.</summary>
    private void TakeFrames(PhotoResult result)
    {
        framesTried.Add(result.Job.Path);
        if (result.Animation is { Frames.Count: > 1 } animation && folder?.Current is { } current && PhotoFolder.PathComparer.Equals(current, result.Job.Path))
            gpu!.UploadFrames(result.Job, animation, settings.PhotosSmooth);
    }

    private void TakeMadeFrames()
    {
        while (gpu!.MadeFrames.TryDequeue(out var made))
        {
            if (made.Frames.Length == 0 || !made.Frames[0].IsValid
                || folder?.Current is not { } current || !PhotoFolder.PathComparer.Equals(current, made.Job.Path))
            {
                foreach (Texture frame in made.Frames)
                    gpu.Free(frame);
                continue;
            }
            StopAnimation();
            animatedPath = current;
            animationFrames = made.Frames;
            animationDelays = made.Delays;
            animationFrame = 0;
            animationElapsed = 0;
            animationLoopCount = made.LoopCount;
            animationLoopsDone = 0;
            animationFinished = false;
            if (textures.TryGet(Key(current, PhotoQuality.Full), out PhotoTexture? still) && animationFrames[0].Width > 0)
                view.PictureScale = still.Facts.Width / (float)animationFrames[0].Width;
            view.Picture = animationFrames[0];
            Engine.WindowManager.NoteChange();
        }
    }

    /// <summary>The frames moved on by the time gone, held while dragged or hidden.</summary>
    private void UpdateAnimation(float dt)
    {
        if (animationFrames.Length > 1 && !PhotoFolder.PathComparer.Equals(animatedPath, folder?.Current))
        {
            StopAnimation();
            return;
        }
        if (!Animating || animationFinished || Asleep || FallingAsleep || view.Dragging)
            return;

        animationElapsed += dt * 1000.0;
        int delay = FrameDelayMs(animationFrame);
        if (animationElapsed >= delay)
        {
            animationElapsed -= delay;
            if (animationElapsed > delay)
                animationElapsed = 0;
            int nextFrame = animationFrame + 1;
            if (nextFrame >= animationFrames.Length)
            {
                animationLoopsDone++;
                if (animationLoopCount > 0 && animationLoopsDone >= animationLoopCount)
                {
                    animationFinished = true;
                    return;
                }
                nextFrame = 0;
            }
            animationFrame = nextFrame;
            view.Picture = animationFrames[animationFrame];
            Engine.WindowManager.NoteChange();
        }
        int nextDelay = FrameDelayMs(animationFrame);
        Engine.WindowManager.RequestTickIn(Math.Max(0.01f, (float)((nextDelay - animationElapsed) / 1000.0)));
    }

    private int FrameDelayMs(int frame)
    {
        int raw = (uint)frame < (uint)animationDelays.Length ? animationDelays[frame] : MIN_FRAME_DELAY_MS;
        return raw <= 0 ? MIN_FRAME_DELAY_MS : raw;
    }

    /// <summary>The frames let go of, the still back on the stage if it's the picture shown.</summary>
    private void StopAnimation()
    {
        if (animationFrames.Length == 0)
            return;
        bool shown = false;
        foreach (Texture frame in animationFrames)
            shown |= ReferenceEquals(view.Picture, frame);
        if (shown)
            view.Picture = null;
        foreach (Texture frame in animationFrames)
            gpu?.Free(frame);
        animationFrames = [];
        animationDelays = [];
        animatedPath = null;
        animationLoopCount = 0;
        animationLoopsDone = 0;
        animationFinished = false;
    }
}
