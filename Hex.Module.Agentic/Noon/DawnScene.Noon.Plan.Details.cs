using System.Globalization;
using System.Numerics;
using System.Text;

using Hex.Shell;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Skinning;

using Hex.Dawn;

namespace Hex.Module.Agentic;

internal sealed partial class AgenticController
{
    /// <summary>
    /// One step's row: its state's icon and words, who has it and when it was done, its note under it where it wants
    /// reading (going on or blocked), the row opening its details and its menu at the right.
    /// </summary>
    private void PlanRow(StackPanel into, HexAgentChat? chat, HexAgentPlan plan, HexPlanItem item, int? number, NoonPlanColours colours)
    {
        UISkin? skin = Skin;
        string dim = colours.Dim;
        string warn = colours.Warn;
        bool opened = item.Id is not null && noonPlanOpened == item.Id;
        bool lead = item.State is HexPlanState.Doing or HexPlanState.Blocked;
        string? note = lead && !opened ? item.Note : null;
        float width = PlanWidth();

        // The step going on is a card of its own in the accent, the one thing the tab leads with
        StackPanel holder = into;
        if (item.State == HexPlanState.Doing)
        {
            holder = into.Add(new StackPanel { Fill = UIFill.Horizontal, Spacing = 0, Padding = new UIEdges(2, 2, 2, 2), Radius = 8, Color = (skin?.AccentColor ?? Vector4.One) with { W = 0.08f }, Outline = (skin?.AccentColor ?? Vector4.One) with { W = 0.55f } });
            width -= 4;
        }

        var root = holder.Add(new Panel { Fill = UIFill.Horizontal, Size = new Vector2(0, note is null ? PLAN_ROW : PLAN_ROW_NOTE), Color = Vector4.Zero });
        var pick = root.Add(new Button { Style = "button_flat", Fill = UIFill.Both, Label = string.Empty, Animated = false, Selected = opened, Tooltip = Said(opened ? "noon.plan_row_close_tip" : "noon.plan_row_tip") });
        pick.OnPressed = () =>
        {
            noonPlanOpened = opened ? null : item.Id;
            RedrawPlan();
        };
        if (chat is not null)
            pick.OnContextMenu = at => ContextMenu.Show(chrome, at, PlanStepMenu(chat, item));

        // At the right: the menu, who has it, and when it was done
        float right = 8;
        if (chat is not null)
        {
            var menu = root.Add(new Button
            {
                Icon = "ellipsis",
                Style = "button_flat",
                Size = new Vector2(24, 22),
                Anchor = Origin.TopRight,
                Pivot = Origin.TopRight,
                Position = new Vector2(-4, -3),
                Animated = false,
                Tooltip = Said("noon.plan_step_menu_tip")
            });
            menu.OnPressed = () => ContextMenu.Show(chrome, menu.Bounds.PointAt(Origin.BottomLeft), PlanStepMenu(chat, item));
            right += 28;
        }

        if (item.Agent is { } owner)
        {
            string who = $"#{owner.ToString(CultureInfo.InvariantCulture)}";
            root.Add(new Badge { Text = who, Tone = UIBadgeTone.Neutral, TextScale = 0.105f, Anchor = Origin.TopRight, Pivot = Origin.TopRight, Position = new Vector2(-right, -6), Tooltip = Said("noon.plan_owner", ("name", ChatName(owner))) });
            right += 12 + (skin?.Font.Measure(who, 0.105f, markup: false).X ?? 20) + 8;
        }

        if (item.State == HexPlanState.Done && item.DoneAt > 0)
        {
            string ago = HexGit.Ago(DateTimeOffset.FromUnixTimeMilliseconds(item.DoneAt));
            root.Add(new Label { Text = UIRichText.Literal(ago), TextScale = PLAN_SMALL, Dim = true, Anchor = Origin.TopRight, Pivot = Origin.TopRight, Position = new Vector2(-right, -6) });
            right += (skin?.Font.Measure(ago, PLAN_SMALL, markup: false).X ?? 60) + 10;
        }

        string icon = item.State switch
        {
            HexPlanState.Done => $"[color:{colours.Success}]$(pass-filled)[/color]",
            HexPlanState.Doing => $"[color:{colours.Accent}]$(loading~spin)[/color]",
            HexPlanState.Blocked => $"[color:{warn}]$(warning)[/color]",
            HexPlanState.Dropped => $"[color:{dim}]$(circle-slash)[/color]",
            _ => "$(circle-large-outline)"
        };
        string numbered = number is { } n ? $"[color:{dim}]{n.ToString(CultureInfo.InvariantCulture)}.[/color] " : string.Empty;
        float room = width - 40 - right - (number is null ? 0 : 18);
        string shown = Fit(item.Text, room, PLAN_TEXT);
        string fitted = UIRichText.Literal(shown);
        string words = item.State switch
        {
            HexPlanState.Doing => $"[b]{fitted}[/b]",
            HexPlanState.Done => $"[color:{dim}]{fitted}[/color]",
            HexPlanState.Dropped => $"[color:{dim}]{fitted} · {UIRichText.Literal(Said("noon.plan_dropped_word"))}[/color]",
            _ => fitted
        };
        root.Add(new Label { Text = $"{icon} {numbered}{words}", TextScale = PLAN_TEXT, Align = Origin.Left, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Position = new Vector2(10, -6) });
        if (note is not null)
        {
            string colour = item.State == HexPlanState.Blocked ? warn : dim;
            root.Add(new Label
            {
                Text = $"[color:{colour}]{UIRichText.Literal(Fit(note, width - 40 - 36, PLAN_SMALL))}[/color]",
                TextScale = PLAN_SMALL,
                Align = Origin.Left,
                Anchor = Origin.TopLeft,
                Pivot = Origin.TopLeft,
                Position = new Vector2(32, -26)
            });
        }

        if (opened && chat is not null)
            PlanDetails(holder, chat, item, cut: shown != OneLine(item.Text, 400), colours);
    }

