using System.Text.RegularExpressions;

using Horizon.HIDL.Runtime;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Key = Horizon.Input.Key;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// What the Agents view lets you choose and do around the chat. Over the box a row of pickers, the file on screen as a
// chip that goes in front of what's asked, and whatever the agent's extension offers (its run's options, a model, how
// much it may do, how hard it thinks), each a menu of its choices kept in that extension's settings. Up and Down in the
// empty box go back through what was asked, Escape stops the agent, a path:line in what it said opens the file there,
// and the chats menu can ask the last thing again, copy the last answer or say what the harness saved.
internal sealed partial class AgenticController
{
    private StackPanel agentsOptions = null!;
    // Emptied for the row to be made again, otherwise the word that it was, the number of what it was made from beside it
    private string agentsOptionsDrawn = string.Empty;
    private long agentsOptionsKey;
    private Button? agentsThinking;

    // What was asked in this run, the newest last, and how far back Up has gone (Count for not at all)
    private readonly List<string> agentsAsked = [];
    private int agentsRecall;

    // A path with a line, Hex.Core/Mcp/McpServer.cs:47, in what an agent says, in backticks or not
    // Made when Hex is built, a compiled one is only read by the interpreter in the native build, and every row an agent
    // writes goes through it
    [GeneratedRegex(@"(?<link>!?\[[^\]\r\n]*\]\((?:[^()\r\n]|\([^()\r\n]*\))*\))|(?<ticks>`+)(?<code>.*?)\k<ticks>|(?<path>(?:/?[A-Za-z]:)?[\w.\-/\\]+\.\w{1,6}):(?<line>\d+)")]
    private static partial Regex PlaceInText { get; }

    [GeneratedRegex(@"\A(?<path>(?:/?[A-Za-z]:)?[\w.\-/\\]+\.\w{1,6}):(?<line>\d+)\z")]
    private static partial Regex CodePlace { get; }

    private void BuildAgentsOptions(UILayout made)
    {
        agentsOptions = made.Get<StackPanel>("agents_options");

        // Up and Down in the box go through what was asked before, Escape stops what's going on
        // Only from the box's first line up and its last line down, between its lines they move the caret
        // The / commands' list takes them first in the box itself, where a held key repeats and the caret stays put. As a
        // shortcut it moved once a press, and Up took the caret to the start of the line too, which closed the list
        agentsInput.OnUpDown = by => MoveSlash(by) || MoveMention(by);
        commands.Keys.Add(Key.Up, () => agentsSlash is null && agentsMention is null && compositor.Focus == agentsInput && agentsInput.Document.Caret.Line == 0 && RecallAsked(-1), whileTyping: true, first: true);
        commands.Keys.Add(Key.Down, () => agentsSlash is null && agentsMention is null && compositor.Focus == agentsInput && agentsInput.Document.Caret.Line == agentsInput.Document.LineCount - 1 && RecallAsked(1), whileTyping: true, first: true);
        agentsInput.OnTab = () => TakeFirstSlash() || TakeFirstMention();
        commands.Keys.Add(Key.Escape, () =>
        {
            if (DismissSlash()) return true;
            if (DismissMention()) return true;
            // The window of what the harness saved goes first, wherever the keyboard is
            if (harnessWindow is { } open)
            {
                open.Close();
                return true;
            }

            // Only the person stops an agent with Escape, an agent's own Escape is for closing what it opened
            if (compositor.Focus != agentsInput || agentChat?.Running != true || host.AgentKeysPressing > 0)
                return false;
            StopAgent(agentChat);
            return true;
        }, whileTyping: true, first: true);
    }

    /// <summary>What was asked before put back in the box, false when there's nothing to go to so the key does what it does.</summary>
    private bool RecallAsked(int by)
    {
        if (agentsAsked.Count == 0 || (by < 0 && agentsInput.Text.Length > 0 && agentsRecall == agentsAsked.Count))
            return false;

        int to = Math.Clamp(agentsRecall + by, 0, agentsAsked.Count);
        if (to == agentsRecall)
            return false;

        agentDraftContext = null;
        agentsRecall = to;
        agentsInput.Text = to == agentsAsked.Count ? string.Empty : agentsAsked[to];
        return true;
    }

    /// <summary>What was asked kept for Up, the same thing twice in a row once.</summary>
    private void RememberAsked(string asked)
    {
        if (agentsAsked.Count == 0 || agentsAsked[^1] != asked)
            agentsAsked.Add(asked);
        if (agentsAsked.Count > 100)
            agentsAsked.RemoveAt(0);
        agentsRecall = agentsAsked.Count;
    }

