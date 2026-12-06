using System.Globalization;
using System.Numerics;

using Hex.Shell;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Skinning;

using Hex.Dawn;

namespace Hex.Module.Agentic;

/// <summary>Which of a plan's steps the Plan tab lists.</summary>
internal enum NoonPlanFilter
{
    // What's going, what's stuck and what's next, the steps done folded under them
    Open,
    Blocked,
    // Newest first, the dropped ones after them
    Done,
    // Every step in the plan's order
    All
}

// Agentic's Plan tab as a plan manager rather than a log. A long session left dozens of done rows over the one step going
// on, so the tab reads from what's now: a head with the plan's title, how far it got and its counts, then the step going
// on, the blocked ones with their reasons (they want the person), the steps next in order and a box to add one. The steps
// done fold into one row, newest first when opened, and an earlier task's steps (put aside when the agent began a new
// plan, or the person cleared what was done) fold under that. Dropped steps show only under Done and All.
//
// The person can manage it too: a step's row opens its details (the note, who has it, its files) with its next move, and
// its menu marks it, edits it, moves it or drops it. The plan is the agent's as well, so what the person changed is told
// to it, with their next message or, while it works, as a message it takes in (hex_plan_read shows it the plan).
internal sealed partial class AgenticController
{
    private readonly record struct NoonPlanColours(string Dim, string Warn, string Success, string Accent);

    private NoonPlanFilter noonPlanFilter = NoonPlanFilter.Open;
    private bool noonPlanDoneShown, noonPlanEarlierShown;

    // The step with its details out, for the chat it's of
    private string? noonPlanOpened;
    private int noonPlanOpenedChat = -1;

    // The box adding a step, kept across redraws so what's being typed isn't lost as the agents move
    private TextBox? noonPlanAdd;

    // Reusable buffers to avoid per-draw LINQ and closure allocations
    private readonly List<(HexPlanItem Item, int Index)> noonPlanDoneBuffer = [];
    private readonly List<int> planToldIdsBuffer = [];

    // What the person changed of each chat's plan and not yet told its agent, and when they last did
    private readonly Dictionary<int, List<string>> planTold = [];
    private long planToldAt;
    private const long PLAN_TOLD_QUIET_MS = 1500;

    private const float PLAN_ROW = 28.0f, PLAN_ROW_NOTE = 46.0f, PLAN_TEXT = 0.14f, PLAN_SMALL = 0.125f;

    /// <summary>The Plan tab drawn again on the next tick, at once rather than after the few-times-a-second wait.</summary>
    private void RedrawPlan()
    {
        noonStageDrawn = NOT_DRAWN;
        noonStageShown = -1;
    }

