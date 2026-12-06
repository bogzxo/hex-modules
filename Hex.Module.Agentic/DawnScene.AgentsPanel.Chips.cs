using System.Numerics;
using System.Text;
using System.Text.Json;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// The Agents view's provider chips, every agent system Hex can run with how it stands (ready, not installed, signed
// out), the one the next message goes to picked
internal sealed partial class AgenticController
{
    /// <summary>The provider selector, rebuilt when its choices, status or available width change.</summary>
    private void DrawAgentChips()
    {
        // What it was drawn from as a number, every agent that can run, which is picked and how each is, worked out with
        // nothing allocated. It was a string made again ten times a second, most of what the panel made standing still
        string? current = AgentFor(agentChat);
        IReadOnlyList<HexAgentProfile> all = HexAgentProfiles.All;
        long providers = 17;
        for (int i = 0; i < all.Count; i++)
        {
            HexAgentProfile agent = all[i];
            if (!extensions.AgentRuns.ContainsKey(agent.Id))
                continue;
            providers = providers * 31 + string.GetHashCode(agent.Id, StringComparison.Ordinal);
            providers = providers * 31 + (agent.Id == current ? 1 : 0) * 7 + (int)StateOf(agent);
        }
        float width = agentsView.Size.X;
        var key = (providers, (int)width);
        if (key == agentsChipsDrawn)
            return;
        if (providers != agentsChipsDrawn.Providers && agentChat is not { Entries.Count: > 0 })
            agentRowsFor = default;
        agentsChipsDrawn = key;
        RebuildAgentChips(current, width);
    }

    // Slow path extracted so Roslyn never hoists closure display classes onto the idle fast path
    private void RebuildAgentChips(string? current, float width)
    {
        HexAgentProfile[] agents = [.. RunnableAgents()];
        Empty(agentsChips);
        // A narrow sidebar gives the provider its own line. History and New stay at their
        // normal hit sizes on the next line beside the quiet status text.
        bool compact = width < 300;
        float available = Math.Max(80, width - (compact ? 0 : 80));
        agentsHistory.Position = new Vector2(-34, compact ? -32 : 0);
        agentsNew.Position = new Vector2(0, compact ? -32 : 0);
        // The harness goes down a line with them, and off the head where there's no room beside the turn's line for it.
        // Left where it was it sat over the provider. In Agentic it's the fleet's own line that says it
        bool harness = !compact || width >= 260;
        agentsHarness.Position = new Vector2(-68, compact ? -32 : 0);
        agentsHarness.Visible = harness && Face != Hex.Shell.HexFace.Noon;
        // Agentic's list has its own New over it, a second + over the chat said the same thing twice
        agentsNew.Visible = Face != Hex.Shell.HexFace.Noon;
        agentsMeta.Fill = UIFill.None;
        agentsMeta.Anchor = Origin.TopLeft;
        agentsMeta.Pivot = Origin.TopLeft;
        agentsMeta.Size = new Vector2(Math.Max(0, width - (compact ? (agentsHarness.Visible ? 104 : 70) : 0)), 20);
        agentsMeta.Position = new Vector2(0, compact ? -40 : -34);
        // In Agentic with Details beside it, the turn's line said again what Details says, the chat goes up into its room
        bool told = Face == Hex.Shell.HexFace.Noon && noonContext is { Visible: true };
        agentsMeta.Visible = !told;
        agentsHeadHeight = compact ? 74 : told ? 38 : 58;
        PlaceAgentsList();
        agentsChips.Size = new Vector2(available, 32);
        HexAgentProfile? picked = agents.FirstOrDefault(agent => agent.Id == current);
        string name = picked?.Name ?? Said("agents_panel.none_short");
        float labelScale = compact ? 0.125f : 0.14f;
        string icon = picked is null ? "robot" : IconOf(picked);
        string caption = name;
        // Measure the actual font and icons rather than guessing a character count.
        if (Skin is { } skin)
        {
            float room = available - skin.ButtonPadding.Total.X;
            while (caption.Length > 1 && skin.Font.Measure($"$({icon}) {UIRichText.Literal(caption)} $(chevron-down)", labelScale).X > room)
                caption = name[..(caption.EndsWith('…') ? caption.Length - 2 : caption.Length - 1)] + "…";
        }
        var selector = agentsChips.Add(new Button
        {
            Label = UIRichText.Literal(caption) + " $(chevron-down)",
            Icon = icon,
            Style = "button_flat", Align = Origin.Left, LabelScale = labelScale,
            Size = new Vector2(available, 32), Animated = false,
            Tooltip = picked is null ? name : $"{name}, {AgentState(picked)}"
        });
        selector.OnPressed = () =>
        {
            var menu = new Menu("agent provider");
            foreach (HexAgentProfile agent in agents)
            {
                string id = agent.Id;
                menu.Add($"{agent.Name} · {AgentState(agent, refresh: true)}", () =>
                {
                    agentPicked = id;
                    if (agentChat is { Entries.Count: > 0 } busy && busy.Agent != id) NewAgentChat();
                    agentsChipsDrawn = default;
                    agentRowsFor = default;
                    if (CanComposeAgent()) agentsInput.Focus();
                }, icon: IconOf(agent)).IsChecked = () => AgentFor(agentChat) == id;
            }
            if (agents.Length > 0) menu.AddSeparator();
            menu.Add(Said("agents_panel.browse"), BrowseAgentExtensions, icon: "extensions");
            ContextMenu.Show(chrome, selector.Bounds.PointAt(Origin.BottomLeft), menu);
        };
    }