    /// <summary>One choice offered by an agent option, with optional help text and supported effort levels for models.</summary>
    private readonly record struct AgentOptionChoice(string Value, string Label, string? Help = null, string[]? Efforts = null);

    /// <summary>One of the choices an agent's extension offers, the setting it's kept in and what each choice is called.</summary>
    private sealed record AgentOption(string Key, string Title, string Icon, AgentOptionChoice[] Choices);

    private static bool IsThinkingKey(string key) => key is
        "effort" or "reasoning_effort" or "reasoningEffort" or "thinking_level" or "thinkingLevel" or "thinking" or "think";

    /// <summary>Returns the choices available for <paramref name="option"/>, filtering effort levels by the active model when constrained.</summary>
    private AgentOptionChoice[] ChoicesFor(AgentOption option, List<AgentOption> all, HexExtension extension)
    {
        if (!IsThinkingKey(option.Key))
            return option.Choices;
        AgentOption? modelOption = all.FirstOrDefault(each => each.Key == "model");
        if (modelOption is null)
            return option.Choices;
        string modelValue = AgentOptionValue(extension, modelOption.Key);
        AgentOptionChoice modelChoice = modelOption.Choices.FirstOrDefault(each => each.Value == modelValue);
        if (modelChoice.Efforts is not { Length: > 0 } supported)
            return option.Choices;
        return [.. option.Choices.Where(choice => choice.Value.Length == 0 || supported.Contains(choice.Value, StringComparer.OrdinalIgnoreCase))];
    }

    /// <summary>The options an agent's run offers, none when it offers none or isn't there.</summary>
    private List<AgentOption> OptionsOf(string? agent)
    {
        var options = new List<AgentOption>();
        if (agent is null || !extensions.AgentRuns.TryGetValue(agent, out var run) || !run.Run.Properties.TryGetValue("options", out IRuntimeValue? listed) || listed is not ListValue list)
            return options;

        foreach (ObjectValue option in list.Items.OfType<ObjectValue>())
        {
            if (HexExtensions.Text(option, "id") is not { } key || !option.Properties.TryGetValue("choices", out IRuntimeValue? choices) || choices is not ListValue each)
                continue;

            AgentOptionChoice[] made = [.. each.Items.OfType<ObjectValue>().Select(choice =>
            {
                string val = Values.Text(choice.Properties.GetValueOrDefault("value") ?? Values.Null);
                string label = HexExtensions.Text(choice, "label") ?? val;
                string? help = HexExtensions.Text(choice, "help");
                string[]? efforts = choice.Properties.TryGetValue("efforts", out IRuntimeValue? effortList) && effortList is ListValue effortItems
                    ? [.. effortItems.Items.Select(Values.Text).Where(text => text.Length > 0)]
                    : null;
                return new AgentOptionChoice(val, label, help, efforts);
            })];
            options.Add(new AgentOption(key, HexExtensions.Text(option, "title") ?? key, HexExtensions.Text(option, "icon") ?? "settings-gear", made));
        }

        return options;
    }

    /// <summary>
    /// What the row of pickers is made from, as a number: the width it's compact under, the agent, the file and what's
    /// attached, and every option with its value and its choices. The choices count, an agent system says its models as it
    /// starts (Claude Code's handshake) and the menu made with the old ones kept them. Read the way OptionsOf reads them,
    /// nothing made.
    /// </summary>
    private static long MixRuntimeValue(long key, IRuntimeValue? value) => value switch
    {
        null or NullValue => key * 1_000_003 + 7,
        StringValue s => key * 1_000_003 + string.GetHashCode(s.Value, StringComparison.Ordinal),
        BooleanValue b => key * 1_000_003 + (b.Value ? 13 : 17),
        NumberValue n => key * 1_000_003 + n.Value.GetHashCode(),
        _ => key * 1_000_003 + string.GetHashCode(Values.Text(value), StringComparison.Ordinal)
    };

