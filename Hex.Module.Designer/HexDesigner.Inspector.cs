using System.Numerics;

using Horizon.Engine;
using Horizon.HIDL.Runtime;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Scripting;

namespace Hex.Dawn;

// The inspector, one row per property of whatever is selected.
internal sealed partial class HexDesigner
{
    /* The inspector: one row per property of whatever is selected, each with an editor for the kind of value it is */

    private UIComponent? lastInspectedComponent;
    private readonly Dictionary<string, Action<IRuntimeValue>> editorUpdaters = new(StringComparer.Ordinal);

    /// <summary>Updates existing inspector editor values in place after canvas drag/resize without tearing down controls or resetting scroll.</summary>
    internal void SyncInspectorValuesInPlace()
    {
        if (document.Selected is not { } selected || !ReferenceEquals(selected, lastInspectedComponent) || editorUpdaters.Count == 0)
        {
            inspectorDirty = true;
            return;
        }

        foreach (var (name, updater) in editorUpdaters)
        {
            if (HexDocument.TryRead(selected, name, out IRuntimeValue current))
                updater(current);
        }
    }

    internal void RebuildInspector()
    {
        inspectorScroll.Visible = true;

        bool sameTarget = ReferenceEquals(document.Selected, lastInspectedComponent);
        float savedOffset = sameTarget ? inspectorScroll.Offset : 0.0f;

        editors.Clear();
        editorUpdaters.Clear();
        inspectorRows.Clear();
        foreach (var child in inspector.Children.ToArray())
            inspector.Remove(child);

        inspectorScroll.Offset = savedOffset;

        if (document.Selected is not { } selected)
        {
            lastInspectedComponent = null;
            window.Hint(inspector, context.Strings.Said("designer_inspector.select_something"));
            return;
        }

        lastInspectedComponent = selected;

        // With several things selected the rows are those of the one picked last, and what is changed in them is
        // changed for all of them that have such a thing to change
        if (document.Selection.Count > 1)
            layout.Instantiate(NOTE_TEMPLATE, inspector).Get<Label>("note").Text = context.Strings.Said("designer_inspector.things_selected", ("count", document.Selection.Count.ToString()));

        string kind = UIModule.KindOf(selected) ?? selected.GetType().Name;

        // The rows go into folding sections by what they are about, the kind's own after what everything has, so a
        // long list of properties is the part somebody is working on and not a wall of it
        var sections = new Dictionary<string, Collapsible>();
        foreach (string title in SectionOrder)
            sections[title == KIND_SECTION ? kind.Replace('_', ' ') : title] = null!;

        AddRow(Section(sections, SectionOf("name", kind)), "name", into => NameEditor(selected, into));
        AddRow(Section(sections, SectionOf("kind", kind)), "kind", into =>
        {
            var shown = Editor(EditorTemplate.Kind, into).Get<Label>("kind");
            shown.Text = kind;
            shown.Size = shown.Size with { X = EditorWidth };
            return shown;
        });

        foreach (var (name, value) in HexDocument.ReadProperties(selected))
        {
            // Handlers are functions, there is nothing to type one into
            if (value is FunctionValue or NativeFunctionValue or NullValue)
                continue;

            AddRow(Section(sections, SectionOf(name, kind)), name, into => CreateEditor(selected, name, value, into));
        }
    }

    // The templates of what the inspector is made of, next to the editor's own layout
    private const string NOTE_TEMPLATE = "note.hor", HINT_TEMPLATE = "hint.hor";

    private enum EditorTemplate { Text, Number, YesNo, Choice, Slider, Pair, Four, Colour, Kind, Section }

    private static string TemplateOf(EditorTemplate template) => template switch
    {
        EditorTemplate.Text => "editors/text.hor",
        EditorTemplate.Number => "editors/number.hor",
        EditorTemplate.YesNo => "editors/yes_no.hor",
        EditorTemplate.Choice => "editors/choice.hor",
        EditorTemplate.Slider => "editors/slider.hor",
        EditorTemplate.Pair => "editors/pair.hor",
        EditorTemplate.Four => "editors/four.hor",
        EditorTemplate.Colour => "editors/colour.hor",
        EditorTemplate.Kind => "editors/kind.hor",
        _ => "editors/section.hor"
    };

