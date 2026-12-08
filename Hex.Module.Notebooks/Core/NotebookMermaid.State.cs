namespace Hex.Core.Notebooks;

internal static partial class NotebookMermaid
{
    private static bool TryRenderStateDiagram(List<string> lines, MermaidTheme theme, out MermaidSvg result, out string? error)
    {
        result = default;
        if (!TryParseStateDiagram(lines, out FlowchartGraph? graph, out error) || graph is null)
            return false;

        FlowchartLayoutResult layout = LayoutFlowchart(graph);
        string svg = RenderFlowchartSvg(layout, theme);
        result = new MermaidSvg(svg, layout.Width, layout.Height, MermaidDiagramKind.State);
        return true;
    }

    internal static bool TryParseStateDiagram(string source, out FlowchartGraph? graph, out string? error)
    {
        List<string> lines = PreprocessLines(source);
        return TryParseStateDiagram(lines, out graph, out error);
    }

    internal static bool TryParseStateDiagram(List<string> lines, out FlowchartGraph? graph, out string? error)
    {
        graph = null;
        error = null;
        if (lines.Count == 0)
        {
            error = "Empty state diagram.";
            return false;
        }

        string header = FirstWord(lines[0]);
        if (!header.Equals("stateDiagram", StringComparison.OrdinalIgnoreCase)
            && !header.Equals("stateDiagram-v2", StringComparison.OrdinalIgnoreCase))
        {
            error = "Expected stateDiagram or stateDiagram-v2 header.";
            return false;
        }

        var model = new FlowchartGraph
        {
            Kind = MermaidDiagramKind.State,
            Direction = FlowchartDirection.TD
        };

        var scopeStack = new Stack<string>();
        int startCount = 0;
        int endCount = 0;

        string? CurrentScope() => scopeStack.Count > 0 ? scopeStack.Peek() : null;

        FlowchartNode EnsureState(string rawId, bool isTarget)
        {
            string trimmed = rawId.Trim();
            if (trimmed == "[*]")
            {
                string scope = CurrentScope() ?? "root";
                string id = isTarget ? $"__end_{scope}_{endCount++}" : $"__start_{scope}_{startCount++}";
                FlowchartNode dot = model.GetOrAddNode(id, CurrentScope());
                dot.Shape = isTarget ? FlowchartNodeShape.EndBullseye : FlowchartNodeShape.StartDot;
                dot.Label = string.Empty;
                dot.ExplicitLabel = true;
                return dot;
            }

            FlowchartNode node = model.GetOrAddNode(trimmed, CurrentScope());
            if (!node.ExplicitLabel)
                node.Shape = FlowchartNodeShape.Rounded;
            return node;
        }

        for (int i = 1; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0)
                continue;

            if (line == "}")
            {
                if (scopeStack.Count > 0)
                    scopeStack.Pop();
                continue;
            }

            string first = FirstWord(line);
            if (first.Equals("direction", StringComparison.OrdinalIgnoreCase))
            {
                if (scopeStack.Count == 0 && TryParseDirection(line[9..].Trim(), out FlowchartDirection dir))
                    model.Direction = dir;
                continue;
            }

            if (first.Equals("note", StringComparison.OrdinalIgnoreCase)
                || first.Equals("classDef", StringComparison.OrdinalIgnoreCase)
                || first.Equals("class", StringComparison.OrdinalIgnoreCase)
                || first.Equals("style", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Composite state: state "Label" as Id {   OR   state Id {
            if (first.Equals("state", StringComparison.OrdinalIgnoreCase) && line.EndsWith('{'))
            {
                string inner = line[5..^1].Trim();
                ParseStateDeclaration(inner, out string id, out string label);
                if (id.Length > 0)
                {
                    model.AddSubgraph(id, label, CurrentScope());
                    scopeStack.Push(id);
                }
                continue;
            }

            // State alias: state "Description" as Id
            if (first.Equals("state", StringComparison.OrdinalIgnoreCase))
            {
                string inner = line[5..].Trim();
                ParseStateDeclaration(inner, out string id, out string label);
                if (id.Length > 0)
                {
                    FlowchartNode node = model.GetOrAddNode(id, CurrentScope());
                    node.Label = label;
                    node.Shape = FlowchartNodeShape.Rounded;
                    node.ExplicitLabel = true;
                }
                continue;
            }

            // Transition: A --> B  or  A --> B : event
            int arrowIdx = line.IndexOf("-->", StringComparison.Ordinal);
            if (arrowIdx > 0)
            {
                string left = line[..arrowIdx].Trim();
                string rightPart = line[(arrowIdx + 3)..].Trim();
                string right;
                string? label = null;
                int colon = rightPart.IndexOf(':');
                if (colon >= 0)
                {
                    right = rightPart[..colon].Trim();
                    label = DecodeLabel(rightPart[(colon + 1)..]);
                    if (label.Length == 0) label = null;
                }
                else
                {
                    right = rightPart;
                }

                if (left.Length > 0 && right.Length > 0)
                {
                    FlowchartNode from = EnsureState(left, isTarget: false);
                    FlowchartNode to = EnsureState(right, isTarget: true);
                    model.Edges.Add(new FlowchartEdge
                    {
                        From = from.Id,
                        To = to.Id,
                        Label = label,
                        Style = FlowchartEdgeStyle.Solid,
                        ArrowEnd = true
                    });
                    if (model.Nodes.Count > MaxNodes || model.Edges.Count > MaxEdges)
                    {
                        error = "State diagram exceeds maximum supported complexity.";
                        return false;
                    }
                }
                continue;
            }

            // State description: StateId : Description
            int descColon = line.IndexOf(':');
            if (descColon > 0)
            {
                string id = line[..descColon].Trim();
                string desc = DecodeLabel(line[(descColon + 1)..]);
                if (id.Length > 0 && desc.Length > 0)
                {
                    FlowchartNode node = model.GetOrAddNode(id, CurrentScope());
                    node.Shape = FlowchartNodeShape.Rounded;
                    node.Label = node.ExplicitLabel ? $"{node.Label}\n{desc}" : $"{id}\n{desc}";
                    node.ExplicitLabel = true;
                }
            }
        }

        if (model.Nodes.Count == 0)
        {
            error = "State diagram contains no states.";
            return false;
        }

        ResolveSubgraphEdges(model);
        graph = model;
        return true;
    }

    private static void ParseStateDeclaration(string text, out string id, out string label)
    {
        int asIdx = text.LastIndexOf(" as ", StringComparison.OrdinalIgnoreCase);
        if (asIdx > 0)
        {
            label = DecodeLabel(text[..asIdx]);
            id = text[(asIdx + 4)..].Trim();
        }
        else
        {
            id = DecodeLabel(text);
            label = id;
        }
    }
}