    private void BrowseAgentExtensions() => OpenSettings(HexExtensions.AVAILABLE);

    private readonly Dictionary<string, (long Checked, string Program, bool Missing, bool Found)> agentPrograms = [];
    private readonly Dictionary<string, (string Program, long Started)> agentProgramChecks = [];
    private readonly Dictionary<string, int> agentMisses = [];
    private const long AGENT_PROGRAM_EVERY = 15_000;

    private enum AgentStates { Ready, Running, Missing }

    private AgentStates StateOf(HexAgentProfile agent, bool refresh = false)
    {
        for (int i = 0; i < agentChats.Count; i++)
        {
            if (agentChats[i] is { Running: true } chat && chat.Agent == agent.Id)
                return AgentStates.Running;
        }
        if (!extensions.AgentRuns.TryGetValue(agent.Id, out var run))
            return AgentStates.Missing;

        string program = HexExtensions.Text(run.Run, "program") ?? string.Empty;
        long now = System.Environment.TickCount64;
        if (!agentPrograms.TryGetValue(agent.Id, out var cached) || cached.Program != program
            || refresh || now - cached.Checked > AGENT_PROGRAM_EVERY)
        {
            if (refresh || !agentProgramChecks.TryGetValue(agent.Id, out var pending)
                || pending.Program != program || now - pending.Started > AGENT_PROGRAM_EVERY)
            {
                agentProgramChecks[agent.Id] = (program, now);
                RefreshAgentProgram(agent.Id, program, now);
                agentPrograms.TryGetValue(agent.Id, out cached);
            }
        }
        return cached.Program == program && cached.Missing ? AgentStates.Missing : AgentStates.Ready;
    }

    private void RefreshAgentProgram(string id, string program, long now) =>
        InBackground<string?>("finding an agent's program", () => HexAgentProcess.Find(program),
            found => RememberAgentProgram(id, program, found is null, now), quiet: true);

    private void RememberAgentProgram(string id, string program, bool missing, long checkedAt)
    {
        if (agentProgramChecks.TryGetValue(id, out var pending) && pending.Program == program && pending.Started <= checkedAt)
            agentProgramChecks.Remove(id);

        if (!extensions.AgentRuns.TryGetValue(id, out var run)
            || (HexExtensions.Text(run.Run, "program") ?? string.Empty) != program)
            return;

        bool hadBefore = agentPrograms.TryGetValue(id, out var before);
        if (hadBefore && before.Checked > checkedAt)
            return;

        // A program that was previously confirmed present and isn't found once (a busy disk, the server working, a lookup
        // that raced) isn't gone: it has to be missing twice running, or the list flickered "Not installed" while a local
        // run went on. An initial lookup that has never found the program marks it missing on the first miss.
        bool sameProgram = hadBefore && before.Program == program;
        bool wasThere = sameProgram && before.Found;
        int misses = missing ? (sameProgram ? agentMisses.GetValueOrDefault(id) : 0) + 1 : 0;
        agentMisses[id] = misses;
        if (missing && wasThere && misses < 2)
            missing = false;
        bool nowFound = !missing;
        bool changed = !hadBefore || before.Program != program || before.Missing != missing || before.Found != nowFound;
        agentPrograms[id] = (checkedAt, program, missing, nowFound);
        if (changed)
        {
            if (agentsSystems is not null)
                agentsSystems.Made = NOT_DRAWN;
            if (Face == Hex.Shell.HexFace.Noon || agentsView is { Visible: true })
                Engine.WindowManager.NoteChange();
        }
    }

    // Whether an agent can be asked, is busy, or isn't there to run, in words
    private string AgentState(HexAgentProfile agent, bool refresh = false) => StateOf(agent, refresh) switch
    {
        AgentStates.Running => Said("agents_panel.running"),
        AgentStates.Missing => Said("agents_panel.missing"),
        _ => Said("agents_panel.ready")
    };

    private string IconOf(HexAgentProfile agent) =>
        extensions.AgentRuns.TryGetValue(agent.Id, out var run) && HexExtensions.Text(run.Run, "icon") is { Length: > 0 } icon ? icon : "robot";
}