    /// <summary>Helper method to build one of the inspector's templates inside of something.</summary>
    private UILayout Editor(EditorTemplate template, UIComponent into) => layout.Instantiate(TemplateOf(template), into);

    private UIComponent NameEditor(UIComponent selected, UIComponent into)
    {
        var box = Editor(EditorTemplate.Text, into).Get<TextBox>("box");
        box.Text = document.NameOf(selected);
        box.Placeholder = "Component name";
        box.MaxLength = 32;
        box.Size = box.Size with { X = EditorWidth };
        box.OnChanged = text =>
        {
            if (document.Rename(selected, text))
            {
                treeDirty = codeDirty = true;
                context.Notices.Say(context.Strings.Said("designer_inspector.renamed_to", ("name", text)));
            }
            else
            {
                context.Notices.Say(context.Strings.Said("designer_inspector.name_refused", ("name", text)), error: true);
            }
        };

        return box;
    }

    // The sections of the properties, in the order they come, the one named after the kind standing in for its own
    private const string KIND_SECTION = "*";
    private static readonly string[] SectionOrder = ["general", KIND_SECTION, "placement", "hover", "entrance", "resizing", "look"];

    // Which sections were folded away, by title, kept from one thing selected to the next and the one after
    private readonly HashSet<string> foldedSections = [];

    /// <summary>Helper method to say which section of the properties a property goes in.</summary>
    private static string SectionOf(string name, string kind) => name switch
    {
        "name" or "kind" or "visible" or "enabled" or "layer" or "tooltip" => "general",
        "pos" or "size" or "anchor" or "pivot" or "fill" or "padding" or "scale" or "z" => "placement",
        "resize" or "min_size" or "max_size" => "resizing",
        "glass" or "lift" => "look",
        _ when name.StartsWith("hover") => "hover",
        _ when name.StartsWith("intro") => "entrance",
        _ => kind.Replace('_', ' ')
    };

    /// <summary>
    /// Helper method to find the section a row goes into, making it out of its template the first time it is asked for.
    /// It is put in its place among the ones there are by the order they come in, whichever of them happened to be made first.
    /// </summary>
    private Collapsible Section(Dictionary<string, Collapsible> sections, string title)
    {
        if (sections.TryGetValue(title, out var section) && section is not null)
            return section;

        section = Editor(EditorTemplate.Section, inspector).Get<Collapsible>("section");
        section.Title = title switch
        {
            "general" => context.Strings.Said("designer_inspector.section_general"),
            "placement" => context.Strings.Said("designer_inspector.section_placement"),
            "hover" => context.Strings.Said("designer_inspector.section_hover"),
            "entrance" => context.Strings.Said("designer_inspector.section_entrance"),
            "resizing" => context.Strings.Said("designer_inspector.section_resizing"),
            "look" => context.Strings.Said("designer_inspector.section_look"),

            // The kind's own, its name with a capital the way the others have one
            _ => title.Length > 0 ? char.ToUpperInvariant(title[0]) + title[1..] : title
        };
        section.Expanded = !foldedSections.Contains(title);
        section.OnToggled = open =>
        {
            if (open) foldedSections.Remove(title);
            else foldedSections.Add(title);
        };

        sections[title] = section;

        // Before the first one made already that comes after it, and after what is said over all of them
        IReadOnlyList<UIComponent> children = inspector.Children;
        int index = 0;
        while (index < children.Count && children[index] is not Collapsible)
            index++;
        foreach (var (other, made) in sections)
        {
            if (other == title)
                break;
            if (made is not null && made != section && made.Parent == inspector)
                index = IndexOf(children, made) + 1;
        }

        inspector.MoveChild(section, index);
        return section;
    }

