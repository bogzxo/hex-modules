using System.Numerics;

using Horizon.Engine;
using Horizon.HIDL.Runtime;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Dawn;

// Adding, deleting, moving and selecting components, and taking any of it back.
internal sealed partial class HexDesigner
{
    // How far the arrows move something while shift is held
    private const float BIG_NUDGE = 10.0f;

    /* Editing */

    /// <summary>
    /// Helper method for where something new goes. Into whatever is selected if that is something things go into,
    /// otherwise next to it, and onto the screen with nothing selected.
    /// </summary>
    private UIComponent? ContainerForNew() => document.Selected switch
    {
        // Tabs take it into the page that's open
        TabPanel { Selected: var page } tabs when page >= 0 && page < tabs.Children.Count => tabs.Children[page],
        TabPanel tabs => tabs,
        Panel container => container,
        { Parent: { } owner } when owner != document.Module.Root => owner,
        _ => null
    };

    private void AddComponentOf(string kind)
    {
        if (kind == "include")
        {
            PromptAddInclude(ContainerForNew());
            return;
        }

        if (document.Add(kind, ContainerForNew()) is { } added)
        {
            browsing = false;
            Select(added);
            treeDirty = codeDirty = true;
        }
    }

    internal static bool CanUseIncludeFile(string? layoutPath, string? includeFilePath, out string relativePath, out string problem)
    {
        relativePath = string.Empty;
        problem = string.Empty;
        string trimmed = (includeFilePath ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            problem = "Include requires a .hor layout file path.";
            return false;
        }

        string fullTarget;
        try
        {
            if (Path.IsPathRooted(trimmed))
                fullTarget = Path.GetFullPath(trimmed);
            else if (!string.IsNullOrEmpty(layoutPath))
                fullTarget = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(layoutPath)) ?? string.Empty, trimmed));
            else
                fullTarget = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            problem = $"Invalid include path: {ex.Message}";
            return false;
        }

        if (!File.Exists(fullTarget))
        {
            problem = $"Included layout '{trimmed}' does not exist.";
            return false;
        }

        if (!string.IsNullOrEmpty(layoutPath) && PlatformPaths.Same(fullTarget, layoutPath))
        {
            problem = "A layout cannot include itself.";
            return false;
        }

        string? baseDir = !string.IsNullOrEmpty(layoutPath)
            ? Path.GetDirectoryName(Path.GetFullPath(layoutPath))
            : null;
        relativePath = !string.IsNullOrEmpty(baseDir)
            ? Path.GetRelativePath(baseDir, fullTarget).Replace('\\', '/')
            : fullTarget.Replace('\\', '/');
        return true;
    }

    internal UIComponent? TryAddIncludeWithFile(HexDocument targetDoc, UIComponent? container, string filePath, Vector2? dropPosition, out string problem)
    {
        string? layoutPath = targetDoc.Path;
        if (!string.IsNullOrEmpty(layoutPath))
        {
            if (!CanUseIncludeFile(layoutPath, filePath, out string rel, out problem))
                return null;
            filePath = rel;
        }
        else
        {
            string fallbackDir = string.IsNullOrEmpty(targetDoc.FallbackDirectory) ? context.Windows.BrowseFolder : targetDoc.FallbackDirectory;
            string probeLayout = Path.Combine(fallbackDir, "__untitled__.hor");
            if (!CanUseIncludeFile(probeLayout, filePath, out string rel, out problem))
                return null;
            filePath = rel;
        }

        UIComponent? targetContainer = container is not null && container.Module == targetDoc.Module ? container : null;
        if (targetDoc.Add("include", targetContainer) is not Include added)
        {
            problem = "Could not create include component.";
            return null;
        }

        added.File = filePath;
        if (dropPosition is { } pos)
        {
            Vector2 targetPos = targetContainer is not null ? pos - targetContainer.Bounds.Center : pos;
            if (settings.Snap > 0.0f)
                targetPos = new Vector2(MathF.Round(targetPos.X / settings.Snap) * settings.Snap, MathF.Round(targetPos.Y / settings.Snap) * settings.Snap);
            added.Position = targetPos;
        }

        if (targetDoc.RefreshPreviews() is { } previewError)
        {
            targetDoc.Remove(added);
            problem = previewError;
            return null;
        }

        problem = string.Empty;
        return added;
    }

    private void PromptAddInclude(UIComponent? container, Vector2? dropPosition = null)
    {
        HexDocument targetDoc = document;
        string folder = targetDoc.Path is { } path
            ? Path.GetDirectoryName(Path.GetFullPath(path)) ?? targetDoc.FallbackDirectory
            : targetDoc.FallbackDirectory;
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            folder = context.Windows.BrowseFolder;

        context.Windows.ChooseFile("Include Layout", folder, [("Horizon Layout", "*.hor")], picked =>
        {
            if (!context.Documents.All.Contains(targetDoc))
                return;

            if (TryAddIncludeWithFile(targetDoc, container, picked, dropPosition, out string problem) is not { } added)
            {
                context.Notices.Say(problem, error: true);
                return;
            }

            if (targetDoc == document)
            {
                browsing = false;
                Select(added);
                treeDirty = codeDirty = inspectorDirty = true;
                recordPending = true;
                settleTimer = 0.0f;
            }
            else
            {
                targetDoc.Modified = targetDoc.GenerateCode() != targetDoc.SavedCode;
                tabsDirty = true;
            }
        });
    }

    /// <summary>
    /// Helper method to move everything that's selected a place up or down the tree, among its siblings. In a stack
    /// that is where it is laid out, anywhere else it is what is drawn over what.
    /// </summary>
    private void MoveSelected(int by)
    {
        var moving = document.TopSelection();
        if (moving.Count == 0)
            return;

        if (!document.Move(moving, by))
        {
            context.Notices.Say(context.Strings.Said(by < 0 ? "designer_editing.already_first" : "designer_editing.already_last"));
            return;
        }

        treeDirty = codeDirty = true;
    }

    /// <summary>Helper method to take what's selected out of its container, or (inwards) put it into the one before it.</summary>
    private void MoveSelectedAcross(bool inwards)
    {
        var moving = document.TopSelection();
        if (moving.Count == 0)
            return;

        // Coming out they land after the container one by one, the last first keeps them in their order
        if (!inwards)
            moving.Reverse();

        int moved = 0;
        string problem = string.Empty;
        foreach (var component in moving)
        {
            if (inwards ? document.MoveInto(component, out string why) : document.MoveOut(component, out why))
                moved++;
            else
                problem = why;
        }

        if (moved == 0)
        {
            context.Notices.Say(problem, error: true);
            return;
        }

        MarkSelection();
        treeDirty = codeDirty = true;
        context.Notices.Say(context.Strings.Said(inwards ? "designer_editing.moved_into" : "designer_editing.moved_out"));
    }

    /* The clipboard. What was copied is kept as the code that makes it, so it can be put down in another layout */

    private static string clipboard = string.Empty;

    private void CopySelected()
    {
        var copied = document.TopSelection();
        if (copied.Count == 0)
            return;

        clipboard = document.Copy(copied);
        try { UIClipboard.Copy(clipboard); } catch { }
        context.Notices.Say(copied.Count == 1
            ? context.Strings.Said("designer_editing.copied_one", ("name", document.NameOf(copied[0])))
            : context.Strings.Said("designer_editing.copied_many", ("count", copied.Count.ToString())));
    }

    private void CutSelected()
    {
        if (document.TopSelection().Count == 0)
            return;

        CopySelected();
        DeleteAll();
        context.Notices.Say(context.Strings.Said("designer_editing.cut"));
    }

    private void Paste()
    {
        string source = clipboard;
        if (source.Length == 0)
        {
            context.Notices.Say(context.Strings.Said("designer_editing.nothing_copied"));
            return;
        }

        var made = document.Paste(source, ContainerForNew(), out string problem);
        if (made.Count == 0)
        {
            context.Notices.Say(context.Strings.Said("designer_editing.paste_failed", ("problem", problem)), error: true);
            return;
        }

        Select(null);
        foreach (var component in made)
            document.ToggleSelected(component);

        MarkSelection();
        treeDirty = codeDirty = true;
        context.Notices.Say(made.Count == 1
            ? context.Strings.Said("designer_editing.pasted_one", ("name", document.NameOf(made[0])))
            : context.Strings.Said("designer_editing.pasted_many", ("count", made.Count.ToString())));
    }

    /* Lining things up */

    private enum Edge { Left, Center, Right, Top, Middle, Bottom }

    /// <summary>
    /// Helper method to line what's selected up. Several things line up with each other (their left edges on the one
    /// furthest left, and so on), one thing on its own lines up with the container it is in. It is done by moving
    /// them, so it does nothing to what a stack or a grid puts in its place.
    /// </summary>
    private void Align(Edge edge)
    {
        var moving = document.TopSelection();
        if (moving.Count == 0)
            return;

        UIRect against;
        if (moving.Count == 1)
        {
            UIComponent parent = moving[0].Parent ?? document.Module.Root;
            against = parent.Bounds.Shrink(parent.Padding);
        }
        else
        {
            against = moving[0].Bounds;
            foreach (var component in moving)
                against = new UIRect(Vector2.Min(against.Min, component.Bounds.Min), Vector2.Max(against.Max, component.Bounds.Max));
        }

        foreach (var component in moving)
        {
            UIRect bounds = component.Bounds;

            // Y goes up in a layout, the top is the bigger number
            component.Position += edge switch
            {
                Edge.Left => new Vector2(against.Min.X - bounds.Min.X, 0),
                Edge.Center => new Vector2(against.Center.X - bounds.Center.X, 0),
                Edge.Right => new Vector2(against.Max.X - bounds.Max.X, 0),
                Edge.Top => new Vector2(0, against.Max.Y - bounds.Max.Y),
                Edge.Middle => new Vector2(0, against.Center.Y - bounds.Center.Y),
                _ => new Vector2(0, against.Min.Y - bounds.Min.Y)
            };
        }

        codeDirty = inspectorDirty = true;
        context.Notices.Say(moving.Count == 1
            ? context.Strings.Said("designer_editing.lined_up_one")
            : context.Strings.Said("designer_editing.lined_up_many", ("count", moving.Count.ToString())));
    }

    /// <summary>
    /// Helper method to space three or more things evenly, the gaps between them all the same, the two at the ends
    /// staying where they are.
    /// </summary>
    private void Distribute(bool horizontally)
    {
        var moving = document.TopSelection();
        if (moving.Count < 3)
        {
            context.Notices.Say(context.Strings.Said("designer_editing.select_three"));
            return;
        }

        float Low(UIComponent component) => horizontally ? component.Bounds.Min.X : component.Bounds.Min.Y;
        float Size(UIComponent component) => horizontally ? component.Bounds.Width : component.Bounds.Height;

        moving.Sort((a, b) => Low(a).CompareTo(Low(b)));

        float span = Low(moving[^1]) + Size(moving[^1]) - Low(moving[0]);
        float gap = (span - moving.Sum(Size)) / (moving.Count - 1);

        float at = Low(moving[0]);
        foreach (var component in moving)
        {
            float by = at - Low(component);
            component.Position += horizontally ? new Vector2(by, 0) : new Vector2(0, by);
            at += Size(component) + gap;
        }

        codeDirty = inspectorDirty = true;
        context.Notices.Say(context.Strings.Said(horizontally ? "designer_editing.spaced_across" : "designer_editing.spaced_up_down", ("count", moving.Count.ToString())));
    }

    internal void Select(UIComponent? component)
    {
        document.Selected = component;

        // The UI marks it out itself, the same way the layout debugger marks what the pointer is over
        MarkSelection();
    }

    internal void Restored(string what)
    {
        // The layout was built again from what it was, everything on screen that is about it is out of date
        MarkSelection();
        tabsDirty = treeDirty = inspectorDirty = codeDirty = true;

        context.Notices.Say(context.Strings.Said("designer_editing.restored", ("what", what), ("count", document.UndoCount.ToString())));
    }

    /// <summary>
    /// Helper method to move everything that's selected by a pixel of the layout, or by a good few with shift held.
    /// </summary>
    private void Nudge(int x, int y)
    {
        var moving = document.TopSelection();
        if (moving.Count == 0)
            return;

        var keyboard = context.Keyboard;
        bool far = keyboard.IsDown(Horizon.Input.Key.ShiftLeft) || keyboard.IsDown(Horizon.Input.Key.ShiftRight);

        foreach (var selected in moving)
            selected.Position += new Vector2(x, y) * (far ? BIG_NUDGE : 1.0f);
        codeDirty = inspectorDirty = true;
    }

    /// <summary>Notes the layout as a step to come back to once a change has been left alone for a moment with the pointer up.</summary>
    internal void UpdateRecord(float dt)
    {
        TickSplitCodeAutoApply(dt);

        if (recordPending && !compositor.Pointer.Down && (settleTimer -= dt) <= 0.0f)
        {
            recordPending = false;
            if (document.Record())
                ForgetUndoneTexts();
        }
    }
}
