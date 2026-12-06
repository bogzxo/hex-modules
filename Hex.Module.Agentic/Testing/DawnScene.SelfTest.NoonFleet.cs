using System.Text.Json.Nodes;

using Hex.Shell;

using Horizon.UI.Components;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// Agentic's fleet. A chat that started two others is a block of three, the two under it a step in, the totals over the
// fleet count them and the one working, a card says what it's doing, and closing the one at the top closes the family.
internal sealed partial class AgenticController
{
    private void TestNoonFleet(HexPointerScript test)
    {
        HexAgentChat? lead = null, scout = null, builder = null;

        test.Run(() =>
        {
            lead = new HexAgentChat(++agentChatsMade, "noon_agent") { Model = "claude-opus-5-5" };
            lead.Ask("coordinate the fleet test");
            scout = new HexAgentChat(++agentChatsMade, "noon_agent") { Parent = lead.Id, Depth = 1, Name = "Scout" };
            scout.Ask("look round");
            scout.Done();
            builder = new HexAgentChat(++agentChatsMade, "noon_agent") { Parent = lead.Id, Depth = 1, Name = "Builder" };
            builder.Ask("build it");
            builder.Done();
            agentChats.Add(lead);
            agentChats.Add(scout);
            agentChats.Add(builder);
            OpenAgentChat(lead);
            ShowFace(HexFace.Noon);
            noonWait = 0;
        });
        test.Settle(0.5f);

        // The card of a chat in the fleet, by where the chat is in its order
        UIComponent? CardOf(HexAgentChat chat)
        {
            int at = ChatsInOrder().FindIndex(each => each.Chat == chat);
            return at >= 0 && at < noonFleetRows.Children.Count ? noonFleetRows.Children[at] : null;
        }

        // The latest of them to finish first, as every band is the most recently active first
        test.Check("noon fleet: the two a chat started come right after it in the fleet", () =>
            ChatsInOrder().Select(each => each.Chat).SkipWhile(chat => chat != lead).Take(3).SequenceEqual([lead!, builder!, scout!]));
        test.Check("noon fleet: the ones it started are a step in under it", () =>
            CardOf(lead!) is { } top && CardOf(scout!) is { } first && CardOf(builder!) is { } second
            && first.Padding.Left > top.Padding.Left + 4 && MathF.Abs(second.Padding.Left - first.Padding.Left) < 1);
        test.Check("noon fleet: the cards say who they are", () =>
            CardOf(scout!) is { } card && Descendants(card).OfType<Label>().Any(label => label.Text.Contains("Scout", StringComparison.Ordinal)));
        test.Check("noon fleet: the totals over the fleet count every agent and the one working", () =>
            noonFleetSummary.Text.Contains($"{agentChats.Count} agents", StringComparison.Ordinal) && noonFleetSummary.Text.Contains("1 running", StringComparison.Ordinal));

        test.Run(() =>
        {
            lead!.Done();
            noonWait = 0;
        });
        test.Settle(0.4f);
        test.Check("noon fleet: and none once it's done", () => noonFleetSummary.Text.Contains("0 running", StringComparison.Ordinal));

        const string newWork = "Verify merge results";
        Task<McpToolResult>? selfRename = null, otherRename = null, unboundRename = null, parentRename = null, resetName = null;
        bool acceptsNameOnly = false;
        test.Run(() =>
        {
            var args = new JsonObject { ["name"] = newWork };
            McpTool rename = McpTools.ChatTools.Single(tool => tool.Name == "hex_agent_rename");
            acceptsNameOnly = McpSchema.Check(rename.InputSchema, args) is null;
            selfRename = McpTools.CallAs(rename.Name, args, CancellationToken.None, scout!.Id);
        });
        test.WaitFor(() => selfRename?.IsCompleted == true, 5);
        bool ShowsNewWork() => Descendants(noonFleetRows).OfType<AgentCardButton>()
            .Any(button => button.Chat == scout && button.Title?.Text == newWork);
        test.WaitFor(ShowsNewWork, 5);
        test.Check("noon fleet: an agent renames its own chat by name alone and the fleet updates", () =>
            acceptsNameOnly && selfRename is { IsCompletedSuccessfully: true, Result.IsError: false }
            && scout!.Shown == newWork && agentStatuses[scout.Id].Shown == newWork && ShowsNewWork());

        test.Run(() =>
        {
            otherRename = McpTools.CallAs("hex_agent_rename", new JsonObject { ["id"] = scout!.Id, ["name"] = "Other chat" },
                CancellationToken.None, builder!.Id);
            unboundRename = McpTools.Call("hex_agent_rename", new JsonObject { [HexMcpCaller.CALLER] = scout.Id, ["name"] = "Unbound" },
                CancellationToken.None);
        });
        test.WaitFor(() => otherRename?.IsCompleted == true && unboundRename?.IsCompleted == true, 5);
        test.Check("noon fleet: a sibling cannot rename the chat and an unbound client needs the target id", () =>
            otherRename is { IsCompletedSuccessfully: true, Result.IsError: true }
            && unboundRename is { IsCompletedSuccessfully: true, Result.IsError: true }
            && unboundRename.Result.AllText().Contains("Specify a chat id", StringComparison.Ordinal) && scout!.Shown == newWork);

        test.Run(() => parentRename = McpTools.CallAs("hex_agent_rename",
            new JsonObject { ["id"] = scout!.Id, ["name"] = "Review verification" }, CancellationToken.None, lead!.Id));
        test.WaitFor(() => parentRename?.IsCompleted == true, 5);
        test.Check("noon fleet: a starter still renames its child by explicit id", () =>
            parentRename is { IsCompletedSuccessfully: true, Result.IsError: false } && scout!.Shown == "Review verification");

        test.Run(() => resetName = McpTools.CallAs("hex_agent_rename",
            new JsonObject { ["name"] = string.Empty }, CancellationToken.None, scout!.Id));
        test.WaitFor(() => resetName?.IsCompleted == true, 5);
        test.Check("noon fleet: an agent restores the automatic title with an empty name", () =>
            resetName is { IsCompletedSuccessfully: true, Result.IsError: false } && scout!.Name is null && scout.Shown == "look round");

        // The one that started them clears one and deletes the other, which nobody else may
        Task<McpToolResult>? stranger = null, cleared = null, deleted = null;
        test.Run(() =>
        {
            scout!.Say("what the scout found");
            scout.Session = "scout-session";
            stranger = McpTools.CallAs("hex_agent_close", new System.Text.Json.Nodes.JsonObject { ["id"] = scout.Id }, CancellationToken.None, builder!.Id);
            cleared = McpTools.CallAs("hex_agent_close", new System.Text.Json.Nodes.JsonObject { ["id"] = scout.Id, ["clear"] = true }, CancellationToken.None, lead!.Id);
        });
        test.WaitFor(() => stranger?.IsCompleted == true && cleared?.IsCompleted == true, 10.0f);
        test.Check("noon fleet: only the one that started an agent closes or clears it", () =>
            stranger is { IsCompletedSuccessfully: true, Result.IsError: true } && ChatById(scout!.Id) is not null);
        test.Check("noon fleet: cleared, the chat stays, emptied, its session gone", () =>
            cleared is { IsCompletedSuccessfully: true, Result.IsError: false } && ChatById(scout!.Id) == scout
            && scout.Entries.Count == 0 && scout.Session is null);
        test.Run(() => deleted = McpTools.CallAs("hex_agent_close", new System.Text.Json.Nodes.JsonObject { ["id"] = builder!.Id }, CancellationToken.None, lead!.Id));
        test.WaitFor(() => deleted?.IsCompleted == true, 10.0f);
        test.Check("noon fleet: closed, the chat is gone from the fleet", () =>
            deleted is { IsCompletedSuccessfully: true, Result.IsError: false } && ChatById(builder!.Id) is null
            && !ChatsInOrder().Any(each => each.Chat == builder));

        test.Run(() => CloseAgentChat(lead!));
        test.Settle(0.4f);
        test.Check("noon fleet: closing the one at the top closes the ones it started", () =>
            ChatById(lead!.Id) is null && ChatById(scout!.Id) is null && ChatById(builder!.Id) is null);
        test.Run(() => ShowFace(HexFace.Dawn));
        test.Settle(0.2f);

        TestNoonFleetDetach(test);
        TestNoonFleetFinished(test);
        if (OperatingSystem.IsWindows())
            TestNoonFleetSpawned(test);
    }

