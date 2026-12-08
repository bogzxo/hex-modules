using System.Numerics;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// Content builders for individual Agents view rows: welcome prompt suggestions, markdown documents and incremental
// streaming updates, user prompt bubbles, running tool/group timer ticks, link resolution, and layout fit wiring.
internal sealed partial class AgenticController
{
    // The widest a bubble of what was asked is, of the width there is
    private const float AGENTS_BUBBLE = 0.86f;

    private static readonly (string Key, string Icon)[] WELCOME_PROMPTS =
    [
        ("agents_panel.try_map", "map"),
        ("agents_panel.try_explain", "file-code"),
        ("agents_panel.try_tests", "beaker")
    ];

    // The time of every tool that's still running, counted up as it goes without its row being made again
    private readonly Dictionary<HexAgentEntry, Label> agentsRunningTimes = [];
    private readonly Dictionary<HexAgentEntry, int> runningSecondsShown = [];
    private readonly Dictionary<HexAgentEntry, int> groupTenthsShown = [];

    // Incremental markdown state for the active streaming Text/Thinking row so completed paragraphs above the tail
    // are kept in place and never re-parsed when only the tail grows
    private (HexAgentEntry Entry, Panel Row, StackPanel Written, int StableEnd, int StableChildren, bool Thinking, UIEdges Padding)? agentStreamState;

    private List<Action<float>>? agentFitsMaking;
    private bool agentCollectingFits;

    private static string HexColour(Vector4 colour) => DawnScene.HexColour(colour);

    private static void Empty(UIComponent of)
    {
        for (int i = of.Children.Count - 1; i >= 0; i--)
            of.Remove(of.Children[i]);
    }

    private static Label Text(string text, float scale = 0.16f, bool dim = false, bool markdown = false) =>
        new() { Text = text, TextScale = scale, Dim = dim, Wrap = true, Markdown = markdown, Fill = UIFill.Horizontal, Align = Origin.TopLeft };

    /// <summary>Something of the row being made that follows the width, run now and again whenever the width moves.</summary>
    private void FollowWidth(Action<float> fit)
    {
        fit(AgentsWidth());
        if (agentCollectingFits)
            (agentFitsMaking ??= []).Add(fit);
    }

    // A row made with what of it follows the width kept by it
    private UIComponent FittedRowOf(HexAgentChat chat, HexAgentEntry entry, bool endsTurn = true, int index = -1)
    {
        agentFitsMaking = null;
        agentCollectingFits = true;
        try
        {
            UIComponent row = RowOf(chat, entry, index);
            // The last row of a turn that's over has the turn's line under it, how long it took, its calls and its files
            if (endsTurn && TurnFooter(chat, entry, index) is { } footer)
            {
                var both = new StackPanel { Fill = UIFill.Horizontal, Spacing = 6 };
                both.Add(row);
                both.Add(footer);
                row = both;
            }
            if (agentFitsMaking is { Count: > 0 } fits)
                agentRowFits[row] = fits;
            // Right-clicked, what it says can be copied, or opened as text to pick any part of it out
            row.OnContextMenu ??= at => ContextMenu.Show(chrome, at, AgentRowMenu(chat, entry));
            return row;
        }
        finally
        {
            agentFitsMaking = null;
            agentCollectingFits = false;
        }
    }

    // An empty chat, what it's for and a few things to ask to start from, coming in one after another
    private void DrawAgentWelcome()
    {
        if (!CanComposeAgent())
        {
            agentsRows.Add(Text(Said("agents_panel.setup_title"), 0.17f));
            string? selected = AgentFor(agentChat);
            string explanation = selected is not null && extensions.AgentRuns.TryGetValue(selected, out var run)
                ? Said("agents_panel.setup_program", ("program", HexExtensions.Text(run.Run, "program") ?? selected))
                : Said("agents_panel.no_agents");
            agentsRows.Add(Text(UIRichText.Literal(explanation), 0.125f, dim: true));
            var browse = WelcomeAction(Said("agents_panel.browse"), "extensions", BrowseAgentExtensions);
            browse.Fill = UIFill.None;
            browse.Size = new Vector2(144, 34);
            browse.Anchor = Origin.Left;
            browse.Pivot = Origin.Left;
            browse.Primary = true;
            agentsRows.Add(browse);
            agentsRows.Add(Text(Said("agents_panel.draft_hint"), 0.125f, dim: true));
            return;
        }
        agentsRows.Add(Text(Said("agents_panel.welcome_title"), 0.17f));
        agentsRows.Add(Text(Said("agents_panel.welcome_hint"), 0.15f, dim: true));
        for (int i = 0; i < WELCOME_PROMPTS.Length; i++)
        {
            var (key, icon) = WELCOME_PROMPTS[i];
            string asked = Said(key);
            agentsRows.Add(WelcomeAction(asked, icon, () =>
            {
                agentDraftContext = null;
                agentsInput.Text = asked;
                agentsInput.Focus();
            }));
        }
    }