    private long AgentOptionsKey(string? agent, HexExtension? extension, bool compact)
    {
        static long Mix(long key, string? text) => key * 1_000_003 + (text is null ? 7 : string.GetHashCode(text, StringComparison.Ordinal));

        long key = Mix(compact ? 3 : 5, agent) * 31 + (agentWithFile ? 1 : 0) + (agentImages.Count > 0 ? 2 : 0) + LinkRunsOnKey() * 7;
        key = key * 1_000_003 + (document?.Path is { } path && document.IsText ? string.GetHashCode(Path.GetFileName(path.AsSpan()), StringComparison.Ordinal) : 0);
        if (agentDraftContext is { } context)
            key = Mix(key, context.Path) * 31 + HashCode.Combine(context.Line, context.Column, context.EndLine, context.EndColumn);
        if (agent is null || !extensions.AgentRuns.TryGetValue(agent, out var run) || !run.Run.Properties.TryGetValue("options", out IRuntimeValue? listed) || listed is not ListValue list)
            return key;

        for (int i = 0; i < list.Items.Count; i++)
        {
            if (list.Items[i] is not ObjectValue option || HexExtensions.Text(option, "id") is not { } id || !option.Properties.TryGetValue("choices", out IRuntimeValue? choices) || choices is not ListValue each)
                continue;
            key = Mix(key, id);
            if (extension is null)
                key = Mix(key, string.Empty);
            else if (agentChat?.Options.TryGetValue(id, out string? overrideVal) == true)
                key = Mix(key, overrideVal);
            else
                key = MixRuntimeValue(key, extensions.SettingOf(extension, id));
            for (int j = 0; j < each.Items.Count; j++)
            {
                if (each.Items[j] is not ObjectValue made)
                    continue;
                key = Mix(MixRuntimeValue(key, made.Properties.GetValueOrDefault("value")), HexExtensions.Text(made, "label"));
                key = Mix(key, HexExtensions.Text(made, "help"));
                if (made.Properties.TryGetValue("efforts", out IRuntimeValue? effortsVal) && effortsVal is ListValue effortItems)
                {
                    key = key * 31 + effortItems.Items.Count;
                    for (int k = 0; k < effortItems.Items.Count; k++)
                        key = MixRuntimeValue(key, effortItems.Items[k]);
                }
            }
        }

        return key;
    }

    private string AgentOptionValue(HexExtension extension, string key) => AgentOptionValueFor(agentChat, extension, key);

    private string AgentOptionValueFor(HexAgentChat? chat, HexExtension extension, string key)
    {
        if (chat?.Options.TryGetValue(key, out string? picked) == true)
            return picked ?? string.Empty;
        IRuntimeValue? stored = extensions.SettingOf(extension, key);
        return stored is null or NullValue ? string.Empty : Values.Text(stored);
    }

    private void SetAgentOption(HexExtension extension, string key, string value) => SetAgentOptionFor(agentChat, extension, key, value);

    private void SetAgentOptionFor(HexAgentChat? chat, HexExtension extension, string key, string value)
    {
        if (chat is not null) chat.Options[key] = value;
        else extensions.SetSetting(extension, key, new StringValue(value), tell: true);

        if (key == "model")
        {
            List<AgentOption> all = OptionsOf(AgentFor(chat));
            AgentOption? modelOption = all.FirstOrDefault(each => each.Key == "model");
            AgentOption? thinkingOption = all.FirstOrDefault(each => IsThinkingKey(each.Key));
            if (modelOption is not null && thinkingOption is not null)
            {
                AgentOptionChoice picked = modelOption.Choices.FirstOrDefault(each => each.Value == value);
                if (picked.Efforts is { Length: > 0 } supported)
                {
                    string currentEffort = AgentOptionValueFor(chat, extension, thinkingOption.Key);
                    if (currentEffort.Length > 0 && !supported.Contains(currentEffort, StringComparer.OrdinalIgnoreCase))
                    {
                        if (chat is not null) chat.Options[thinkingOption.Key] = string.Empty;
                        else extensions.SetSetting(extension, thinkingOption.Key, new StringValue(string.Empty), tell: true);
                    }
                }
            }
        }

        agentsOptionsDrawn = string.Empty;
    }

    /// <summary>The row of pickers over the box, made again when the agent, a choice or the file on screen changes.</summary>
    private void DrawAgentOptions()
    {
        string? agent = AgentFor(agentChat);
        HexExtension? extension = agent is not null && extensions.AgentRuns.TryGetValue(agent, out var run) ? run.Extension : null;
        bool compact = agentsCompose.Bounds.Width < 300;

        // What the row is made from as a number, worked out from the extension's values where they are. Ten times a second
        // the options were made again from them and written out as a string with every choice in it, to find nothing moved
        long said = AgentOptionsKey(agent, extension, compact);
        if (agentsOptionsDrawn.Length > 0 && said == agentsOptionsKey) return;
        agentsOptionsDrawn = "drawn";
        agentsOptionsKey = said;
        RebuildAgentOptions(agent, extension, compact);
    }