    // Where a child is among the inspector's, -1 for not there, without a copy of them all for each look
    private static int IndexOf(IReadOnlyList<UIComponent> children, UIComponent child)
    {
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] == child)
                return i;
        }

        return -1;
    }

    /// <summary>
    /// Helper method to play the entrance of everything in the layout from the start, the way loading it in a
    /// program does. The whole of it and not only what is selected, a delay means nothing without the rest.
    /// </summary>
    internal void PlayIntros()
    {
        document.PlayIntros();
        context.Notices.Say(context.Strings.Said("designer_inspector.playing_entrances"));
    }

    // The properties that name a piece of art of the skin, the look of anything that has one, a panel's backdrop,
    // what an image shows, the handle of a slider
    private static readonly HashSet<string> ArtProperties = ["style", "background", "region", "handle"];

    // The menu of art that was opened last, for the self-test to find its tiles
    internal ArtPicker? artPicker;

    /// <summary>Formats an internal snake_case property key into sentence-case display text (e.g. "slide_time" -> "Slide time").</summary>
    internal static string FormatPropertyLabel(string name)
    {
        if (string.IsNullOrEmpty(name))
            return name;

        string spaced = name.Replace('_', ' ');
        return char.ToUpperInvariant(spaced[0]) + spaced[1..];
    }

    private static string PlaceholderFor(string name) => name switch
    {
        "name" => "Component name",
        "tooltip" => "Hover tip",
        "layer" => "Default",
        "style" or "background" or "region" or "handle" => "Skin default",
        "icon" or "icon_file" or "image" => "None",
        "template" or "file" => "Path to .hor",
        "text" or "label" or "title" => "Empty",
        "placeholder" => "Hint text",
        _ => "None"
    };

    /// <summary>
    /// Helper method to add a row for a property, the row out of the inspector's template and its editor made inside of
    /// the room it leaves for one. A property with nothing to edit it with gets no row.
    /// </summary>
    private bool HasMixedSelectionValue(UIComponent primary, string name)
    {
        if (document.Selection.Count <= 1 || !HexDocument.TryRead(primary, name, out IRuntimeValue baseVal))
            return false;
        string baseStr = baseVal.ToString() ?? string.Empty;
        foreach (UIComponent other in document.Selection)
        {
            if (ReferenceEquals(other, primary)) continue;
            if (HexDocument.TryRead(other, name, out IRuntimeValue otherVal) && !string.Equals(baseStr, otherVal.ToString() ?? string.Empty, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private readonly Dictionary<string, UIComponent> defaultKindSamples = new(StringComparer.Ordinal);

    private bool TryGetDefaultPropertyValue(UIComponent target, string name, out IRuntimeValue defaultValue)
    {
        defaultValue = default!;
        string? kind = UIModule.KindOf(target);
        if (string.IsNullOrEmpty(kind))
            return false;

        if (!defaultKindSamples.TryGetValue(kind, out UIComponent? sample))
        {
            sample = UIModule.CreateDetached(kind);
            if (sample is null)
                return false;
            defaultKindSamples[kind] = sample;
        }

        return HexDocument.TryRead(sample, name, out defaultValue);
    }

    private bool IsModifiedFromDefault(UIComponent target, string name, out IRuntimeValue? defaultValue)
    {
        defaultValue = null;
        if (name is "name" or "kind")
            return false;
        if (!HexDocument.TryRead(target, name, out IRuntimeValue cur)
            || !TryGetDefaultPropertyValue(target, name, out IRuntimeValue def))
        {
            return false;
        }
        defaultValue = def;
        return !string.Equals(cur.ToString() ?? string.Empty, def.ToString() ?? string.Empty, StringComparison.Ordinal);
    }

    private void AddRow(UIComponent section, string name, Func<StackPanel, UIComponent?> make)
    {
        var row = layout.Item(inspector, section);

        var caption = row.Get<Label>("caption");
        UIComponent? sel = document.Selected;
        bool mixed = sel is not null && HasMixedSelectionValue(sel, name);
        IRuntimeValue? defaultValue = null;
        bool modified = sel is not null && IsModifiedFromDefault(sel, name, out defaultValue);
        string label = FormatPropertyLabel(name);
        if (mixed) label += " *";
        else if (modified) label = "[color:#60a5fa]•[/color] " + label;
        caption.Text = label;
        caption.Size = caption.Size with { X = CaptionWidth };

        var room = row.Get<StackPanel>("editor");
        if (make(room) is not { } editor)
        {
            section.Remove(row.Get<UIComponent>("row"));
            return;
        }

        // Right-click row to reset modified properties back to component default
        if (sel is not null && defaultValue is not null)
        {
            UIComponent target = sel;
            IRuntimeValue resetTo = defaultValue;
            row.Get<UIComponent>("row").OnContextMenu = at =>
            {
                var menu = new Menu(FormatPropertyLabel(name));
                menu.Add($"Reset to default ({resetTo})", () =>
                {
                    Set(target, name, resetTo);
                    inspectorDirty = true;
                    context.Notices.Say($"Reset {name} to default");
                }, icon: "discard");
                ContextMenu.Show(chrome, at, menu);
            };
        }

        // What the property does, on its name and on whatever is in the editor that has nothing of its own to say
        string help = UIPropertyHelp.Describe(sel is { } shown ? UIModule.KindOf(shown) : null, name);
        caption.Tooltip = mixed
            ? $"{help}\n(Mixed values across {document.Selection.Count} selected components)"
            : modified
                ? $"{help}\n(Modified — right-click row to reset to default)"
                : help;
        room.Tooltip = help;
        editors[name] = editor;
        inspectorRows[name] = (row.Get<UIComponent>("row"), section);
    }

    // Every row of the inspector by its property and the section it's in, for the Properties panel's filter
    private readonly Dictionary<string, (UIComponent Row, UIComponent Section)> inspectorRows = [];

    /// <summary>
    /// The rows narrowed down to the properties whose names have some text in them, the sections left with none taken away
    /// with them, everything back for an empty filter. The Properties panel's filter box.
    /// </summary>
    internal void FilterRows(string text)
    {
        text = text.Trim();
        var shownSections = new HashSet<UIComponent>();
        foreach (var (name, (row, section)) in inspectorRows)
        {
            row.Visible = text.Length == 0
                || name.Replace('_', ' ').Contains(text, StringComparison.OrdinalIgnoreCase)
                || name.Contains(text, StringComparison.OrdinalIgnoreCase)
                || FormatPropertyLabel(name).Contains(text, StringComparison.OrdinalIgnoreCase);
            if (row.Visible)
                shownSections.Add(section);
        }

        foreach (var (_, section) in inspectorRows.Values)
            section.Visible = text.Length == 0 || shownSections.Contains(section);
    }

    /// <summary>A number box of an editor's template, given its value, its width and what a change does.</summary>
    private static NumberBox Number(UILayout made, string part, float width, float value, Action<float> changed)
    {
        var number = made.Get<NumberBox>(part);
        number.Value = value;
        number.Size = number.Size with { X = width };
        number.OnValueChanged = changed;
        return number;
    }

    private UIComponent? CreateEditor(UIComponent target, string name, IRuntimeValue value, StackPanel into)
    {
        switch (value)
        {
            case NumberValue number when Ranges.ContainsKey(name) || (name == "value" && target is Slider):
            {
                // A slider for getting there quickly and the number next to it for getting there exactly
                var (min, max) = target is Slider ranged && name == "value" ? (ranged.Min, ranged.Max) : Ranges[name];
                var made = Editor(EditorTemplate.Slider, into);

                var slider = made.Get<Slider>("slider");
                slider.Min = min;
                slider.Max = max;
                slider.Value = number.Value;
                slider.Size = slider.Size with { X = EditorWidth - 72 };

                NumberBox exact = Number(made, "exact", 68, number.Value, changed =>
                {
                    slider.Value = changed;
                    Set(target, name, new NumberValue(changed));
                });
                exact.DragStep = (max - min) / 100.0f;

                slider.OnChanged = changed =>
                {
                    // To the hundredth, nobody wants 0.3478 seconds
                    changed = MathF.Round(changed, 2);
                    exact.Value = changed;
                    Set(target, name, new NumberValue(changed));
                };
                return made.Get<StackPanel>("row");
            }

            case NumberValue number:
                return Number(Editor(EditorTemplate.Number, into), "number", EditorWidth, number.Value, changed => Set(target, name, new NumberValue(changed)));

            case BooleanValue boolean:
            {
                // A switch, the way a Mac's inspector has yes or no. It was "< yes >" with the accent's arrows either
                // side, on every other row
                var toggle = Editor(EditorTemplate.YesNo, into).Get<ToggleButton>("toggle");
                toggle.Size = toggle.Size with { X = EditorWidth };
                toggle.State = boolean.Value;
                toggle.OnPressed = () => Set(target, name, new BooleanValue(toggle.State));
                return toggle;
            }

            case StringValue text when name is "anchor" or "pivot":
            {
                // Visual 9-point Anchor/Pivot matrix paired with dropdown
                var host = into.Add(new StackPanel
                {
                    Direction = UIDirection.Horizontal,
                    Spacing = 6.0f,
                    Size = new Vector2(EditorWidth, 54.0f)
                });
                var grid = host.Add(new GridPanel
                {
                    Columns = 3,
                    Spacing = 2.0f,
                    Size = new Vector2(54.0f, 54.0f)
                });
                string[] origins = ["top_left", "top", "top_right", "left", "center", "right", "bottom_left", "bottom", "bottom_right"];
                var cells = new Button[9];
                var choice = host.Add(new Dropdown
                {
                    Options = Choices.TryGetValue(name, out var ch) ? ch : origins,
                    Value = text.Value,
                    Size = new Vector2(MathF.Max(60.0f, EditorWidth - 60.0f), EDITOR_HEIGHT)
                });

                void SyncMatrix(string val)
                {
                    for (int k = 0; k < 9; k++)
                    {
                        bool on = string.Equals(origins[k], val, StringComparison.OrdinalIgnoreCase);
                        cells[k].Selected = on;
                        cells[k].Tone = on ? Horizon.UI.Skinning.UITone.Accent : Horizon.UI.Skinning.UITone.Neutral;
                        cells[k].Tinted = on;
                    }
                }

                for (int i = 0; i < 9; i++)
                {
                    string originVal = origins[i];
                    cells[i] = grid.Add(new Button
                    {
                        Style = "button_flat",
                        Animated = false,
                        Tooltip = originVal.Replace('_', ' '),
                        Size = new Vector2(16.0f, 16.0f),
                        OnPressed = () =>
                        {
                            choice.Value = originVal;
                            SyncMatrix(originVal);
                            Set(target, name, new StringValue(originVal));
                        }
                    });
                }

                SyncMatrix(text.Value);
                choice.OnChanged = chosen =>
                {
                    SyncMatrix(chosen);
                    Set(target, name, new StringValue(chosen));
                };
                editorUpdaters[name] = updated =>
                {
                    if (updated is StringValue sv && !choice.IsOpen)
                    {
                        choice.Value = sv.Value;
                        SyncMatrix(sv.Value);
                    }
                };
                return host;
            }

            case StringValue text when name == "fill":
            {
                // Quick visual segmented stretch strip (None / H / V / Both)
                var strip = into.Add(new StackPanel
                {
                    Direction = UIDirection.Horizontal,
                    Spacing = 2.0f,
                    Size = new Vector2(EditorWidth, EDITOR_HEIGHT)
                });
                (string Key, string Label)[] modes = [("none", "None"), ("horizontal", "H"), ("vertical", "V"), ("both", "Both")];
                float btnW = MathF.Floor((EditorWidth - 6.0f) / 4.0f);
                var buttons = new Button[4];

                void SyncFill(string val)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        bool on = string.Equals(modes[k].Key, val, StringComparison.OrdinalIgnoreCase);
                        buttons[k].Selected = on;
                        buttons[k].Tone = on ? Horizon.UI.Skinning.UITone.Accent : Horizon.UI.Skinning.UITone.Neutral;
                        buttons[k].Tinted = on;
                    }
                }

                for (int i = 0; i < 4; i++)
                {
                    string key = modes[i].Key;
                    buttons[i] = strip.Add(new Button(modes[i].Label)
                    {
                        Style = "button_flat",
                        Animated = false,
                        Tooltip = $"Fill: {key}",
                        Size = new Vector2(btnW, 24.0f),
                        OnPressed = () =>
                        {
                            SyncFill(key);
                            Set(target, name, new StringValue(key));
                        }
                    });
                }

                SyncFill(text.Value);
                editorUpdaters[name] = updated =>
                {
                    if (updated is StringValue sv) SyncFill(sv.Value);
                };
                return strip;
            }

            case StringValue text when Choices.TryGetValue(name, out var choices):
            {
                var choice = Editor(EditorTemplate.Choice, into).Get<Dropdown>("choice");
                choice.Options = choices;
                choice.Size = choice.Size with { X = EditorWidth };
                choice.Value = text.Value;
                choice.OnChanged = chosen => Set(target, name, new StringValue(chosen));
                editorUpdaters[name] = updated =>
                {
                    if (updated is StringValue sv && !choice.IsOpen) choice.Value = sv.Value;
                };
                return choice;
            }

            case StringValue text:
            {
                var box = Editor(EditorTemplate.Text, into).Get<TextBox>("box");
                box.Text = text.Value;
                box.Placeholder = PlaceholderFor(name);
                box.Size = box.Size with { X = EditorWidth };

                box.OnChanged = typed => Set(target, name, new StringValue(typed));

                // What names a piece of the skin's art gets a button that shows the lot of it to pick from, the
                // art of the skin the layouts are shown in and not the plain one the editor wears
                if (ArtProperties.Contains(name) && stage.Skin is { } art)
                {
                    box.ButtonLabel = "...";
                    box.Tooltip = context.Strings.Said("designer_inspector.art_button_tooltip");
                    box.OnButtonPressed = () => artPicker = ArtPicker.Show(chrome, art, box.Text, chosen =>
                    {
                        box.Text = chosen;
                        Set(target, name, new StringValue(chosen));
                        context.Notices.Say(context.Strings.Said("designer_inspector.property_is", ("property", name), ("chosen", chosen)));
                    });
                }
                else if (name == "icon")
                {
                    box.ButtonLabel = "...";
                    box.Tooltip = "Pick a built-in Codicon";
                    box.OnButtonPressed = () => ShowIconPickerMenu(box, target, name);
                }

                editorUpdaters[name] = updated =>
                {
                    if (updated is StringValue sv && !box.IsFocused) box.Text = sv.Value;
                };
                return box;
            }

            case ListValue listVal:
            {
                // Editable comma-separated array editor for options, tabs, items
                string FormatItems(ListValue lv) => string.Join(", ", lv.Items.Select(item => item is StringValue sv ? sv.Value : item.ToString()));
                var box = Editor(EditorTemplate.Text, into).Get<TextBox>("box");
                box.Text = FormatItems(listVal);
                box.Placeholder = "Item 1, Item 2, ...";
                box.Size = box.Size with { X = EditorWidth };
                box.OnSubmitted = typed =>
                {
                    var items = typed.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => (IRuntimeValue)new StringValue(s))
                        .ToList();
                    Set(target, name, new ListValue(items));
                };
                return box;
            }

            case Vector2Value vector:
            {
                Vector2 current = vector.Value;
                var made = Editor(EditorTemplate.Pair, into);

                // The rest of what is selected only takes the number that was changed, each keeps its other one.
                // Setting the x of five things mustn't put them all at the same y
                NumberBox nx = Number(made, "x", (EditorWidth - 4) / 2, current.X, x =>
                {
                    current.X = x;
                    Set(target, name, new Vector2Value(current), theirs => theirs is Vector2Value had ? new Vector2Value(had.Value with { X = x }) : null);
                });
                NumberBox ny = Number(made, "y", (EditorWidth - 4) / 2, current.Y, y =>
                {
                    current.Y = y;
                    Set(target, name, new Vector2Value(current), theirs => theirs is Vector2Value had ? new Vector2Value(had.Value with { Y = y }) : null);
                });
                editorUpdaters[name] = updated =>
                {
                    if (updated is Vector2Value vv && !nx.IsFocused && !ny.IsFocused)
                    {
                        current = vv.Value;
                        nx.Value = vv.Value.X;
                        ny.Value = vv.Value.Y;
                    }
                };
                return made.Get<StackPanel>("row");
            }

            case Vector4Value vector:
            {
                // Colours go from 0 to 1, everything else with four numbers is edges in pixels (L / T / R / B).
                bool colour = IsColorProperty(name);
                Vector4 current = vector.Value;
                var made = Editor(colour ? EditorTemplate.Colour : EditorTemplate.Four, into);
                var numbers = new NumberBox[4];
                ColorPicker? picker = colour ? made.Get<ColorPicker>("picker") : null;
                string[] parts = ["a", "b", "c", "d"];
                string[] tips = colour ? ["Red", "Green", "Blue", "Alpha"] : ["Left", "Top", "Right", "Bottom"];

                bool uniformEdges = false;
                if (!colour && made.Get<StackPanel>("row") is { } edgeRow)
                {
                    float cellW = MathF.Floor((EditorWidth - 36) / 4);
                    for (int i = 0; i < 4; i++)
                    {
                        int component = i;
                        numbers[i] = Number(made, parts[i], cellW, current[i], changed =>
                        {
                            if (uniformEdges)
                            {
                                current = new Vector4(changed, changed, changed, changed);
                                for (int k = 0; k < 4; k++)
                                    if (k != component) numbers[k].Value = changed;
                                Set(target, name, new Vector4Value(current));
                            }
                            else
                            {
                                current[component] = changed;
                                Set(target, name, new Vector4Value(current), theirs =>
                                {
                                    if (theirs is not Vector4Value had) return null;
                                    Vector4 kept = had.Value;
                                    kept[component] = changed;
                                    return new Vector4Value(kept);
                                });
                            }
                        });
                        numbers[i].Tooltip = tips[i];
                        numbers[i].DragStep = 1.0f;
                    }

                    Button linkBtn = null!;
                    linkBtn = edgeRow.Add(new Button
                    {
                        Icon = "link",
                        Style = "button_flat",
                        Animated = false,
                        Tooltip = "Link all 4 edges (uniform padding)",
                        Size = new Vector2(22.0f, 24.0f),
                        OnPressed = () =>
                        {
                            uniformEdges = !uniformEdges;
                            linkBtn.Selected = uniformEdges;
                            linkBtn.Tone = uniformEdges ? Horizon.UI.Skinning.UITone.Accent : Horizon.UI.Skinning.UITone.Neutral;
                        }
                    });
                    return edgeRow;
                }

                for (int i = 0; i < 4; i++)
                {
                    int component = i;
                    numbers[i] = Number(made, parts[i], (EditorWidth - 12) / 4, current[i], changed =>
                    {
                        current[component] = changed;
                        if (picker is not null) picker.Color = current;
                        Set(target, name, new Vector4Value(current), theirs =>
                        {
                            if (theirs is not Vector4Value had) return null;

                            Vector4 kept = had.Value;
                            kept[component] = changed;
                            return new Vector4Value(kept);
                        });
                    });
                    numbers[i].Tooltip = tips[i];
                    numbers[i].DragStep = 0.02f;
                }

                if (picker is null)
                    return made.Get<StackPanel>("row");

                // Compact swatch + collapsible picker + skin token swatches (starts collapsed to keep inspector clean!)
                StackPanel both = made.Get<StackPanel>("both");
                picker.Size = new Vector2(EditorWidth, PICKER_HEIGHT);
                picker.Color = current;
                picker.Visible = false;

                var swatchRow = new StackPanel
                {
                    Direction = UIDirection.Horizontal,
                    Spacing = 4.0f,
                    Size = new Vector2(EditorWidth, 24.0f)
                };
                Button swatchToggle = swatchRow.Add(new Button("Color Picker")
                {
                    Icon = "symbol-color",
                    Style = "button_flat",
                    Animated = false,
                    Fill = UIFill.Horizontal,
                    Size = new Vector2(EditorWidth, 24.0f),
                    OnPressed = () =>
                    {
                        picker.Visible = !picker.Visible;
                        context.Redraw();
                    }
                });
                _ = swatchToggle;
                both.Insert(0, swatchRow);

                picker.OnChanged = picked =>
                {
                    current = new Vector4(MathF.Round(picked.X, 3), MathF.Round(picked.Y, 3), MathF.Round(picked.Z, 3), MathF.Round(picked.W, 3));
                    for (int i = 0; i < 4; i++)
                        numbers[i].Value = current[i];

                    Set(target, name, new Vector4Value(current));
                };
                return both;
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// Helper method to set a property of what the inspector shows, and of everything else that is selected and has
    /// a property by that name, so a row changed with ten things selected is changed for the ten.
    /// </summary>
    /// <param name="forOthers">
    /// What the rest of the selection gets, worked out of what each of them has now, for a change that is only to a
    /// part of the value (one number of a position). Null from it leaves that one alone, left out they all get the value.
    /// </param>
    private static readonly (string Category, string[] Icons)[] IconCategories =
    [
        ("Actions", ["add", "edit", "trash", "save", "play", "debug-pause", "debug-stop", "refresh", "search", "copy", "discard", "redo", "check", "close"]),
        ("Navigation", ["chevron-right", "chevron-down", "arrow-up", "arrow-down", "arrow-left", "arrow-right", "arrow-swap", "home", "compass", "zoom-in", "zoom-out"]),
        ("Files & Media", ["folder", "folder-opened", "folder-library", "file", "file-code", "file-media", "package", "globe", "device-camera-video", "unmute", "mute"]),
        ("Layout & Editor", ["layout", "layers", "list-tree", "split-horizontal", "device-desktop", "device-mobile", "magnet", "symbol-ruler", "symbol-color", "paintcan", "settings", "gear"]),
        ("Status & Indicators", ["eye", "eye-closed", "lock", "unlock", "pin", "star", "bell", "info", "warning", "error", "flame", "plug", "terminal", "bookmark"])
    ];

    private void ShowIconPickerMenu(TextBox box, UIComponent target, string propertyName)
    {
        var menu = new Menu("Pick Icon");
        menu.Add("(None)", () =>
        {
            box.Text = string.Empty;
            Set(target, propertyName, new StringValue(string.Empty));
        }, icon: "close");
        menu.AddSeparator();

        foreach (var (category, icons) in IconCategories)
        {
            var sub = new Menu(category);
            foreach (string iconName in icons)
            {
                string captured = iconName;
                sub.Add(captured, () =>
                {
                    box.Text = captured;
                    Set(target, propertyName, new StringValue(captured));
                }, icon: captured);
            }
            menu.Add(new MenuItem { Label = category, Icon = icons[0], Submenu = sub });
        }

        ContextMenu.Show(chrome, new Vector2(box.Bounds.Min.X, box.Bounds.Min.Y), menu);
    }

    internal static bool IsColorProperty(string name) =>
        name is "color" or "tint" or "outline" or "accent"
        || name.EndsWith("_color", StringComparison.Ordinal);

    internal void Set(UIComponent target, string name, IRuntimeValue value, Func<IRuntimeValue, IRuntimeValue?>? forOthers = null)
    {
        if (target is Include && name == "file" && (value is not StringValue sv || string.IsNullOrWhiteSpace(sv.Value)))
        {
            context.Notices.Say("Include requires a layout file path.", error: true);
            inspectorDirty = true;
            return;
        }

        if (HexDocument.Write(target, name, value) is { } problem)
        {
            context.Notices.Say(problem, error: true);
            return;
        }

        int others = 0;
        foreach (var other in document.Selection)
        {
            if (other == target || !HexDocument.TryRead(other, name, out var theirs))
                continue;

            IRuntimeValue? wanted = forOthers is null ? value : forOthers(theirs);

            // One that won't have it (a kind of value it doesn't take) is left as it was, the rest still get theirs
            if (wanted is null || HexDocument.Write(other, name, wanted) is not null)
                continue;

            others++;
            if (name.StartsWith("intro") || name == "stagger")
                other.PlayIntro();
        }

        if (others > 0)
            context.Notices.Say(context.Strings.Said("designer_inspector.changed_for_things", ("property", name.Replace('_', ' ')), ("count", (others + 1).ToString())));

        codeDirty = true;

        // The tree greys out what is hidden, and the layers are listed by what the components say they are on
        if (name is "visible" or "layer")
            treeDirty = true;

        // An entrance is easier to set up when it is played back every time something about it changes
        if (name.StartsWith("intro") || name == "stagger")
        {
            // The others were set off above, settling here would stop them again
            if (others == 0) document.SettleIntros();
            target.PlayIntro();
        }

        // What a container is shown filled with is up to these two
        if (name is "template" or "preview_count" or "file" && document.RefreshPreviews() is { } missing)
            context.Notices.Say(missing, error: true);
    }
}