    private static Button WelcomeAction(string label, string icon, Action pressed) => new()
    {
        Label = label, Icon = icon, Style = "button_flat", Align = Origin.Left,
        LabelScale = 0.135f, Size = new Vector2(0, 36), Fill = UIFill.Horizontal,
        Animated = false, OnPressed = pressed
    };

    private UIComponent RowOf(HexAgentChat chat, HexAgentEntry entry, int index = -1)
    {
        UISkin? skin = Skin;
        switch (entry.Kind)
        {
            case HexAgentEntryKind.User:
                return Bubble(entry, skin);

            case HexAgentEntryKind.Text:
            {
                // A picture it links fills the chat beneath its words. A click opens it full screen.
                bool trackStream = chat.Running && ReferenceEquals(chat.Entries[^1], entry);
                UIComponent said = AgentMarkdown(entry.Text, thinking: false, trackStream ? entry : null);
                if (ChatContentPictures(PicturesIn(entry.Text, asked: false)) is not { } pictures)
                    return said;
                agentStreamState = null;
                var both = new StackPanel { Fill = UIFill.Horizontal, Spacing = 4 };
                both.Add(said);
                both.Add(pictures);
                return both;
            }

            case HexAgentEntryKind.Thinking:
                return AgentMarkdown(entry.Text, thinking: true, chat.Running && ReferenceEquals(chat.Entries[^1], entry) ? entry : null);

            case HexAgentEntryKind.Note:
                return new Panel { Fill = UIFill.Horizontal, Padding = new UIEdges(2, 0, 2, 0) }.With(Text(NoteText(entry.Text), 0.125f, dim: true));

            case HexAgentEntryKind.Error:
            {
                Vector4 error = skin?.Palette.Error ?? new Vector4(1, 0.35f, 0.35f, 1);
                // The words in the text colour, readable on the tint, the icon saying it's an error, and what to do about it
                // when it's what the chat ended on
                var card = new Panel { Fill = UIFill.Horizontal, Color = error with { W = 0.1f }, Radius = 6, Padding = new UIEdges(9, 6, 9, 6) };
                var inside = card.Add(new StackPanel { Fill = UIFill.Horizontal, Spacing = 4 });
                inside.Add(Text($"[color:{HexColour(error)}]$(error)[/color] {UIRichText.Literal(entry.Text)}", 0.135f));
                if (chat.Entries.Count > 0 && ReferenceEquals(chat.Entries[^1], entry))
                {
                    var actions = inside.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 4, Size = new Vector2(0, 26), Anchor = Origin.Left, Pivot = Origin.Left });
                    actions.Add(new Button { Label = Said("agents_panel.error_retry"), Icon = "refresh", Style = "button_flat", Tone = UITone.Info, Size = new Vector2(104, 26), LabelScale = 0.125f, Animated = false, OnPressed = () => { if (agentChat == chat) RetryAgent(); } });
                    actions.Add(new Button { Label = Said("agents_panel.error_copy"), Icon = "copy", Style = "button_flat", Size = new Vector2(108, 26), LabelScale = 0.125f, Animated = false, OnPressed = () => { UICompositor.Copy(entry.Text); Say(Said("agents_panel.error_copied")); } });
                }
                return card;
            }

            case HexAgentEntryKind.Approval:
                return ApprovalRow(chat, entry, skin);

            case HexAgentEntryKind.Question:
                return QuestionRow(chat, entry, skin);