    // Slow path extracted so Roslyn never hoists closure display classes onto the idle fast path
    private void RebuildAgentOptions(string? agent, HexExtension? extension, bool compact)
    {
        List<AgentOption> options = OptionsOf(agent);
        string file = document?.Path is { } path && document.IsText ? Path.GetFileName(path) : string.Empty;
        Empty(agentsOptions);
        agentsThinking = null;
        bool captured = agentDraftContext is not null;
        string attached = agentDraftContext is { } snapshot ? Path.GetFileName(snapshot.Path) : string.Empty;
        if (attached.Length > 12) attached = attached[..10] + "…";
        if (agentDraftContext is { } position) attached += $":{position.Line}";
        Button context = agentsOptions.Add(Picker(captured && !compact ? attached : string.Empty, captured ? "close" : "file-code", captured || agentWithFile && file.Length > 0,
            captured ? $"{AgentDraftCaption()} · {Said("agents_panel.remove_context")}" : $"{Said("agents_panel.context")}{(file.Length > 0 ? $" ({file})" : string.Empty)}", () =>
            {
                if (captured) agentDraftContext = null;
                else agentWithFile = !agentWithFile;
                agentsOptionsDrawn = string.Empty;
            }));
        float iconSize = compact ? 26.0f : 32.0f;
        context.Size = new System.Numerics.Vector2(captured && !compact ? 120 : iconSize, 32);
        context.Enabled = captured || file.Length > 0;
        Button attach = agentsOptions.Add(Picker(string.Empty, "file-media", agentImages.Count > 0, "Attach image or PDF…", AttachAgentFiles));
        attach.Size = new System.Numerics.Vector2(iconSize, 32);
        // Where a new chat runs, and another device's own pickers in place of these when it's one of those (DawnScene.LinkRunsOn)
        if (DrawLinkRunsOn())
            return;
        if (extension is null || options.Count == 0) return;
        AgentOption? thinking = options.FirstOrDefault(option => IsThinkingKey(option.Key));
        Button settings = agentsOptions.Add(Picker(compact || thinking is not null ? string.Empty : Said("agents_panel.options"), "settings-gear", false,
            Said("agents_panel.options"), () => { }));
        settings.Size = new System.Numerics.Vector2(compact || thinking is not null ? iconSize : 100, 32);
        settings.OnPressed = () =>
        {
            var menu = new Menu("agent options");
            foreach (AgentOption option in options)
            {
                Menu choices = menu.AddMenu(option.Title, option.Icon);
                foreach (AgentOptionChoice choice in ChoicesFor(option, options, extension))
                {
                    string chosen = choice.Value;
                    choices.Add(choice.Label, () =>
                    {
                        SetAgentOption(extension, option.Key, chosen);
                        agentsOptionsDrawn = string.Empty;
                    }).IsChecked = () => AgentOptionValue(extension, option.Key) == chosen;
                }
            }
            ContextMenu.Show(chrome, settings.Bounds.PointAt(Origin.TopLeft), menu);
        };
        // The model the next turn runs on, a picker of its own by the box as the thinking is, it was only in the gear's menu
        // and the person had to go into it to see which one the chat would ask
        float composeAvail = MathF.Max(140.0f, agentsCompose.Bounds.Width - agentsCompose.Padding.Total.X - 46.0f);
        float taken = context.Size.X + attach.Size.X + settings.Size.X;
        if (options.FirstOrDefault(option => option.Key == "model") is { } models && models.Choices.Length > 0)
        {
            string value = AgentOptionValue(extension, models.Key);
            AgentOptionChoice selectedModel = models.Choices.FirstOrDefault(choice => choice.Value == value);
            string current = value.Length == 0 ? Said("agents_panel.model_default")
                : selectedModel.Label ?? value;
            float wide = MathF.Ceiling((Skin?.Font.Measure(current, 0.135f).X ?? current.Length * 7.0f) + 44.0f);
            float reserveRight = thinking is not null ? iconSize * 2.0f + 8.0f : iconSize + 4.0f;
            float room = MathF.Max(iconSize, MathF.Min(MathF.Min(wide, 180.0f), composeAvail - taken - reserveRight));
            string modelTip = value.Length == 0
                ? Said("agents_panel.model_tip_default")
                : agentChat is not null
                    ? $"Model for this chat: {current}"
                    : Said("agents_panel.model_tip", ("model", current));
            if (selectedModel.Help is { Length: > 0 } modelHelp)
                modelTip = $"{modelTip}\n{modelHelp}";
            Button modelButton = agentsOptions.Add(Picker(room >= 80 ? current : string.Empty, "sparkle", false,
                modelTip, () => { }));
            modelButton.Size = new System.Numerics.Vector2(room, 32);
            taken += room;
            modelButton.OnPressed = () =>
            {
                var menu = new Menu(models.Title);
                foreach (AgentOptionChoice choice in models.Choices)
                {
                    string selected = choice.Value;
                    menu.Add(choice.Label, () =>
                    {
                        SetAgentOption(extension, models.Key, selected);
                        agentsOptionsDrawn = string.Empty;
                    }).IsChecked = () => AgentOptionValue(extension, models.Key) == selected;
                }
                ContextMenu.Show(chrome, modelButton.Bounds.PointAt(Origin.TopLeft), menu);
            };
        }

        bool hasPermission = options.Any(option => PERMISSION_KEYS.Contains(option.Key) && option.Choices.Length > 0);
        if (thinking is not null)
        {
            AgentOptionChoice[] thinkingChoices = ChoicesFor(thinking, options, extension);
            string value = AgentOptionValue(extension, thinking.Key);
            string current = value.Length == 0 ? Said("agents_panel.thinking_auto")
                : thinkingChoices.FirstOrDefault(choice => choice.Value == value).Label ?? value;
            float reserveRight = hasPermission ? iconSize + 4.0f : 0.0f;
            float maxForThinking = MathF.Max(iconSize, composeAvail - taken - reserveRight);
            float room = MathF.Min(96.0f, maxForThinking);
            agentsThinking = agentsOptions.Add(Picker(room >= 68.0f ? current : string.Empty, "lightbulb", false,
                Said("agents_panel.thinking_tip", ("level", current)), () => { }));
            agentsThinking.Size = new System.Numerics.Vector2(room >= 68.0f ? room : iconSize, 32);
            Button thinkingButton = agentsThinking;
            thinkingButton.OnPressed = () =>
            {
                var menu = new Menu(Said("agents_panel.thinking"));
                foreach (AgentOptionChoice choice in ChoicesFor(thinking, options, extension))
                {
                    string selected = choice.Value;
                    menu.Add(choice.Label, () =>
                    {
                        SetAgentOption(extension, thinking.Key, selected);
                        agentsOptionsDrawn = string.Empty;
                    }).IsChecked = () => AgentOptionValue(extension, thinking.Key) == selected;
                }
                ContextMenu.Show(chrome, thinkingButton.Bounds.PointAt(Origin.TopLeft), menu);
            };
            taken += agentsThinking.Size.X;
        }

        // What the agent may do without asking, out of the gear's menu, where nobody saw whether the next turn would ask or
        // just act. Its word when there's room, the shield always, a warning in its place when it asks for nothing at all
        if (options.FirstOrDefault(option => PERMISSION_KEYS.Contains(option.Key)) is { Choices.Length: > 0 } permission)
        {
            string value = AgentOptionValue(extension, permission.Key);
            string current = value.Length == 0 ? Said("agents_panel.model_default")
                : permission.Choices.FirstOrDefault(choice => choice.Value == value).Label ?? value;
            bool open = UNGUARDED.Contains(value);
            float wide = MathF.Ceiling((Skin?.Font.Measure(current, 0.135f).X ?? current.Length * 7.0f) + 44.0f);
            float maxForPermission = MathF.Max(iconSize, composeAvail - taken);
            float room = MathF.Min(MathF.Min(wide, 140.0f), maxForPermission);
            Button permissionButton = agentsOptions.Add(Picker(room >= 80.0f ? current : string.Empty, open ? "warning" : "shield", false,
                Said("agents_panel.permission_tip", ("mode", current)), () => { }));
            permissionButton.Size = new System.Numerics.Vector2(room >= 80.0f ? room : iconSize, 32);
            // A button's label is plain text, the warning's colour is its own, not markup in the words
            if (open && Skin is { } skin)
            {
                permissionButton.LabelColor = skin.Palette.Warning;
                permissionButton.IconColor = skin.Palette.Warning;
            }
            agentsPermission = permissionButton;
            permissionButton.OnPressed = () =>
            {
                var menu = new Menu(permission.Title);
                foreach (AgentOptionChoice choice in permission.Choices)
                {
                    string selected = choice.Value;
                    menu.Add(choice.Label, () =>
                    {
                        SetAgentOption(extension, permission.Key, selected);
                        agentsOptionsDrawn = string.Empty;
                    }, icon: UNGUARDED.Contains(choice.Value) ? "warning" : string.Empty).IsChecked = () => AgentOptionValue(extension, permission.Key) == selected;
                }
                ContextMenu.Show(chrome, permissionButton.Bounds.PointAt(Origin.TopLeft), menu);
            };
        }
    }