    private void TestNoonFleetDetach(HexPointerScript test)
    {
        HexAgentChat? lead = null, branch = null, child = null, leaf = null;
        string detach = Said("agents_panel.chat_detach");
        AgentCardButton? BranchCard() => Descendants(noonFleetRows).OfType<AgentCardButton>().FirstOrDefault(row => row.Chat == branch);
        ContextMenu? OpenMenu() => chrome.Root.Children.OfType<ContextMenu>().FirstOrDefault(menu => menu.Showing is not null);

        test.Run(() =>
        {
            lead = new HexAgentChat(++agentChatsMade, "noon_agent") { Name = "Former parent" };
            branch = new HexAgentChat(++agentChatsMade, "noon_agent") { Parent = lead.Id, Depth = 1, Session = "detach-session" };
            child = new HexAgentChat(++agentChatsMade, "noon_agent") { Parent = branch.Id, Depth = 2 };
            leaf = new HexAgentChat(++agentChatsMade, "noon_agent") { Parent = child.Id, Depth = 3 };
            branch.Ask("Detach this work");
            child.Ask("Child work");
            foreach (HexAgentChat chat in new[] { lead, branch, child, leaf })
                agentChats.Add(chat);
            ShowFace(HexFace.Noon);
            OpenAgentChat(branch);
            noonWait = 0;
        });
        test.WaitFor(() => BranchCard() is { IsShownInHierarchy: true }, 5);
        test.Run(() =>
        {
            if (BranchCard() is { } card)
                noonFleetScroll.ScrollIntoView(card);
        });
        test.Settle(0.3f);
        test.RightClick(() => BranchCard() is { Module: { } module } card ? module.ToWorld(card.Bounds.Center) : default);
        test.WaitFor(() => OpenMenu()?.Showing?.Items.Any(item => item.Label == detach) == true, 5);
        test.Check("noon fleet: the child card menu offers detach and the top-level chat does not", () =>
            OpenMenu()?.Showing?.Items.Any(item => item.Label == detach) == true
            && ChatMenu(lead!).Items.All(item => item.Label != detach));
        test.Click(() => OpenMenu() is { } menu ? chrome.ToWorld(menu.ItemBounds(detach).Center) : default);
        test.WaitFor(() => branch is { Parent: null }, 5);
        test.Check("noon fleet: detaching an active chat keeps its selection, session and descendants", () =>
        {
            List<(HexAgentChat Chat, int Step)> order = ChatsInOrder();
            return agentChat == branch && branch is { Parent: null, Depth: 0, Running: true, Session: "detach-session" }
                && child!.Parent == branch.Id && child.Depth == 1 && leaf!.Parent == child.Id && leaf.Depth == 2
                && order.Contains((branch, 0)) && order.Contains((child, 1)) && order.Contains((leaf, 2))
                && ChatMenu(branch).Items.All(item => item.Label != detach);
        });

        test.Run(() => CloseAgentChat(lead!));
        test.Check("noon fleet: closing the former parent leaves the detached branch running", () =>
            ChatById(lead!.Id) is null && ChatById(branch!.Id) == branch && branch.Running
            && ChatById(child!.Id) == child && child.Running && ChatById(leaf!.Id) == leaf);
        test.Run(() =>
        {
            CloseAgentChat(branch!);
            ShowFace(HexFace.Dawn);
        });
    }