    private void DrawPlan()
    {
        ClearRows(noonPlanRows);
        HexAgentChat? chat = agentChat;
        if (HexAgentPlan.Of(chat) is not { } plan || (plan.Items.Count == 0 && plan.Earlier.Count == 0))
        {
            StageEmpty(noonPlanRows, "checklist", Said("noon.plan_empty"), CanComposeAgent() ? (Said("noon.plan_ask"), "edit", AskForPlan) : null);
            return;
        }

        if (noonPlanOpenedChat != (chat?.Id ?? -1))
        {
            noonPlanOpened = null;
            noonPlanOpenedChat = chat?.Id ?? -1;
        }

        int doing = 0, blocked = 0, pending = 0, done = 0, dropped = 0;
        foreach (HexPlanItem item in plan.Items)
        {
            switch (item.State)
            {
                case HexPlanState.Doing: doing++; break;
                case HexPlanState.Blocked: blocked++; break;
                case HexPlanState.Done: done++; break;
                case HexPlanState.Dropped: dropped++; break;
                default: pending++; break;
            }
        }

        UISkin? skin = Skin;
        NoonPlanColours colours = new(
            Dim: HexColour(skin?.Palette.DimText ?? new Vector4(0.6f, 0.6f, 0.6f, 1.0f)),
            Warn: HexColour(skin?.Palette.Warning ?? new Vector4(1.0f, 0.78f, 0.3f, 1.0f)),
            Success: HexColour(skin?.Palette.Success ?? new Vector4(0.36f, 0.85f, 0.45f, 1.0f)),
            Accent: HexColour(AccentText(skin)));

        PlanHead(chat, plan, doing, blocked, pending, done, dropped);
        PlanWaiting(chat, plan, doing, pending);
        PlanFilters(doing + blocked + pending, blocked, done + dropped, plan.Items.Count);

        switch (noonPlanFilter)
        {
            case NoonPlanFilter.Blocked:
                if (blocked == 0)
                    PlanNothing(Said("noon.plan_none_blocked"));
                foreach (HexPlanItem item in plan.Items)
                    if (item.State == HexPlanState.Blocked)
                        PlanRow(noonPlanRows, chat, plan, item, null, colours);
                break;
            case NoonPlanFilter.Done:
                if (done + dropped == 0)
                    PlanNothing(Said("noon.plan_none_done"));
                List<(HexPlanItem Item, int Index)> doneItems = DoneNewestFirst(plan.Items);
                for (int i = 0; i < doneItems.Count; i++)
                    PlanRow(noonPlanRows, chat, plan, doneItems[i].Item, null, colours);
                doneItems.Clear();
                for (int i = plan.Items.Count - 1; i >= 0; i--)
                    if (plan.Items[i].State == HexPlanState.Dropped)
                        PlanRow(noonPlanRows, chat, plan, plan.Items[i], null, colours);
                PlanEarlier(plan, colours);
                break;
            case NoonPlanFilter.All:
                for (int i = 0; i < plan.Items.Count; i++)
                    PlanRow(noonPlanRows, chat, plan, plan.Items[i], null, colours);
                PlanAddBox(chat);
                PlanEarlier(plan, colours);
                break;
            default:
                PlanOpen(chat, plan, doing, blocked, pending, done, colours);
                break;
        }
    }

    // What's open: the step going on leading, the blocked ones wanting the person, then what's next and the steps done folded
    private void PlanOpen(HexAgentChat? chat, HexAgentPlan plan, int doing, int blocked, int pending, int done, NoonPlanColours colours)
    {
        if (doing > 0)
        {
            PlanSection(Said("noon.plan_now"), doing);
            foreach (HexPlanItem item in plan.Items)
                if (item.State == HexPlanState.Doing)
                    PlanRow(noonPlanRows, chat, plan, item, null, colours);
        }

        if (blocked > 0)
        {
            PlanSection(Said("noon.plan_attention"), blocked);
            foreach (HexPlanItem item in plan.Items)
                if (item.State == HexPlanState.Blocked)
                    PlanRow(noonPlanRows, chat, plan, item, null, colours);
        }

        PlanSection(Said("noon.plan_next"), pending);
        int number = 0;
        foreach (HexPlanItem item in plan.Items)
            if (item.State == HexPlanState.Pending)
                PlanRow(noonPlanRows, chat, plan, item, ++number, colours);
        if (doing + blocked + pending == 0)
            PlanNothing(Said("noon.plan_none_open"));
        PlanAddBox(chat);

        if (done > 0)
        {
            PlanFold(Said("noon.plan_done_fold", ("count", done.ToString(CultureInfo.InvariantCulture))), "pass", noonPlanDoneShown, () => noonPlanDoneShown = !noonPlanDoneShown);
            if (noonPlanDoneShown)
            {
                List<(HexPlanItem Item, int Index)> doneItems = DoneNewestFirst(plan.Items);
                for (int i = 0; i < doneItems.Count; i++)
                    PlanRow(noonPlanRows, chat, plan, doneItems[i].Item, null, colours);
                doneItems.Clear();
            }
        }

        PlanEarlier(plan, colours);
    }

    // The steps done, the last done first, those done before times were kept by their place, the later in the plan first
    private List<(HexPlanItem Item, int Index)> DoneNewestFirst(IReadOnlyList<HexPlanItem> items)
    {
        noonPlanDoneBuffer.Clear();
        for (int i = 0; i < items.Count; i++)
            if (items[i].State == HexPlanState.Done)
                noonPlanDoneBuffer.Add((items[i], i));
        noonPlanDoneBuffer.Sort(static (a, b) =>
        {
            int byTime = b.Item.DoneAt.CompareTo(a.Item.DoneAt);
            return byTime != 0 ? byTime : b.Index.CompareTo(a.Index);
        });
        return noonPlanDoneBuffer;
    }