            default:
            {
                UIComponent call = Groupable(entry) ? ToolGroupRow(chat, entry, skin, index) : ToolRow(chat, entry, skin);
                // Pictures it was asked to show, under its row the way a pasted one is under the bubble, see hex_show_image,
                // and a graphic, its SVG drawn, see hex_show_graphic
                if (!ShowsPictures(entry) || entry.State != HexAgentToolState.Done || entry.Output is not { } shown
                    || (entry.ToolName!.EndsWith("hex_show_graphic", StringComparison.Ordinal) ? GraphicStrip(shown) : ChatContentPictures(PicturesIn(shown, asked: false))) is not { } pictures)
                    return call;
                var both = new StackPanel { Fill = UIFill.Horizontal, Spacing = 4 };
                both.Add(call);
                both.Add(pictures);
                return both;
            }
        }
    }

    private UIComponent AgentMarkdown(string text, bool thinking, HexAgentEntry? streamingEntry = null)
    {
        var padding = thinking ? new UIEdges(10, 3, 10, 6) : new UIEdges(6, 8, 8, 10);
        var panel = new Panel { Fill = UIFill.Horizontal, Padding = padding };
        var written = panel.Add(new StackPanel { Fill = UIFill.Horizontal, Spacing = 4, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft });
        // Replies are documents, including their tables and code blocks, rather than one compact label. One with an SVG
        // picture in it is written whole each time, its picture found again by what it says (DawnScene.AgentsPanel.Svg)
        if (streamingEntry is not null && (thinking || !HexAgentSvg.MayHave(text)))
        {
            int stableEnd = HexAgentRows.StableMarkdownSplit(text);
            int stableChildren = 0;
            if (stableEnd > 0)
            {
                string stable = stableEnd == text.Length ? text : text[..stableEnd];
                WriteMarkdown(written, WithPlacesIfPossible(stable), string.Empty);
                stableChildren = written.Children.Count;
            }
            // After the settled paragraphs, not in their place: a plain write empties the panel first, which left a long reply
            // showing only what came after its last blank line for as long as its row stood
            if (stableEnd < text.Length)
            {
                string tail = stableEnd == 0 ? text : text[stableEnd..];
                WriteMarkdown(written, WithPlacesIfPossible(tail), string.Empty, append: true);
            }
            WireAgentMarkdownChildren(written, 0, thinking);
            agentStreamState = (streamingEntry, panel, written, stableEnd, stableChildren, thinking, padding);
        }
        else
        {
            WriteAgentMarkdown(written, text, thinking);
            WireAgentMarkdownChildren(written, 0, thinking);
        }
        FollowWidth(width => FitWritten(written, MathF.Max(32, width - padding.Total.X), keepWidth: true));
        return panel;
    }

    /// <summary>
    /// Updates only the unstable tail paragraph of the active streaming markdown row, keeping already-completed
    /// paragraphs above it untouched. Returns false if the row needs a full rebuild (e.g. a linked picture appeared).
    /// </summary>
    private bool TryUpdateStreamingMarkdown(HexAgentEntry entry)
    {
        if (agentStreamState is not { } state || !ReferenceEquals(state.Entry, entry))
            return false;
        string text = entry.Text;
        if (text.Length < state.StableEnd)
            return false;
        // Linked pictures need a PictureStrip wrapper outside the markdown panel, fall back to full rebuild
        if (!state.Thinking && text.Contains("![", StringComparison.Ordinal) && PicturesIn(text, asked: false).Count > 0)
            return false;
        // So does an SVG picture coming, its block is drawn as a picture once it's closed
        if (!state.Thinking && HexAgentSvg.MayHave(text))
            return false;

        StackPanel written = state.Written;
        int fromChild = Math.Min(state.StableChildren, written.Children.Count);
        for (int i = written.Children.Count - 1; i >= fromChild; i--)
            written.Remove(written.Children[i]);

        int newStableEnd = HexAgentRows.StableMarkdownSplit(text, state.StableEnd);
        if (newStableEnd < state.StableEnd)
            newStableEnd = state.StableEnd;

        int newStableChildren = fromChild;
        if (newStableEnd > state.StableEnd)
        {
            string settled = state.StableEnd == 0 && newStableEnd == text.Length ? text : text[state.StableEnd..newStableEnd];
            WriteMarkdown(written, WithPlacesIfPossible(settled), string.Empty, append: true);
            newStableChildren = written.Children.Count;
        }
        if (newStableEnd < text.Length)
        {
            string tail = newStableEnd == 0 ? text : text[newStableEnd..];
            WriteMarkdown(written, WithPlacesIfPossible(tail), string.Empty, append: true);
        }

        WireAgentMarkdownChildren(written, fromChild, state.Thinking);
        FitWritten(written, MathF.Max(32, AgentsWidth() - state.Padding.Total.X), keepWidth: true);
        agentStreamState = state with { StableEnd = newStableEnd, StableChildren = newStableChildren };
        return true;
    }

    // PlaceInText and CodePlace require both a colon+digit line number and a file-extension dot.
    private string WithPlacesIfPossible(string text) =>
        HasColonDigit(text) && text.Contains('.') ? WithPlaces(text) : text;

    private void WireAgentMarkdownChildren(StackPanel written, int fromIndex, bool thinking)
    {
        for (int i = fromIndex; i < written.Children.Count; i++)
            WireAgentMarkdownSubtree(written.Children[i], thinking);
    }

    // Zero-allocation recursive walk replacing Descendants(root) on every streaming update
    private void WireAgentMarkdownSubtree(UIComponent component, bool thinking)
    {
        if (component is Label label)
        {
            label.OnLink = OpenAgentLink;
            label.Dim = thinking;
        }
        else if (component is INotebookTablePanel table)
            table.StripComponent.Visible = false;

        IReadOnlyList<UIComponent> children = component.Children;
        for (int i = 0; i < children.Count; i++)
            WireAgentMarkdownSubtree(children[i], thinking);
    }

    // What was asked, a raised bubble at the right, as wide as its longest line and no wider than most of the room
    private UIComponent Bubble(HexAgentEntry entry, UISkin? skin)
    {
        Vector4 raised = skin?.Palette.Raised ?? new Vector4(1, 1, 1, 0.08f);
        (string asked, string? with) = entry.AskedText is { } instruction
            ? (instruction, entry.ContextLocation) : SplitAsked(entry.Text);
        string shown = UIRichText.Literal(asked);
        string? under = with is null ? null : UIRichText.Literal(Said("agents_panel.with_file", ("where", with)));

        // Asked while the agent worked, it says so until the agent takes it in, or that it never did
        string? state = entry.Queued ? Said("agents_panel.queued") : entry.Unheard ? Said("agents_panel.unheard") : null;
        if (state is not null)
            under = under is null ? UIRichText.Literal(state) : $"{under}  ·  {UIRichText.Literal(state)}";
        const float scale = 0.17f, padding = 36.0f;
        float longest = float.MaxValue;
        if (skin is not null)
        {
            longest = 0.0f;
            ReadOnlySpan<char> span = shown.AsSpan();
            while (true)
            {
                int nl = span.IndexOf('\n');
                ReadOnlySpan<char> line = nl < 0 ? span : span[..nl];
                float w = skin.Font.MeasureLine(line, scale, UITextStyle.None, default);
                if (w > longest)
                    longest = w;
                if (nl < 0)
                    break;
                span = span[(nl + 1)..];
            }
            longest += padding;
            if (under is not null)
                longest = Math.Max(longest, skin.Font.MeasureLine(under, 0.125f, UITextStyle.None, default) + padding);
        }

        var holder = new Panel { Fill = UIFill.Horizontal };
        var bubble = holder.Add(new Panel
        {
            Anchor = Origin.Right,
            Pivot = Origin.Right,
            Size = Vector2.Zero,
            Color = skin is null ? raised : Vector4.Lerp(raised, skin.AccentColor with { W = 1 }, 0.08f),
            Radius = 10,
            Padding = new UIEdges(13, 10, 13, 10)
        });
        // The widest it may be is kept over the narrowest, a side bar narrower than that as Hex comes up made the clamp throw
        FollowWidth(width => bubble.Size = new Vector2(Math.Clamp(longest, 60.0f, Math.Max(64.0f, (width - 12.0f) * AGENTS_BUBBLE)), 0));
        var stack = bubble.Add(new StackPanel { Fill = UIFill.Horizontal, Spacing = 2 });
        stack.Add(Text(shown, scale));
        if (under is not null)
            stack.Add(Text(under, 0.125f, dim: true));

        // The pictures pasted with it, small under the words, the bubble as wide as they need
        if (PictureStrip(PicturesIn(entry.Text, asked: true), Origin.Left) is StackPanel pictures)
        {
            float wide = pictures.Spacing * (pictures.Children.Count - 1);
            for (int p = 0; p < pictures.Children.Count; p++)
                wide += pictures.Children[p].Size.X;
            longest = Math.Max(longest == float.MaxValue ? 0 : longest, wide + padding);
            stack.Add(pictures);
        }

        // Held by Hex for the agent, it can go now rather than when the agent next says something, or back to the box;
        // even after flushing to stdin, keep "Send now" available while still queued so a running tool can be interrupted.
        bool isHeld = entry.Queued && IsHeld(entry);
        bool canSendNow = CanSendQueuedNow(agentChat, entry);
        if (canSendNow || isHeld)
        {
            var actions = stack.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 4, Size = new Vector2(0, 24) });
            if (canSendNow)
                actions.Add(new Button { Label = Said("agents_panel.send_now"), Icon = "send", Style = "button_flat", Tone = UITone.Accent, Tinted = true, Size = new Vector2(104, 24), LabelScale = 0.125f, Animated = false, OnPressed = () => SendHeldNow(entry) });
            if (isHeld)
                actions.Add(new Button { Label = Said("agents_panel.edit_short"), Icon = "edit", Style = "button_flat", Tone = UITone.Info, Size = new Vector2(70, 24), LabelScale = 0.125f, Animated = false, OnPressed = () => EditHeld(entry) });
        }

        if (entry.Queued || entry.Unheard)
            bubble.Opacity = 0.6f;
        return holder;
    }

    private static string RunningSeconds(double seconds) => HexAgentRows.SmallInt((int)seconds);

    /// <summary>The times of the tools still running brought up to now, a few times a second.</summary>
    private void TickRunningTimes()
    {
        if (agentsRunningTimes.Count > 0)
        {
            foreach (var (entry, label) in agentsRunningTimes)
            {
                // Whole seconds, so the label is written (and laid out) once a second, not ten times
                if (entry.State != HexAgentToolState.Running)
                    continue;
                int seconds = (int)entry.Seconds;
                if (seconds != runningSecondsShown.GetValueOrDefault(entry, -1))
                {
                    runningSecondsShown[entry] = seconds;
                    label.Text = Said("agents_panel.tool_running", ("seconds", HexAgentRows.SmallInt(seconds)));
                }
            }
        }

        // A group's time, how long any of its calls was going, going on while one of them runs
        if (agentsGroupTimes.Count > 0)
        {
            foreach (var (first, (time, calls)) in agentsGroupTimes)
            {
                double seconds = GroupSeconds(calls);
                int tenths = (int)Math.Round(seconds * 10.0);
                if (tenths != groupTenthsShown.GetValueOrDefault(first, -1))
                {
                    groupTenthsShown[first] = tenths;
                    time.Text = HexAgentRows.FormatTenthsSeconds(seconds);
                }
            }
        }

        if (agentsQuestionTimes.Count > 0)
            TickQuestionTimes();
    }

    // What was asked split from the file put in front of it, which the bubble says under it rather than in it
    private static (string Asked, string? With) SplitAsked(string text)
    {
        const string marker = "\n\n---\n";
        int at = text.IndexOf(marker, StringComparison.Ordinal);
        if (!text.StartsWith("[from ", StringComparison.Ordinal) || at < 0)
            return (text, null);
        int close = text.IndexOf(']');
        return (text[(at + marker.Length)..], close > 6 ? text[6..close] : null);
    }

    private void OpenAgentLink(string target)
    {
        target = target.Trim();
        if (Uri.TryCreate(target, UriKind.Absolute, out Uri? url) && url.Scheme is "http" or "https")
        {
            OpenInBrowser(url.AbsoluteUri);
            return;
        }

        int line = 0, column = 0;
        if (TakeAgentLinkNumber(ref target, ':', out int last))
        {
            if (TakeAgentLinkNumber(ref target, ':', out line))
                column = last;
            else
                line = last;
        }
        else
            TakeAgentLinkNumber(ref target, '#', out line);

        if (AgentFilePath(target) is { } full)
        {
            OpenAt(full, Math.Max(0, line - 1), Math.Max(0, column - 1));
            SwitchFace(Hex.Shell.HexFace.Dawn);
        }
    }

    private static bool TakeAgentLinkNumber(ref string path, char separator, out int number)
    {
        number = 0;
        int at = path.LastIndexOf(separator);
        int first = separator == '#' ? at + 2 : at + 1;
        if (at <= 1 || first >= path.Length || (separator == '#' && path[at + 1] != 'L')
            || !int.TryParse(path.AsSpan(first), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number))
            return false;

        path = path[..at];
        return true;
    }

    private string? AgentFilePath(string path)
    {
        if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(path, UriKind.Absolute, out Uri? file) || !file.IsFile)
                return null;
            path = file.LocalPath;
        }

        // The Markdown file links emitted by agents on Windows can start with a slash before the drive.
        if (OperatingSystem.IsWindows() && path.Length > 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':')
            path = path[1..];

        try
        {
            string full = McpPath(path);
            if (File.Exists(full))
                return full;
            if (path.Contains('%'))
            {
                full = McpPath(Uri.UnescapeDataString(path));
                if (File.Exists(full))
                    return full;
            }
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            // The link is neither a web URL nor a valid path on this platform.
        }

        return null;
    }
}