    // How many rows the fleet has for its cards: one each, and the Finished group's head under them while it's folded
    // with chats in it (those suites before left settle by themselves as they go)
    private int FleetRowsWanted() =>
        FleetShown().Count + (!FinishedShown && chatsFinished.Count > 0 && noonFleetFilter.Text.Trim().Length == 0 ? 1 : 0);

    // Settling: Settle on a card's menu puts a finished chat in the Finished group at once and Unsettle takes it out, it
    // settles by itself the while agents_auto_settle_seconds says after it finished (never with 0), working again takes
    // it out unsettled, and Settle all finished settles every finished chat
    private void TestNoonFleetSettle(HexPointerScript test)
    {
        HexAgentChat? done = null;
        int autoWas = settings.AgentsAutoSettleSeconds;
        bool Up() => FleetShown().Any(each => each.Chat == done);
        void Pick(string key) => ChatMenu(done!).Items.First(item => item.Label == Said(key)).OnPicked!();

        test.Run(() =>
        {
            settings.AgentsAutoSettleSeconds = 0;
            done = new HexAgentChat(++agentChatsMade, "noon_agent") { Name = "Done and read" };
            done.Ask("a small thing");
            done.Done();
            done.Seen = done.Version;
            agentChats.Add(done);
            ShowFace(HexFace.Noon);
            noonWait = 0;
        });
        test.Settle(1.2f);
        test.Check("settle: with auto-settle off a finished chat stays up until it's settled", () => !done!.Settled && Up());
        test.Check("settle: its menu says Settle, not Unsettle", () =>
            ChatMenu(done!).Items.Any(item => item.Label == Said("agents_panel.chat_settle") && (item.IsEnabled?.Invoke() ?? true))
            && ChatMenu(done!).Items.All(item => item.Label != Said("agents_panel.chat_unsettle")));
        test.Run(() =>
        {
            Pick("agents_panel.chat_settle");
            noonWait = 0;
        });
        test.Settle(0.3f);
        test.Check("settle: Settle from its menu moves it into the Finished group at once, kept unread or not", () =>
            done!.Settled && !Up() && !done.Unread && ChatsInOrder().Select(each => each.Chat).Contains(done));
        test.Run(() =>
        {
            Pick("agents_panel.chat_unsettle");
            noonWait = 0;
        });
        test.Settle(0.3f);
        test.Check("settle: Unsettle takes it out again", () => !done!.Settled && Up());

        test.Run(() =>
        {
            settings.AgentsAutoSettleSeconds = 1;
            noonWait = 0;
        });
        test.Settle(1.6f);
        test.Check("auto-settle: a finished chat with nothing unread settles by itself the while set after", () => done!.Settled && !Up());

        test.Run(() =>
        {
            settings.AgentsAutoSettleSeconds = 0;
            done!.Ask("once more");
            noonWait = 0;
        });
        test.Settle(0.3f);
        test.Check("settle: working again takes it out of the Finished group, unsettled", () => !done!.Settled && Up());

        test.Run(() =>
        {
            done!.Done();
            done.Seen = done.Version;
            SettleAllFinished();
            noonWait = 0;
        });
        test.Settle(0.3f);
        test.Check("settle: Settle all finished settles every finished chat", () => done!.Settled && !Up() && !agentChats.Any(CanSettle));
        test.Run(() =>
        {
            settings.AgentsAutoSettleSeconds = autoWas;
            CloseAgentChat(done!);
        });
    }