    // The option keys agent systems name what may be done without asking by, and the values that ask for nothing at all
    private static readonly string[] PERMISSION_KEYS = ["permission_mode", "permissionMode", "mode", "sandbox", "approval_policy", "approvals"];
    private static readonly string[] UNGUARDED = ["bypassPermissions", "anything", "danger-full-access", "never", "all"];

    // The permission picker as last drawn, for the tests
    private Button? agentsPermission;
    /// <summary>
    /// What an agent said with every path:line of a file of the workspace made a link that opens it there. One in
    /// backticks loses them, a link in code isn't one, and what's in a block of code is left as it is.
    /// </summary>
    private string WithPlaces(string text)
    {
        // Every path:line replacement requires a colon followed by a line number digit; skip splitting and regex work otherwise.
        if (!HasColonDigit(text))
            return text;

        var lines = text.Split('\n');
        char fence = '\0';
        int fenceLength = 0;
        bool changed = false;
        MatchEvaluator linked = match =>
        {
            if (match.Groups["link"].Success) return match.Value;
            Match place = match.Groups["code"].Success ? CodePlace.Match(match.Groups["code"].Value) : match;
            if (!place.Success) return match.Value;
            string path = place.Groups["path"].Value, line = place.Groups["line"].Value;
            return AgentFilePath(path) is not null ? $"[{path}:{line}]({path}:{line})" : match.Value;
        };
        for (int i = 0; i < lines.Length; i++)
        {
            ReadOnlySpan<char> trimmed = lines[i].AsSpan().TrimStart();
            int run = 0;
            if (trimmed.Length > 0 && trimmed[0] is '`' or '~')
                while (run < trimmed.Length && trimmed[run] == trimmed[0]) run++;
            if (run >= 3)
            {
                if (fence == '\0') { fence = trimmed[0]; fenceLength = run; }
                else if (trimmed[0] == fence && run >= fenceLength && trimmed[run..].Trim().IsEmpty) fence = '\0';
                continue;
            }
            if (fence != '\0' || lines[i].AsSpan().IndexOfAny(PlaceMarks) < 0) continue;

            string was = lines[i];
            lines[i] = PlaceInText.Replace(was, linked);
            changed |= !ReferenceEquals(lines[i], was);
        }

        return changed ? string.Join('\n', lines) : text;
    }