    // A step's details under its row: all its words, its note, who has it, its files to open and what can be done with it,
    // the next move first and dropping it last in the error's colour
    private void PlanDetails(StackPanel into, HexAgentChat chat, HexPlanItem item, bool cut, NoonPlanColours colours)
    {
        var card = into.Add(new StackPanel { Fill = UIFill.Horizontal, Spacing = 6, Padding = new UIEdges(32, 2, 10, 10), Color = Vector4.Zero });
        // All its words only where the row had to cut them
        if (cut)
            card.Add(new Label { Text = UIRichText.Literal(item.Text), TextScale = PLAN_TEXT, Wrap = true, Fill = UIFill.Horizontal, Align = Origin.Left });
        if (item.Note is { Length: > 0 } note)
        {
            string colour = item.State == HexPlanState.Blocked ? colours.Warn : colours.Dim;
            card.Add(new Label { Text = $"[color:{colour}]$(note) {UIRichText.Literal(note)}[/color]", TextScale = PLAN_SMALL + 0.005f, Wrap = true, Fill = UIFill.Horizontal, Align = Origin.Left });
        }

        if (item.Agent is { } owner && ChatById(owner) is { } has && has != chat)
        {
            string label = Said("noon.plan_owner", ("name", ChatName(owner)));
            card.Add(new Button
            {
                Icon = "robot",
                Label = UIRichText.Literal(label),
                Style = "button_flat",
                Align = Origin.Left,
                Anchor = Origin.Left,
                Pivot = Origin.Left,
                Size = new Vector2(ButtonWidth(label, PLAN_SMALL), 22),
                LabelScale = PLAN_SMALL,
                Animated = false,
                OnPressed = () => OpenAgentChat(has)
            });
        }

        foreach (string file in item.Files ?? [])
        {
            string path = FullPathOf(file);
            card.Add(new Button
            {
                Icon = HexExplorer.FileIcon(path),
                IconColor = explorer.FileIconColor(path),
                Label = UIRichText.Literal(OneLine(file, 90)),
                Style = "button_flat",
                Align = Origin.Left,
                Anchor = Origin.Left,
                Pivot = Origin.Left,
                Size = new Vector2(MathF.Min(PlanWidth() - 60, ButtonWidth(file, PLAN_SMALL) + 10), 22),
                LabelScale = PLAN_SMALL,
                Animated = false,
                Tooltip = Said("noon.plan_file_tip"),
                OnPressed = () =>
                {
                    Open(path);
                    SwitchFace(HexFace.Dawn);
                }
            });
        }

        var buttons = card.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 6, Size = new Vector2(0, 28), Anchor = Origin.Left, Pivot = Origin.Left });
        void Act(string key, string icon, bool primary, bool danger, Action pressed)
        {
            string label = Said(key);
            buttons.Add(new Button
            {
                Label = label,
                Icon = icon,
                Primary = primary,
                Danger = danger,
                Style = primary ? string.Empty : "button_flat",
                Size = new Vector2(ButtonWidth(label, 0.13f), 26),
                LabelScale = 0.13f,
                Animated = false,
                OnPressed = pressed
            });
        }

        string id = item.Id!;
        switch (item.State)
        {
            case HexPlanState.Pending:
                Act("noon.plan_start", "play", true, false, () => SetStepState(chat, item, HexPlanState.Doing));
                Act("noon.plan_mark_done", "check", false, false, () => SetStepState(chat, item, HexPlanState.Done));
                break;
            case HexPlanState.Doing:
                Act("noon.plan_mark_done", "check", true, false, () => SetStepState(chat, item, HexPlanState.Done));
                break;
            case HexPlanState.Blocked:
                Act("noon.plan_unblock", "debug-continue", true, false, () => SetStepState(chat, item, HexPlanState.Pending));
                break;
            default:
                Act("noon.plan_reopen", "redo", true, false, () => SetStepState(chat, item, HexPlanState.Pending));
                break;
        }

        Act("noon.plan_edit", "edit", false, false, () => EditStepText(chat, item));
        if (item.State != HexPlanState.Blocked && item.Open)
            Act("noon.plan_block", "warning", false, false, () => BlockStep(chat, item));
        if (item.Open)
            Act("noon.plan_drop", "circle-slash", false, true, () => SetStepState(chat, item, HexPlanState.Dropped));
        else
            Act("noon.plan_delete", "trash", false, true, () => EditPlan(chat, plan => plan.Removed(id), () => $"deleted {id} \"{OneLine(item.Text, 80)}\""));
    }

    // What can be done with a step from its menu, its marks, its words, its place, and dropping or deleting it last
    private Menu PlanStepMenu(HexAgentChat chat, HexPlanItem item)
    {
        var menu = new Menu("plan step");
        string? id = item.Id;
        if (item.Open)
        {
            if (item.State != HexPlanState.Doing)
                menu.Add(Said("noon.plan_start"), () => SetStepState(chat, item, HexPlanState.Doing), icon: "play");
            menu.Add(Said("noon.plan_mark_done"), () => SetStepState(chat, item, HexPlanState.Done), icon: "check");
            if (item.State != HexPlanState.Pending)
                menu.Add(Said("noon.plan_mark_pending"), () => SetStepState(chat, item, HexPlanState.Pending), icon: "circle-large-outline");
            if (item.State != HexPlanState.Blocked)
                menu.Add(Said("noon.plan_block_dots"), () => BlockStep(chat, item), icon: "warning");
        }
        else
            menu.Add(Said("noon.plan_reopen"), () => SetStepState(chat, item, HexPlanState.Pending), icon: "redo");

        menu.AddSeparator();
        menu.Add(Said("noon.plan_edit_dots"), () => EditStepText(chat, item), icon: "edit");
        menu.Add(Said("noon.plan_note_dots"), () => EditStepNote(chat, item), icon: "note");
        if (item.Open && id is not null)
        {
            // Worked out once as the menu opens, not every frame it's up
            bool up = HexAgentPlan.Of(chat)?.Moved(id, -1) is not null, down = HexAgentPlan.Of(chat)?.Moved(id, 1) is not null;
            menu.Add(Said("noon.plan_move_up"), () => EditPlan(chat, plan => plan.Moved(id, -1), () => $"moved {id} up"), icon: "arrow-up")
                .IsEnabled = () => up;
            menu.Add(Said("noon.plan_move_down"), () => EditPlan(chat, plan => plan.Moved(id, 1), () => $"moved {id} down"), icon: "arrow-down")
                .IsEnabled = () => down;
        }

        menu.AddSeparator();
        if (item.Open)
            menu.Add(Said("noon.plan_drop"), () => SetStepState(chat, item, HexPlanState.Dropped), icon: "circle-slash", destructive: true);
        if (id is not null)
            menu.Add(Said("noon.plan_delete"), () => EditPlan(chat, plan => plan.Removed(id), () => $"deleted {id} \"{OneLine(item.Text, 80)}\""), icon: "trash", destructive: true);
        return menu;
    }

    // The plan's own menu: adding a step, copying it as a list, and putting the steps done aside last
    private Menu PlanMenu(HexAgentChat? chat, HexAgentPlan plan)
    {
        var menu = new Menu("plan");
        if (chat is not null)
            menu.Add(Said("noon.plan_add_step"), () =>
            {
                if (noonPlanFilter is NoonPlanFilter.Blocked or NoonPlanFilter.Done)
                {
                    noonPlanFilter = NoonPlanFilter.Open;
                    RedrawPlan();
                }
                noonPlanAdd?.Focus();
            }, icon: "add");
        menu.Add(Said("noon.plan_copy"), () =>
        {
            UICompositor.Copy(PlanAsList(plan));
            Say(Said("agents_panel.copied"));
        }, icon: "copy");
        if (chat is not null)
        {
            menu.AddSeparator();
            menu.Add(Said("noon.plan_clear_done"), () => EditPlan(chat, now => now.ClearDone(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), () => "put the done and dropped steps aside as an earlier task"),
                icon: "clear-all", destructive: true).IsEnabled = () => HasDoneOrDropped(plan);
        }
        return menu;
    }

    private static bool HasDoneOrDropped(HexAgentPlan plan)
    {
        for (int i = 0; i < plan.Items.Count; i++)
            if (plan.Items[i].State is HexPlanState.Done or HexPlanState.Dropped)
                return true;
        return false;
    }

    // The plan as a Markdown checklist, for pasting
    private static string PlanAsList(HexAgentPlan plan)
    {
        var said = new StringBuilder();
        if (plan.Title is { Length: > 0 } title)
            said.Append("## ").Append(title).Append('\n');
        foreach (HexPlanItem item in plan.Items)
        {
            said.Append(item.State switch { HexPlanState.Done => "- [x] ", HexPlanState.Dropped => "- [-] ", HexPlanState.Doing => "- [~] ", _ => "- [ ] " }).Append(item.Text);
            if (item.State == HexPlanState.Blocked)
                said.Append(" (blocked").Append(item.Note is { Length: > 0 } why ? $": {why}" : string.Empty).Append(')');
            said.Append('\n');
        }
        return said.ToString();
    }

    private void SetStepState(HexAgentChat chat, HexPlanItem item, HexPlanState state)
    {
        if (item.Id is not { } id)
            return;
        EditPlan(chat, plan => plan.WithState(id, state), () => $"{id} \"{OneLine(item.Text, 80)}\" marked {state.ToString().ToLowerInvariant()}");
    }

    private void BlockStep(HexAgentChat chat, HexPlanItem item)
    {
        if (item.Id is not { } id)
            return;
        AskText(Said("noon.plan_block_title"), Said("noon.plan_block_message"), item.Note ?? string.Empty, Said("noon.plan_block_go"), why =>
            EditPlan(chat, plan => plan.WithState(id, HexPlanState.Blocked) is { } now ? now.WithNote(id, why) ?? now : null,
                () => $"{id} \"{OneLine(item.Text, 80)}\" marked blocked" + (string.IsNullOrWhiteSpace(why) ? string.Empty : $", because: {OneLine(why, 160)}")));
    }

    private void EditStepText(HexAgentChat chat, HexPlanItem item)
    {
        if (item.Id is not { } id)
            return;
        AskText(Said("noon.plan_edit_title"), Said("noon.plan_edit_message"), item.Text, Said("noon.plan_edit_go"), text =>
            EditPlan(chat, plan => plan.WithText(id, text), () => $"{id} now says \"{OneLine(text, 160)}\""), selected: (0, item.Text.Length));
    }

    private void EditStepNote(HexAgentChat chat, HexPlanItem item)
    {
        if (item.Id is not { } id)
            return;
        AskText(Said("noon.plan_note_title"), Said("noon.plan_note_message"), item.Note ?? string.Empty, Said("noon.plan_note_go"), note =>
            EditPlan(chat, plan => plan.WithNote(id, note), () => string.IsNullOrWhiteSpace(note) ? $"{id} note cleared" : $"{id} note: {OneLine(note, 160)}"));
    }

    /// <summary>
    /// The person's change to a chat's plan made, a plan from the agent system's notes given IDs first, and the agent to be
    /// told what it was. False when it changed nothing.
    /// </summary>
    private bool EditPlan(HexAgentChat chat, Func<HexAgentPlan, HexAgentPlan?> change, Func<string> told)
    {
        if (HexAgentPlan.Of(chat) is not { } plan)
            return false;
        bool needsIds = false;
        for (int i = 0; i < plan.Items.Count; i++)
        {
            if (plan.Items[i].Id is null)
            {
                needsIds = true;
                break;
            }
        }
        if (needsIds)
        {
            List<HexPlanItem> items = [.. plan.Items];
            for (int i = 0; i < items.Count; i++)
                if (items[i].Id is null)
                    items[i] = items[i] with { Id = HexAgentPlan.NewId(items) };
            plan = plan with { Items = items };
        }

        if (change(plan) is not { } changed)
            return false;
        chat.SetPlan(changed);
        TellPlan(chat, told());
        RedrawPlan();
        return true;
    }

    /* The agent told what the person changed */

    private void TellPlan(HexAgentChat chat, string what)
    {
        if (!planTold.TryGetValue(chat.Id, out List<string>? said))
            planTold[chat.Id] = said = [];
        said.Add(what);
        planToldAt = System.Environment.TickCount64;
    }

    private static string PlanToldText(List<string> said) =>
        $"The person changed your plan in the Plan tab: {string.Join("; ", said)}. Keep their changes, hex_plan_read shows the plan as it is now.";

    /// <summary>
    /// What the person changed of a working agent's plan given to it once they've stopped changing it for a moment, as a
    /// message it takes in as it works or finds in its inbox. An agent not working hears with the next message sent to it.
    /// </summary>
    private void TellPlansQuietly()
    {
        if (planTold.Count == 0 || System.Environment.TickCount64 - planToldAt < PLAN_TOLD_QUIET_MS)
            return;
        planToldIdsBuffer.Clear();
        foreach (int id in planTold.Keys)
            planToldIdsBuffer.Add(id);
        for (int i = 0; i < planToldIdsBuffer.Count; i++)
        {
            int id = planToldIdsBuffer[i];
            if (ChatById(id) is not { } chat)
            {
                planTold.Remove(id);
                continue;
            }

            if (!chat.Running || !planTold.Remove(id, out List<string>? said))
                continue;
            Deliver(chat, null, "progress", PlanToldText(said), directive: false, fromName: FROM_PERSON, resume: false);
            RedrawPlan();
        }
        planToldIdsBuffer.Clear();
    }

    /// <summary>What the person changed of the chat's plan, to go in front of the next message sent to its agent, taken.</summary>
    private string? TakePlanTold(HexAgentChat? chat)
    {
        if (chat is null || !planTold.Remove(chat.Id, out List<string>? said))
            return null;
        return PlanToldText(said);
    }

    /* Measures */

    private float PlanWidth() => MathF.Max(320, noonPlan.Bounds.Width - 30);

    private float ButtonWidth(string label, float scale) =>
        MathF.Ceiling((Skin?.Font.Measure(label, scale, markup: false).X ?? label.Length * 7.0f) + 40);

    // Words cut to fit a width at a scale, an ellipsis where they were cut
    private string Fit(string text, float width, float scale)
    {
        string line = OneLine(text, 400);
        if (Skin?.Font is not { } font || font.Measure(line, scale, markup: false).X <= width)
            return line;
        int low = 0, high = line.Length;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            if (font.Measure(string.Concat(line.AsSpan(0, mid), "…"), scale, markup: false).X <= width)
                low = mid;
            else
                high = mid - 1;
        }
        return string.Concat(line.AsSpan(0, low).TrimEnd(), "…");
    }
}