    // The finished folded away under a group of their own below the working, in the fleet and the side bar's list alike:
    // a settled chat is in it, one that just ended stays up with the working until it settles, the group opens and folds
    // and is remembered, the chat open is never hidden and the keys go round what's on screen. Then settling itself
    private void TestNoonFleetFinished(HexPointerScript test)
    {
        HexAgentChat? old = null, just = null, working = null;
        bool wasOpen = chatsFinishedOpen;
        // The head by its name and its count's pill (the chats suites before this one left settle by themselves as they go)
        bool HasHead(UIComponent rows) => Descendants(rows).OfType<Label>().Any(label => label.Text.EndsWith(Said("agents_panel.finished_head"), StringComparison.Ordinal))
            && Descendants(rows).OfType<Badge>().Any(badge => badge.Text == chatsFinished.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));

        test.Run(() =>
        {
            chatsFinishedOpen = false;
            old = new HexAgentChat(++agentChatsMade, "noon_agent") { Name = "Old finished" };
            old.Restore("from before", [new HexAgentEntry(HexAgentEntryKind.User, "look at the old thing"), new HexAgentEntry(HexAgentEntryKind.Text, "done long ago")]);
            // Finished before it was read and settled, the group's head counts it
            old.Seen = old.Version - 1;
            old.Settle(true);
            just = new HexAgentChat(++agentChatsMade, "noon_agent") { Name = "Just finished" };
            just.Ask("a quick one");
            just.Done();
            working = new HexAgentChat(++agentChatsMade, "noon_agent") { Name = "Still working" };
            working.Ask("keep going");
            agentChats.Add(old);
            agentChats.Add(just);
            agentChats.Add(working);
            OpenAgentChat(working);
            ShowFace(HexFace.Noon);
            noonWait = 0;
        });
        test.Settle(0.5f);
        test.Check("noon fleet finished: working first, the one that just ended under it, the old one folded away", () =>
            FleetShown().Select(each => each.Chat).Where(chat => chat == old || chat == just || chat == working).SequenceEqual([working!, just!])
            && ChatsInOrder().Select(each => each.Chat).Contains(old!) && BandAt(ChatsInOrder().FindIndex(each => each.Chat == old)) == HexChatBand.Finished);
        test.Check("noon fleet finished: the folded group's head is under the cards, one row for each card besides", () =>
            HasHead(noonFleetRows) && noonFleetRows.Children.Count == FleetShown().Count + 1);
        test.Run(() =>
        {
            if (System.Environment.GetEnvironmentVariable("HEX_SELFTEST_SHOTS") is { Length: > 0 } shots)
                Engine.CaptureScreenshot(Path.Combine(shots, "fleet_finished_folded.png"));
        });
        test.Wait();