    // What every match of PlaceInText has in it, a link's bracket, a backtick or the colon before a line
    private static readonly System.Buffers.SearchValues<char> PlaceMarks = System.Buffers.SearchValues.Create("[`:");

    /// <summary>Returns true if <paramref name="text"/> contains a colon immediately followed by an ASCII digit.</summary>
    internal static bool HasColonDigit(ReadOnlySpan<char> text)
    {
        int offset = 0;
        while (offset < text.Length - 1)
        {
            int rel = text[offset..].IndexOf(':');
            if (rel < 0)
                return false;
            int next = offset + rel + 1;
            if (next < text.Length && char.IsAsciiDigit(text[next]))
                return true;
            offset = next;
        }
        return false;
    }

    /// <summary>The last thing asked of the chat on screen asked again, as it was asked.</summary>
    private void RetryAgent()
    {
        if (agentChat is not { Running: false } chat || chat.Entries.LastOrDefault(entry => entry.Kind == HexAgentEntryKind.User) is not { } asked
            || !extensions.AgentRuns.TryGetValue(chat.Agent, out var run))
            return;

        StartAgent(chat, run.Extension, run.Run, asked.Text, asked.AskedText ?? chat.Title, asked.ContextLocation);
    }

    /// <summary>What the agent said last in the chat on screen, on the clipboard.</summary>
    private void CopyAgentReply()
    {
        if (agentChat?.Entries.LastOrDefault(entry => entry.Kind == HexAgentEntryKind.Text) is not { } said)
            return;

        UICompositor.Copy(said.Text);
        Say(Said("agents_panel.copied"));
    }

    // The window of what the harness saved while it's up, so a second press closes it
    private WindowPanel? harnessWindow;
}