    // The head of the plan, a card with its title, how far it got as a bar and its counts as badges, and its menu
    private void PlanHead(HexAgentChat? chat, HexAgentPlan plan, int doing, int blocked, int pending, int done, int dropped)
    {
        UISkin? skin = Skin;
        var card = noonPlanRows.Add(PlanCard(skin?.BorderColor ?? Vector4.Zero));
        var top = card.Add(new Panel { Fill = UIFill.Horizontal, Size = new Vector2(0, 26), Color = Vector4.Zero });
        string title = plan.Title is { Length: > 0 } named ? named : Said("noon.plan_untitled");
        top.Add(new Label
        {
            Text = UIRichText.Literal(Fit(title, PlanWidth() - 70, 0.17f)),
            TextScale = 0.17f,
            Bold = true,
            Align = Origin.Left,
            Anchor = Origin.Left,
            Pivot = Origin.Left,
            Tooltip = title
        });
        var menu = top.Add(new Button
        {
            Icon = "ellipsis",
            Style = "button_flat",
            Size = new Vector2(26, 24),
            Anchor = Origin.Right,
            Pivot = Origin.Right,
            Animated = false,
            Tooltip = Said("noon.plan_menu_tip")
        });
        menu.OnPressed = () => ContextMenu.Show(chrome, menu.Bounds.PointAt(Origin.BottomLeft), PlanMenu(chat, plan));

        int all = plan.Items.Count;
        var counts = card.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 6, Size = new Vector2(0, 20), Anchor = Origin.Left, Pivot = Origin.Left });
        counts.Add(new Label
        {
            Text = UIRichText.Literal(Said("noon.plan_progress", ("done", done.ToString(CultureInfo.InvariantCulture)), ("all", all.ToString(CultureInfo.InvariantCulture)))),
            TextScale = PLAN_TEXT,
            Dim = true,
            Align = Origin.Left
        });
        PlanBadge(counts, doing, "noon.plan_count_doing", UIBadgeTone.Info, chat?.Running == true);
        PlanBadge(counts, blocked, "noon.plan_count_blocked", UIBadgeTone.Warning, false);
        PlanBadge(counts, pending, "noon.plan_count_pending", UIBadgeTone.Neutral, false);
        PlanBadge(counts, dropped, "noon.plan_count_dropped", UIBadgeTone.Neutral, false);

        // Steps done are good news the whole way, green, not the context's green to amber to red
        // An empty track for none done, the bar's least width read as a step done
        if (all > 0)
        {
            Panel bar = card.Add(ContextBar((float)done / all, PlanWidth() - 24, skin?.Palette.Success ?? new Vector4(0.35f, 0.75f, 0.45f, 1.0f)));
            if (done == 0)
                foreach (UIComponent fill in bar.Children)
                    fill.Visible = false;
        }

        // What the person changed and the agent hasn't heard yet, and when it will
        if (chat is not null && planTold.ContainsKey(chat.Id))
            card.Add(ContextText(Said(chat.Running ? "noon.plan_told_running" : "noon.plan_told_next"), dim: true));
    }

    private static void PlanBadge(StackPanel into, int count, string key, UIBadgeTone tone, bool pulse)
    {
        if (count > 0)
            into.Add(new Badge { Text = Said(key, ("count", count.ToString(CultureInfo.InvariantCulture))), Tone = tone, Dot = pulse, Pulse = pulse, TextScale = 0.11f, Anchor = Origin.Left, Pivot = Origin.Left });
    }

    private StackPanel PlanCard(Vector4 outline) => new()
    {
        Fill = UIFill.Horizontal,
        Spacing = 6,
        Padding = new UIEdges(12, 10, 12, 10),
        Radius = 8,
        Color = (Skin?.Palette.Field ?? new Vector4(0.1f, 0.1f, 0.12f, 1.0f)) with { W = 0.6f },
        Outline = outline
    };

    // A plan the agent stopped on, steps still to do and none being done, waits for the person's go: asking for a plan tells
    // it to. Go says so in the chat, Change the plan puts words in the box to be finished
    private void PlanWaiting(HexAgentChat? shown, HexAgentPlan plan, int doing, int pending)
    {
        if (shown is not { Running: false } chat || pending == 0 || doing > 0)
            return;

        // Greyed out where nothing can be sent, an agent system not installed
        bool can = CanComposeAgent();
        var row = noonPlanRows.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 8, Size = new Vector2(0, 30), Anchor = Origin.Left, Pivot = Origin.Left });
        row.Add(new Button
        {
            Label = Said("noon.plan_go"),
            Icon = "play",
            Primary = true,
            Enabled = can,
            Size = new Vector2(84, 28),
            LabelScale = 0.13f,
            Animated = false,
            OnPressed = () =>
            {
                if (agentChat != chat || chat.Running)
                    return;
                ShowStage(NoonStage.Chat);
                agentsInput.Text = Said("noon.plan_go_text");
                SendToAgent();
            }
        });
        string change = Said("noon.plan_change");
        row.Add(new Button
        {
            Label = change,
            Icon = "edit",
            Style = "button_flat",
            Enabled = can,
            Size = new Vector2(ButtonWidth(change, 0.13f), 28),
            LabelScale = 0.13f,
            Animated = false,
            OnPressed = () =>
            {
                ShowStage(NoonStage.Chat);
                agentsInput.Text = Said("noon.plan_change_text");
                agentsInput.Focus();
            }
        });
        row.Add(new Label { Text = UIRichText.Literal(Said("noon.plan_waiting")), TextScale = PLAN_TEXT, Dim = true, Align = Origin.Left, Anchor = Origin.Left, Pivot = Origin.Left });
    }

    // The filters, a flat button each with its count, the one up marked
    private void PlanFilters(int open, int blocked, int done, int all)
    {
        var row = noonPlanRows.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 4, Size = new Vector2(0, 28), Anchor = Origin.Left, Pivot = Origin.Left });
        void Filter(NoonPlanFilter filter, string key, int count)
        {
            string label = $"{Said(key)}  {count.ToString(CultureInfo.InvariantCulture)}";
            row.Add(new Button
            {
                Label = label,
                Style = "button_flat",
                Selected = noonPlanFilter == filter,
                Size = new Vector2(ButtonWidth(label, 0.13f) - 14, 26),
                LabelScale = 0.13f,
                Animated = false,
                Tooltip = Said(key + "_tip"),
                OnPressed = () =>
                {
                    noonPlanFilter = filter;
                    RedrawPlan();
                }
            });
        }

        Filter(NoonPlanFilter.Open, "noon.plan_filter_open", open);
        Filter(NoonPlanFilter.Blocked, "noon.plan_filter_blocked", blocked);
        Filter(NoonPlanFilter.Done, "noon.plan_filter_done", done);
        Filter(NoonPlanFilter.All, "noon.plan_filter_all", all);
    }

    // A section's name over its steps, with how many
    private void PlanSection(string title, int count) =>
        noonPlanRows.Add(new Panel { Fill = UIFill.Horizontal, Size = new Vector2(0, 22), Padding = new UIEdges(4, 6, 0, 0), Color = Vector4.Zero })
            .With(new Label
            {
                Text = UIRichText.Literal($"{title}  {count.ToString(CultureInfo.InvariantCulture)}"),
                TextScale = 0.13f,
                Bold = true,
                Dim = true,
                Align = Origin.Left,
                Anchor = Origin.BottomLeft,
                Pivot = Origin.BottomLeft
            });

    private void PlanNothing(string text) =>
        noonPlanRows.Add(new Label { Text = UIRichText.Literal(text), TextScale = PLAN_TEXT, Dim = true, Wrap = true, Fill = UIFill.Horizontal, Align = Origin.Left, Padding = new UIEdges(10, 0, 0, 0) });

    // A row that folds what's under it away, its chevron saying which way
    private void PlanFold(string label, string icon, bool shown, Action toggle)
    {
        noonPlanRows.Add(new Button
        {
            Label = $"$({(shown ? "chevron-down" : "chevron-right")}) $({icon}) {UIRichText.Literal(label)}",
            Style = "button_flat",
            Align = Origin.Left,
            Fill = UIFill.Horizontal,
            Size = new Vector2(0, 26),
            LabelScale = 0.13f,
            Animated = false,
            Padding = new UIEdges(6, 0, 6, 0),
            OnPressed = () =>
            {
                toggle();
                RedrawPlan();
            }
        });
    }

    // The earlier tasks, folded, each its title over its steps once opened, the latest first
    private void PlanEarlier(HexAgentPlan plan, NoonPlanColours colours)
    {
        if (plan.Earlier.Count == 0)
            return;
        string count = plan.Earlier.Count.ToString(CultureInfo.InvariantCulture);
        PlanFold(Said(plan.Earlier.Count == 1 ? "noon.plan_earlier_one" : "noon.plan_earlier", ("count", count)), "history", noonPlanEarlierShown, () => noonPlanEarlierShown = !noonPlanEarlierShown);
        if (!noonPlanEarlierShown)
            return;

        string dim = colours.Dim;
        string tick = colours.Success;
        for (int s = plan.Earlier.Count - 1; s >= 0; s--)
        {
            HexPlanSection section = plan.Earlier[s];
            var card = noonPlanRows.Add(PlanCard(Vector4.Zero));
            string title = section.Title is { Length: > 0 } named ? named : Said("noon.plan_earlier_untitled");
            string when = section.At > 0 ? $"  [color:{dim}]{UIRichText.Literal(HexGit.Ago(DateTimeOffset.FromUnixTimeMilliseconds(section.At)))}[/color]" : string.Empty;
            card.Add(new Label { Text = $"[b]{UIRichText.Literal(Fit(title, PlanWidth() - 160, PLAN_TEXT))}[/b]{when}", TextScale = PLAN_TEXT, Align = Origin.Left, Fill = UIFill.Horizontal });
            foreach (HexPlanItem item in section.Items)
            {
                string mark = item.State == HexPlanState.Done ? $"[color:{tick}]$(pass-filled)[/color]" : "$(close)";
                card.Add(new Label
                {
                    Text = $"{mark} [color:{dim}]{UIRichText.Literal(item.Text)}[/color]",
                    TextScale = PLAN_SMALL + 0.005f,
                    Wrap = true,
                    Fill = UIFill.Horizontal,
                    Align = Origin.Left
                });
            }
        }
    }

    // The box a step is added with, under the steps next, Enter or its button adding it
    private void PlanAddBox(HexAgentChat? chat)
    {
        if (chat is null)
            return;
        var row = noonPlanRows.Add(new Panel { Fill = UIFill.Horizontal, Size = new Vector2(0, 30), Padding = new UIEdges(4, 2, 0, 2), Color = Vector4.Zero });
        noonPlanAdd ??= new TextBox { Fill = UIFill.Horizontal, Size = new Vector2(0, 26), MaxLength = 500, Placeholder = Said("noon.plan_add_hint") };
        noonPlanAdd.OnSubmitted = _ => AddPlanStep(chat);
        string label = Said("noon.plan_add");
        float width = ButtonWidth(label, 0.13f);
        var box = row.Add(new Panel { Fill = UIFill.Horizontal, Size = new Vector2(0, 26), Padding = new UIEdges(0, 0, width + 6, 0), Color = Vector4.Zero, Anchor = Origin.Left, Pivot = Origin.Left });
        // Off the row it was on before this draw, the rows were let go of but it was still theirs
        noonPlanAdd.Parent?.Remove(noonPlanAdd);
        box.Add(noonPlanAdd);
        row.Add(new Button
        {
            Label = label,
            Icon = "add",
            Style = "button_flat",
            Size = new Vector2(width, 26),
            LabelScale = 0.13f,
            Animated = false,
            Anchor = Origin.Right,
            Pivot = Origin.Right,
            OnPressed = () => AddPlanStep(chat)
        });
    }

    private void AddPlanStep(HexAgentChat chat)
    {
        if (noonPlanAdd is not { } box || box.Text.Trim() is not { Length: > 0 } text)
            return;
        string? id = null;
        if (EditPlan(chat, plan => plan.Added(text, out id), () => $"added {id} \"{OneLine(text, 120)}\" (pending)"))
        {
            box.Text = string.Empty;
            box.Focus();
        }
    }
}