        // What's written and not sent stays with its chat, another chat's box its own
        string seenJust = "?", seenBack = "?";
        test.Run(() =>
        {
            agentsInput.Text = "half a thought\nfor the working one";
            OpenAgentChat(just!);
            seenJust = agentsInput.Text;
            agentsInput.Text = "for the one just done";
            OpenAgentChat(working!);
            seenBack = agentsInput.Text;
            OpenAgentChat(just!);
        });
        test.Check("noon fleet drafts: what was written for a chat comes back with it, another chat's box its own", () =>
            seenJust.Length == 0 && seenBack == "half a thought\nfor the working one" && agentsInput.Text == "for the one just done");
        test.Run(() =>
        {
            agentsInput.Text = string.Empty;
            OpenAgentChat(working!);
            agentsInput.Text = string.Empty;
        });

        test.Run(() =>
        {
            OpenAgentChat(working!);
            StepAgent(1);
        });
        test.Check("noon fleet finished: the next agent key skips what's folded", () => agentChat != old);

        test.Run(() =>
        {
            ToggleFinished();
            noonWait = 0;
        });
        test.Settle(0.5f);
        test.Check("noon fleet finished: opened, the group shows its chats under its head", () =>
            chatsFinishedOpen && FleetShown().Any(each => each.Chat == old) && noonFleetRows.Children.Count == FleetShown().Count && HasHead(noonFleetRows));
        test.Run(() =>
        {
            if (System.Environment.GetEnvironmentVariable("HEX_SELFTEST_SHOTS") is { Length: > 0 } shots)
                Engine.CaptureScreenshot(Path.Combine(shots, "fleet_finished_open.png"));
        });
        test.Wait();

        test.Run(() =>
        {
            ToggleFinished();
            OpenAgentChat(old!);
            noonWait = 0;
        });
        test.Settle(0.5f);
        test.Check("noon fleet finished: the chat open is never folded away", () =>
            !chatsFinishedOpen && FleetShown().Any(each => each.Chat == old));

        test.Run(() =>
        {
            OpenAgentChat(working!);
            ShowFace(HexFace.Dawn);
            ShowAgentsPanel();
            agentsListOpen = true;
            agentsListDrawn = NOT_DRAWN;
        });
        test.Settle(0.5f);
        test.Check("noon fleet finished: the side bar's list folds them the same", () =>
            HasHead(agentsListRows) && !Descendants(agentsListRows).OfType<AgentCardButton>().Any(pick => pick.Chat == old)
            && Descendants(agentsListRows).OfType<AgentCardButton>().Any(pick => pick.Chat == just));
        test.Run(() =>
        {
            if (System.Environment.GetEnvironmentVariable("HEX_SELFTEST_SHOTS") is { Length: > 0 } shots)
                Engine.CaptureScreenshot(Path.Combine(shots, "list_finished_folded.png"));
        });
        test.Wait();

        TestNoonFleetSettle(test);

        // Everything finished long ago and nothing open: the fleet is its finished head alone, a quiet line over it
        // (the chats suites before this one left are put aside for it, some of them working or just done)
        HexAgentChat? older = null;
        List<HexAgentChat> aside = [];
        test.Run(() =>
        {
            StopAgent(working);
            foreach (HexAgentChat? chat in (HexAgentChat?[])[just, working])
                if (chat is not null)
                    CloseAgentChat(chat);
            aside.AddRange(agentChats.Where(chat => chat != old));
            foreach (HexAgentChat chat in aside)
                agentChats.Remove(chat);
            older = new HexAgentChat(++agentChatsMade, "noon_agent") { Name = "Older finished" };
            older.Restore("from before", [new HexAgentEntry(HexAgentEntryKind.User, "an older thing"), new HexAgentEntry(HexAgentEntryKind.Text, "done")]);
            older.Settle(true);
            agentChats.Add(older);
            agentChat = null;
            ShowFace(HexFace.Noon);
            noonWait = 0;
        });
        test.Settle(0.5f);
        test.Check("noon fleet finished: with nothing working the fleet says so over the folded head", () =>
            FleetShown().All(each => each.Chat != old && each.Chat != older)
            && Descendants(noonFleetRows).OfType<Label>().Any(label => label.Text == Said("agents_panel.finished_none_working")));
        test.Run(() =>
        {
            if (System.Environment.GetEnvironmentVariable("HEX_SELFTEST_SHOTS") is { Length: > 0 } shots)
                Engine.CaptureScreenshot(Path.Combine(shots, "fleet_finished_alone.png"));
        });
        test.Wait();

