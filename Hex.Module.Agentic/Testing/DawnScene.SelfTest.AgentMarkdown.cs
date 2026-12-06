using System.Numerics;
using System.Text.Json.Nodes;

using Hex.Core.Modules;

using Hex.Shell;

using Horizon.Graphics;
using Horizon.Rendering;
using Horizon.UI.Components;

using Hex.Dawn;

namespace Hex.Module.Agentic;

internal sealed partial class AgenticController
{
    private void TestAgentMarkdown(HexPointerScript test)
    {
        float width = 0, motion = 0;
        string file = Path.Combine(testFolder, "agent-markdown-target.txt");
        HexAgentEntry? reply = null;
        const string markdown = """
            ## Results

            A **bold** answer with *emphasis* and `inline_code`.

            - First item
            - Second item

            | Feature | Result | Count |
            | :--- | :---: | ---: |
            | **Markdown** | A longer result that must wrap without hiding any of the text | 123 |
            | `a|b` | [Details](https://example.com) | 7 |

            ```cs
            string text = "**literal** | not a table";
            ```
            """;
        test.Run(() =>
        {
            width = settings.LeftWidth;
            motion = settings.UiAnimation;
            settings.UiAnimation = 0;
            settings.LeftWidth = 560;
            ApplyPanelSizes();
            File.WriteAllText(file, "A link target.\n");
            Open(file);
            ShowAgentsPanel();
            agentChat = new HexAgentChat(++agentChatsMade, "markdown-fixture");
            agentChats.Add(agentChat);
            agentChat.Ask("Show formatted Markdown and a table.");
            reply = agentChat.Say(markdown);
            agentChat.Done();
        });
        test.Settle(0.5f);
        test.Check("agents markdown: a reply uses document formatting and a code font", () =>
            Descendants(agentRowsShown[^1].Row).OfType<Label>().All(label => label.Document && label.CodeFont is not null));
        test.Check("agents markdown: pipe tables have formatted cells and no notebook toolbar", () =>
            Descendants(agentRowsShown[^1].Row).OfType<INotebookTablePanel>().SingleOrDefault(t => !t.HasCsvTools) is { RowCount: 3, CellRows: { } rows }
            && rows.All(row => row.Length == 3)
            && Descendants(rows[2][0]).OfType<Label>().Any(label => label.Text == "`a|b`")
            && Descendants(rows[1][1]).OfType<Label>().All(label => label.Align == Horizon.Rendering.Origin.Top)
            && Descendants(rows[1][2]).OfType<Label>().All(label => label.Align == Horizon.Rendering.Origin.TopRight)
            && Descendants(agentRowsShown[^1].Row).OfType<INotebookTablePanel>().Where(t => t.HasCsvTools).All(table => !table.StripComponent.Visible));
        test.Check("agents markdown: existing Markdown links are preserved", () =>
            WithPlaces($"[the target]({file}:1)") == $"[the target]({file}:1)");
        test.Check("agents markdown: file references remain clickable without changing code expressions", () =>
            WithPlaces($"See `{file}:1`.") == $"See [{file}:1]({file}:1)."
            && WithPlaces($"`print('{file}:1')`") == $"`print('{file}:1')`");
        test.Check("agents markdown: code fences keep literal paths, pipes and nested shorter fences", () =>
            new[] { $"```cs\n{file}:1\n```", $"~~~\n{file}:1\n~~~", $"````md\n```\n{file}:1\n```\n````" }
                .All(source => WithPlaces(source) == source));
        SemanticShot(test, "agents-markdown-wide.png");
        test.Run(() => { settings.LeftWidth = MIN_SIDE; ApplyPanelSizes(); });
        test.Settle(0.5f);
        test.Check("agents markdown: table cells wrap inside a narrow sidebar", () =>
        {
            foreach (var label in Descendants(agentRowsShown[^1].Row).OfType<INotebookTablePanel>().Where(t => !t.HasCsvTools).SelectMany(grid => Descendants(grid.StripComponent).OfType<Label>()))
                if (label.RichText.Width > label.Bounds.Width + 0.5f)
                    Console.WriteLine($"[Hex self-test] overwide cell '{label.Text}': {label.RichText.Width} in {label.Bounds.Width}");
            return Descendants(agentRowsShown[^1].Row).OfType<INotebookTablePanel>().SingleOrDefault(t => !t.HasCsvTools) is { CellRows: { } rows } grid
            && grid.StripComponent.Bounds.Min.X >= agentsView.Bounds.Min.X && grid.StripComponent.Bounds.Max.X <= agentsView.Bounds.Max.X
            && Descendants(grid.StripComponent).OfType<Label>().All(label => label.RichText.Width <= label.Bounds.Width + 0.5f)
            && Descendants(rows[1][1]).OfType<Label>().Any(label => label.LineCount > 1);
        });
        test.Run(() => { reply!.Text += "\n\nA streamed continuation."; agentChat!.Touch(reply); });
        test.Settle(0.3f);
        test.Check("agents markdown: streamed updates retain tables and add the new text", () =>
            Descendants(agentRowsShown[^1].Row).OfType<INotebookTablePanel>().Count(t => !t.HasCsvTools) == 1
            && Descendants(agentRowsShown[^1].Row).OfType<Label>().Any(label => label.Text.Contains("A streamed continuation.")));
        SemanticShot(test, "agents-markdown-narrow.png");

        string spaced = Path.Combine(testFolder, "agent link (target).txt");
        string fileLink = (OperatingSystem.IsWindows() ? "/" : "") + spaced.Replace('\\', '/') + ":2:3";
        const string webLink = "https://example.com/docs_(Hex)";
        string? clickedWeb = null;
        test.Run(() =>
        {
            File.WriteAllText(spaced, "first\nsecond\n");
            ShowFace(HexFace.Noon);
            reply!.Text = $"[Web docs]({webLink})\n\n[Open file](<{fileLink}>)";
            agentChat!.Touch(reply);
        });
        test.Settle(0.4f);

        Vector2 LinkPoint(string target)
        {
            foreach (Label label in Descendants(agentRowsShown[^1].Row).OfType<Label>())
            {
                if (!label.RichText.HasLinks)
                    continue;

                for (float y = label.Bounds.Max.Y - 2; y > label.Bounds.Min.Y; y -= 3)
                {
                    for (float x = label.Bounds.Min.X + 2; x < label.Bounds.Max.X; x += 3)
                    {
                        Vector2 point = new(x, y);
                        if (label.RichText.LinkAt(point, label.Bounds, Origin.TopLeft).SequenceEqual(target))
                            return label.Module!.ToWorld(point);
                    }
                }
            }

            return Vector2.Zero;
        }

        test.Run(() =>
        {
            foreach (Label label in Descendants(agentRowsShown[^1].Row).OfType<Label>())
            {
                Action<string>? open = label.OnLink;
                label.OnLink = target =>
                {
                    if (target.StartsWith("https:", StringComparison.Ordinal))
                        clickedWeb = target;
                    else
                        open?.Invoke(target);
                };
            }
        });
        test.Click(() => LinkPoint(webLink));
        test.Check("agents markdown: the whole web link reaches the click handler, including parentheses", () => clickedWeb == webLink);
        test.Click(() => LinkPoint(fileLink));
        test.Check("agents markdown: a file link from Noon shows Dawn at the specified line and column", () =>
            Face == HexFace.Dawn && document?.Path is { } opened && PlatformPaths.Same(opened, spaced)
            && code.Document.Caret == new UITextPosition(1, 2));
        test.Run(() => OpenAgentLink(new Uri(file).AbsoluteUri + "#L1"));
        test.Check("agents markdown: file URIs also open in the editor", () =>
            document?.Path is { } opened && PlatformPaths.Same(opened, file)
            && code.Document.Caret == new UITextPosition(0, 0));

        // A long reply said while the chat is working is drawn as the last row of a running chat, its settled paragraphs
        // and then its tail written into one panel. The tail used to empty the panel first, so a long explanation said
        // between tool calls showed only what came after its last blank line, and the row was never made again
        HexAgentEntry? between = null, last = null, told = null;
        const string betweenText = "**What the study found, plain:**\n\nEvery component is updated, visible or not.\n\n| Step | Cost |\n| --- | --- |\n| Layout | small |\n\nNothing is being built from this yet.";
        const string lastText = "Yes, a display bug.\n\n## What the study found\n\n- **Idle is cheap.**\n\n## Where the other work stands\n- Running: #6, #7.";
        bool Shows(HexAgentEntry? entry, params string[] parts)
        {
            foreach (var shown in agentRowsShown)
            {
                if (!ReferenceEquals(shown.Entry, entry))
                    continue;
                string all = string.Join("\n", Descendants(shown.Row).OfType<Label>().Select(label => label.Text));
                return parts.All(part => all.Contains(part, StringComparison.Ordinal));
            }
            return false;
        }
        test.Run(() =>
        {
            ShowFace(HexFace.Dawn);
            ShowAgentsPanel();
            // Wide enough for a call's line to say its chat, kind and first line uncut
            settings.LeftWidth = 900;
            ApplyPanelSizes();
            agentChat!.Ask("Explain the study.");
            between = agentChat.Say(betweenText);
        });
        test.Settle(0.4f);
        test.Check("agents markdown: a long reply streamed as the last row of a running chat keeps its first paragraphs", () =>
            Shows(between, "What the study found, plain:", "Every component is updated", "Nothing is being built")
            && Descendants(agentRowsShown.First(shown => ReferenceEquals(shown.Entry, between)).Row).OfType<INotebookTablePanel>().Count(t => !t.HasCsvTools) == 1);
        test.Run(() =>
        {
            agentChat!.Tool("w1", "mcp__hex__hex_agent_wait", "{\"mode\":\"any\"}");
            agentChat.SayAsPerson("please explain to me what the study found");
            agentChat.ToolDone("w1", true, "[instruction from the person watching] please explain to me what the study found");
            last = agentChat.Say(lastText);
        });
        test.Settle(0.4f);
        test.Check("agents markdown: a reply before a tool call and a message from the person stays whole above them", () =>
            Shows(between, "What the study found, plain:", "Nothing is being built")
            && Shows(last, "Yes, a display bug.", "What the study found", "Where the other work stands"));
        test.Run(() =>
        {
            agentChat!.Done();
            agentChat.Ask("[finding from #7] the screenshots passed");
            told = agentChat.Tool("m1", "mcp__hex__hex_agent_message", $"{{\"to\":{agentChat.Id},\"kind\":\"instruction\",\"text\":\"Carry on with stage two.\\nDetails.\"}}");
            agentChat.ToolDone("m1", true, "delivered");
        });
        test.Settle(0.4f);
        test.Check("agents markdown: a turn's last reply stays whole when another turn starts at once", () =>
            Shows(last, "Yes, a display bug.", "What the study found", "Where the other work stands")
            && Shows(between, "What the study found, plain:"));
        test.Check("agents markdown: a message to another agent says its chat, kind and first line, with a button to go to it", () =>
        {
            foreach (var shown in agentRowsShown)
            {
                if (!ReferenceEquals(shown.Entry, told))
                    continue;
                var buttons = Descendants(shown.Row).OfType<Button>().ToList();
                string id = "#" + agentChat!.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                // Its line cut to the room there is, its tooltip the whole of it
                return buttons.Any(button => button.Label.Contains("→ " + id, StringComparison.Ordinal)
                        && button.Tooltip is { } tip && tip.Contains("· instruction · Carry on with stage two.", StringComparison.Ordinal))
                    && buttons.Any(button => button.Icon == "go-to-file");
            }
            return false;
        });

        // Draw the SVG in a reply and in a real tool row. Both must have GPU textures when Graphics is on.
        HexAgentEntry? drawn = null, writing = null, broken = null, graphic = null;
        const string box = """
            <svg xmlns="http://www.w3.org/2000/svg" width="240" height="60" viewBox="0 0 240 60">
              <rect x="1" y="1" width="238" height="58" rx="8" fill="none" stroke="currentColor"/>
              <path d="M14 43H226M14 31H226M14 19H226" fill="none" stroke="currentColor" opacity=".25"/>
              <path d="M14 45L66 31L120 36L172 22L226 13" fill="none" stroke="#4da3f5" stroke-width="2"/>
              <circle cx="226" cy="13" r="3" fill="#4da3f5"/>
            </svg>
            """;
        Task<McpToolResult>? shown = null;
        bool graphicsEnabled = GraphicsRender.Enabled;
        bool systemsWereOpen = false;
        float oldScale = 1;
        Texture? released = null;
        test.Run(() =>
        {
            oldScale = compositor.Scale;
            SetInterfaceSize(1, remember: false);
            drawn = agentChat!.Say($"A chart:\n\n```svg\n{box}\n```\n\nThat's it.");
            broken = agentChat.Say("Broken:\n\n```svg\n<svg><rect></svg>\n```");
            shown = McpTools.Call("hex_show_graphic", new JsonObject { ["svg"] = box, ["title"] = "Graphic" }, CancellationToken.None);
        });
        test.WaitFor(() => shown?.IsCompleted == true, 5.0f);
        test.Run(() =>
        {
            graphic = agentChat!.Tool("sg", "mcp__hex__hex_show_graphic", "{\"title\":\"Graphic\"}");
            agentChat.ToolDone("sg", true, shown is { IsCompletedSuccessfully: true } ? string.Concat(shown.Result.Content.Select(item => item?["text"]?.GetValue<string>())) : string.Empty);
            writing = agentChat.Say("Coming:\n\n```svg\n<svg width=\"10\" height=\"10\">\n<rect");
        });
        test.Settle(1.5f);
        UIComponent? RowOfEntry(HexAgentEntry? entry)
        {
            foreach (var shownRow in agentRowsShown)
                if (ReferenceEquals(shownRow.Entry, entry))
                    return shownRow.Row;
            return null;
        }
        NotebookPicture? PictureOf(HexAgentEntry? entry) =>
            RowOfEntry(entry) is { } row ? Descendants(row).OfType<NotebookPicture>().FirstOrDefault() : null;

        bool FitsGraphic(NotebookPicture picture) =>
            MathF.Abs(picture.Size.X - (AgentsWidth() - 14)) <= 1
            && MathF.Abs(picture.Size.Y - picture.Size.X * picture.Natural.Y / picture.Natural.X) <= 1
            && picture.Bounds.Min.X >= agentsScroll.Bounds.Min.X
            && picture.Bounds.Max.X <= agentsScroll.Bounds.Max.X;

        bool Drawn(HexAgentEntry? entry)
        {
            if (PictureOf(entry) is not { Visible: true, Module: not null, Texture: { IsValid: true, Width: > 0, Height: > 0 } texture } picture
                || !FitsGraphic(picture))
                return false;
            float density = HexAgentSvg.DensityFor(picture.Natural,
                MathF.Round(picture.Size.X * PictureDensity(zoomed: false)) / picture.Natural.X);
            return MathF.Abs(texture.Width - picture.Natural.X * density) <= 1
                && MathF.Abs(texture.Height - picture.Natural.Y * density) <= 1;
        }

        bool GraphicsOff(HexAgentEntry? entry) =>
            RowOfEntry(entry) is { } row && PictureOf(entry) is null
            && Descendants(row).OfType<Label>().Any(label => label.Visible && label.Text == Said("agents_panel.svg_graphics_off"))
            && Descendants(row).OfType<Label>().Any(label => label.Visible && label.Text.Contains("<svg", StringComparison.Ordinal))
            && Descendants(row).OfType<Button>().Any(button => button.Label == Said("agents_panel.svg_open_modules"));

        void ScrollTo(HexAgentEntry entry)
        {
            int index = agentsRows.IndexOfThing(entry);
            if (index >= 0)
                agentsScroll.ScrollTo(index);
        }

        bool PictureInView(HexAgentEntry? entry) =>
            PictureOf(entry) is { Visible: true, Module: not null } picture
            && !picture.Bounds.Intersect(agentsScroll.Bounds.Shrink(agentsScroll.Padding)).IsEmpty;

        bool RevealPicture(HexAgentEntry entry)
        {
            if (PictureInView(entry))
                return true;
            ScrollTo(entry);
            return false;
        }

        void ReportPixels(string step, HexAgentEntry entry)
        {
            int index = agentsRows.IndexOfThing(entry);
            var (first, last) = agentsScroll.Realized;
            NotebookPicture? picture = PictureOf(entry);
            Vector2 size = picture is null ? Vector2.Zero : picture.Bounds.Size;
            Vector2 expected = size * compositor.UIScale;
            float messageHeight = agentsScroll.Bounds.Shrink(agentsScroll.Padding).Height;
            Console.WriteLine(FormattableString.Invariant(
                $"[Hex self-test]   svg {step}: scale {compositor.UIScale:0.00}, row {index} in {first}..{last}, in viewport {PictureInView(entry)}, bounds {size.X:0.##}x{size.Y:0.##}, screen {expected.X:0.##}x{expected.Y:0.##}, texture {picture?.Texture?.Width}x{picture?.Texture?.Height}, messages {messageHeight:0.##}, list {agentsListViewport.Bounds.Height:0.##}/{agentsList.Size.Y:0.##}"));
        }

        bool PixelMatched(HexAgentEntry entry, float scale) =>
            MathF.Abs(compositor.UIScale - scale) < 0.01f && PictureInView(entry) && Drawn(entry)
            && PictureOf(entry) is { Texture: { } texture } picture
            && MathF.Abs(texture.Width - MathF.Round(picture.Bounds.Width * compositor.UIScale)) <= 1
            && MathF.Abs(texture.Height - MathF.Round(picture.Bounds.Height * compositor.UIScale)) <= 1;

        test.WaitFor(() => graphicsEnabled ? Drawn(drawn) && Drawn(graphic) : GraphicsOff(drawn) && GraphicsOff(graphic), 3);
        test.Check("agents markdown: an SVG reply keeps the text around its picture and hides the source when drawn", () =>
            Shows(drawn, "A chart:", "That's it.")
            && (graphicsEnabled ? Drawn(drawn) && Descendants(RowOfEntry(drawn)!).OfType<StackPanel>()
                .Any(panel => !panel.Visible && Descendants(panel).OfType<Label>().Any(label => label.Text.Contains("<rect", StringComparison.Ordinal)))
                : GraphicsOff(drawn)));
        test.Check("agents markdown: hex_show_graphic shows a real picture in its tool row when Graphics is on", () =>
            Shows(graphic, "Graphic") && (graphicsEnabled ? Drawn(graphic) : GraphicsOff(graphic)));
        test.Check("agents markdown: a broken SVG is its source with why", () =>
            graphicsEnabled ? RowOfEntry(broken) is { } row && PictureOf(broken) is null
                && Descendants(row).OfType<Label>().Any(label => label.Visible && label.Text.Contains("SVG not drawn", StringComparison.Ordinal))
                && Descendants(row).OfType<Label>().Any(label => label.Visible && label.Text.Contains("<rect>", StringComparison.Ordinal))
                : GraphicsOff(broken));
        test.Check("agents markdown: an SVG block still being written stays code", () =>
            RowOfEntry(writing) is not null && PictureOf(writing) is null && Shows(writing, "<rect"));
        test.Run(() =>
        {
            writing!.Text = $"```svg\n{box}\n```";
            agentChat!.Touch(writing);
            agentChat.Done();
        });
        test.WaitFor(() => graphicsEnabled ? Drawn(writing) : GraphicsOff(writing), 3);
        test.Check("agents markdown: closing the streamed SVG fence changes code into a picture", () =>
            graphicsEnabled ? Drawn(writing) : GraphicsOff(writing));

        if (graphicsEnabled)
        {
            test.Run(() =>
            {
                if (agentsSystems is { } systems)
                {
                    systemsWereOpen = systems.Open;
                    systems.Open = false;
                    SystemsFolded(systems);
                }
            });
            foreach (float scale in new[] { 1f, 1.5f, 2f })
            {
                test.Run(() =>
                {
                    // Normalise monitor DPI so these checks measure actual raster density.
                    compositor.Scale = stage.Scale = scale * compositor.Scale / compositor.UIScale;
                });
                // Scale changes reflow the virtual list and can move the row out of view before rendering.
                test.WaitFor(() => MathF.Abs(compositor.UIScale - scale) < 0.01f
                    && !agentsScroll.Bounds.Shrink(agentsScroll.Padding).IsEmpty, 3);
                test.Wait();
                test.Run(() => ReportPixels("before reveal", drawn!));
                test.WaitFor(() => RevealPicture(drawn!) && PixelMatched(drawn!, scale), 3);
                test.Run(() => ReportPixels("after reveal", drawn!));
                test.Check($"agents markdown: SVG has one texture pixel per screen pixel at {scale:P0}", () =>
                    PixelMatched(drawn!, scale));
                SemanticShot(test, $"agents-svg-{scale * 100:0}.png");
            }

            float listEnd = 0;
            test.Run(() =>
            {
                listEnd = agentsListViewport.MaxOffset;
                if (agentsListViewport.Visible && listEnd > 0)
                    agentsListViewport.ScrollToEnd();
            });
            test.Wait();
            test.Check("agents markdown: chat navigation, messages and composer remain reachable at 200%", () =>
                PixelMatched(drawn!, 2)
                && !agentsInput.Bounds.Intersect(agentsCompose.Bounds).IsEmpty
                && (!agentsList.Visible || agentsListViewport.Visible
                    && (listEnd <= 0 || agentsListViewport.Offset >= listEnd - 0.5f)));
            test.Run(() => agentsListViewport.Offset = 0);
        }

        if (graphicsEnabled)
        {
            StackPanel? timeout = null;
            test.Run(() =>
            {
                timeout = chrome.Root.Add(new StackPanel());
                timeout.Add(SvgBlock(box.Replace("#4da3f5", "#f5a34d", StringComparison.Ordinal), null, timeout));
                FitWritten(timeout, 120);
                NotebookPicture picture = Descendants(timeout).OfType<NotebookPicture>().Single();
                picture.KeepDense!.Invoke();
                // Advance the deadline rather than making the renderer deliberately stall the self-test.
                picture.RenderBy = 1;
                picture.KeepDense();
            });
            test.Check("agents markdown: an SVG past its render deadline shows source and the reason", () =>
                timeout is { } root && Descendants(root).OfType<NotebookPicture>().All(picture => picture.Texture is null)
                && Descendants(root).OfType<Label>().Any(label => label.Visible && label.Text.Contains(Said("agents_panel.svg_timeout"), StringComparison.Ordinal)));
            test.Run(() =>
            {
                if (timeout is { } root)
                {
                    chrome.Root.Remove(root);
                    ReleaseChatSvgPictures(root);
                }
            });
        }

        string stored = Path.Combine(testFolder, "agent-svg-chat.json");
        NotebookPicture? departingPicture = null;
        HexAgentEntry? lastFiller = null;
        test.WaitFor(() => !graphicsEnabled || RevealPicture(drawn!) && Drawn(drawn), 3);
        test.Run(() =>
        {
            File.WriteAllText(stored, HexAgentChatStore.Write(agentChat!).ToJsonString());
            departingPicture = PictureOf(drawn);
            released = departingPicture?.Texture is { IsValid: true } loaded ? loaded : null;
            for (int i = 0; i < 70; i++)
                lastFiller = agentChat!.Say("More chat below the graphic.");
        });
        test.WaitFor(() => lastFiller is not null && agentsRows.IndexOfThing(lastFiller) >= 0, 3);
        test.Run(() => agentsScroll.ScrollToEnd());
        bool ScrolledTextureReleased() =>
            !graphicsEnabled || departingPicture is { Module: null, Texture: null } && released is { IsValid: false };
        test.WaitFor(ScrolledTextureReleased, 3);
        test.Run(() =>
        {
            var (first, last) = agentsScroll.Realized;
            Console.WriteLine($"[Hex self-test]   svg after scroll: row {agentsRows.IndexOfThing(drawn!)}, realized {first}..{last}, attached {departingPicture?.Module is not null}, original texture disposed {released is { IsValid: false }}");
        });
        test.Check("agents markdown: scrolling far past an SVG frees its texture", ScrolledTextureReleased);
        test.Run(() =>
        {
            SetInterfaceSize(oldScale, remember: false);
            if (graphicsEnabled && agentsSystems is { } systems)
            {
                systems.Open = systemsWereOpen;
                SystemsFolded(systems);
            }
            ScrollTo(drawn!);
        });
        test.WaitFor(() => graphicsEnabled ? RevealPicture(drawn!) && Drawn(drawn) : GraphicsOff(drawn), 3);
        test.Check("agents markdown: returning to the row draws it again", () => graphicsEnabled ? Drawn(drawn) : GraphicsOff(drawn));
        test.Run(() =>
        {
            released = PictureOf(drawn)?.Texture;
            CloseAgentChat(agentChat!);
        });
        bool ChatTextureReleased() => !graphicsEnabled || released is { IsValid: false } && chatSvgPictures.Count == 0;
        test.WaitFor(ChatTextureReleased, 3);
        test.Check("agents markdown: closing the chat frees its texture", ChatTextureReleased);
        test.Run(() =>
        {
            HexAgentChat reloaded = HexAgentChatStore.ReadFile(stored)!;
            drawn = reloaded.Entries.First(entry => entry.Text.Contains("A chart:", StringComparison.Ordinal));
            graphic = reloaded.Entries.First(entry => entry.ToolName?.EndsWith("hex_show_graphic", StringComparison.Ordinal) == true);
            agentChats.Add(reloaded);
            ShowDraftOf(reloaded);
        });
        test.WaitFor(() => graphicsEnabled ? Drawn(drawn) && Drawn(graphic) : GraphicsOff(drawn) && GraphicsOff(graphic), 3);
        test.Check("agents markdown: both SVG entries draw again from a saved chat", () =>
            graphicsEnabled ? Drawn(drawn) && Drawn(graphic) : GraphicsOff(drawn) && GraphicsOff(graphic));

        if (graphicsEnabled)
        {
            HexAgentEntry? portrait = null;
            float narrowWidth = 0;
            test.Run(() =>
            {
                portrait = agentChat!.Say("""
                    <svg xmlns="http://www.w3.org/2000/svg" width="96" height="120" viewBox="0 0 96 120">
                      <rect x="2" y="2" width="92" height="116" rx="9" fill="none" stroke="currentColor"/>
                      <circle cx="48" cy="60" r="18" fill="#4da3f5"/>
                    </svg>
                    """);
                agentChat.Done();
            });
            foreach (int paneWidth in new[] { (int)MIN_SIDE, 900 })
            {
                test.Run(() =>
                {
                    settings.LeftWidth = paneWidth;
                    ApplyPanelSizes();
                });
                test.Wait();
                test.Run(() => ScrollTo(portrait!));
                test.WaitFor(() => Drawn(portrait), 3);
                test.Check($"agents markdown: a portrait SVG fills the pane at width setting {paneWidth}", () =>
                    Drawn(portrait) && PictureOf(portrait) is { } picture && picture.Size.Y > picture.Size.X
                    && (paneWidth == (int)MIN_SIDE || picture.Size.X > narrowWidth));
                test.Run(() =>
                {
                    if (PictureOf(portrait) is { } picture)
                    {
                        if (paneWidth == (int)MIN_SIDE)
                            narrowWidth = picture.Size.X;
                        Console.WriteLine($"[Hex self-test]   portrait: pane {paneWidth}, content {picture.Size.X:0} × {picture.Size.Y:0}, texture {picture.Texture?.Width} × {picture.Texture?.Height}");
                    }
                });
            }
        }

        test.Run(() =>
        {
            HexModules.SetEnabled(HexModuleId.Graphics, false);
            agentChat!.Touch(drawn!);
            agentChat.Touch(graphic!);
            ScrollTo(drawn!);
        });
        test.WaitFor(() => GraphicsOff(drawn) && GraphicsOff(graphic), 3);
        test.Check("agents markdown: SVG shows source and the Modules button with Graphics off", () =>
            GraphicsOff(drawn) && GraphicsOff(graphic));
        test.Run(() =>
        {
            if (RowOfEntry(drawn) is { } row)
                Descendants(row).OfType<Button>().FirstOrDefault(button => button.Label == Said("agents_panel.svg_open_modules"))?.OnPressed?.Invoke();
        });
        test.Check("agents markdown: the Graphics-off button opens Modules settings", () =>
            AgentSettingsPage?.Settings.Any(entry => entry.Key == "module_graphics" && entry.Group == EditorSettingsCatalog.MODULES) == true);
        test.Run(() =>
        {
            CloseSettings();
            HexModules.SetEnabled(HexModuleId.Graphics, graphicsEnabled);
        });

        test.Run(() =>
        {
            ClearAgentChat();
            settings.LeftWidth = width;
            settings.UiAnimation = motion;
            ApplyPanelSizes();
            ShowSide(HexSide.Explorer);
            if (OpenDocument(spaced) is { } linkTarget)
                CloseDocument(linkTarget);
            CloseNow();
        });
    }
}