        test.Run(() =>
        {
            foreach (HexAgentChat? chat in (HexAgentChat?[])[old, older])
                if (chat is not null)
                    CloseAgentChat(chat);
            foreach (HexAgentChat chat in aside)
                agentChats.Add(chat);
            chatsFinishedOpen = wasOpen;
            ShowFace(HexFace.Dawn);
        });
        test.Settle(0.2f);
    }

    // A stand-in agent system whose agent is ping, a few seconds of lines and gone (cmd waited for good on the --version
    // the systems panel asks every agent program), two of them started by a chat through
    // hex_agent_spawn as an agent would, shown under it while they run, and stopped with it
    private void TestNoonFleetSpawned(HexPointerScript test)
    {
        HexExtension? standIn = null;
        HexAgentChat? lead = null;
        Task<McpToolResult>? first = null, second = null;
        HexAgentChat[] Started() => lead is null ? [] : [.. agentChats.Where(chat => chat.Parent == lead.Id)];

        test.Run(() =>
        {
            string folder = Path.Combine(testFolder, "noon_stand_in");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, HexExtension.FILE), """
                let extension = { name: "Noon stand-in" };
                func on_start(hex) {
                    hex.agent({ id: "noon_stand_in", name: "Stand-in", run: { program: "ping",
                        arguments: (prompt, chat) => ["-n", "6", "127.0.0.1"] } });
                }
                """);
            standIn = new HexExtension(folder, builtIn: false) { Enabled = true };
            extensions.Add(standIn);
            extensions.Start(standIn);
            lead = new HexAgentChat(++agentChatsMade, "noon_stand_in");
            lead.Ask("start two helpers");
            agentChats.Add(lead);
            ShowFace(HexFace.Noon);
            OpenAgentChat(lead);
        });
        test.Settle(0.2f);
        test.Run(() =>
        {
            first = McpTools.CallAs("hex_agent_spawn", new System.Text.Json.Nodes.JsonObject { ["prompt"] = "scout the tests", ["name"] = "Scout", ["agent"] = "noon_stand_in" }, CancellationToken.None, lead!.Id);
            second = McpTools.CallAs("hex_agent_spawn", new System.Text.Json.Nodes.JsonObject { ["prompt"] = "build it", ["name"] = "Builder", ["agent"] = "noon_stand_in" }, CancellationToken.None, lead!.Id);
        });
        test.WaitFor(() => first?.IsCompleted == true && second?.IsCompleted == true, 15.0f);
        test.Run(() => noonWait = 0);
        test.Settle(0.5f);
        test.Check("noon fleet: two agents a chat started with hex_agent_spawn run under it in the fleet", () =>
            first is { IsCompletedSuccessfully: true, Result.IsError: false } && second is { IsCompletedSuccessfully: true, Result.IsError: false }
            && Started() is { Length: 2 } started && started.All(chat => chat.Running)
            && ChatsInOrder().Select(each => each.Chat).SkipWhile(chat => chat != lead).Skip(1).Take(2).All(chat => chat.Parent == lead!.Id));

        // Stopping its turn leaves them working, the person stopping it to say something is still waiting for them
        test.Run(() => StopAgent(lead));
        test.Settle(0.5f);
        test.Check("noon fleet: stopping the one that started them stops its turn and leaves them running", () => Started() is { Length: 2 } started && started.All(chat => chat.Running));

        test.Run(() => StopAgent(lead, withStarted: true));
        test.WaitFor(() => Started().All(chat => !chat.Running), 10.0f);
        test.Check("noon fleet: stopping it with its agents stops them", () => Started() is { Length: 2 } started && started.All(chat => !chat.Running));

        test.Run(() =>
        {
            CloseAgentChat(lead!);
            ShowFace(HexFace.Dawn);
            // Started for the agents, its server would keep the test's Hex from closing
            StopMcp();
            if (standIn is not null)
            {
                extensions.ForgetAgents(standIn);
                extensions.Remove(standIn);
            }
        });
        test.Settle(0.2f);
    }
}
