using System.Numerics;
using System.Text;

namespace Hex.Core.Notebooks;

internal enum FlowchartDirection
{
    TD,
    BT,
    LR,
    RL
}

internal enum FlowchartNodeShape
{
    Rectangle,
    Rounded,
    Stadium,
    Diamond,
    Circle,
    DoubleCircle,
    Hexagon,
    Subroutine,
    Cylinder,
    Parallelogram,
    Asymmetric,
    StartDot,
    EndBullseye
}

internal enum FlowchartEdgeStyle
{
    Solid,
    Dotted,
    Thick
}

internal sealed class FlowchartNode
{
    public required string Id { get; init; }
    public string Label { get; set; } = string.Empty;
    public FlowchartNodeShape Shape { get; set; } = FlowchartNodeShape.Rectangle;
    public string? SubgraphId { get; set; }
    public int Order { get; init; }
    public bool ExplicitLabel { get; set; }

    // Computed during layout
    public List<string> Lines { get; set; } = [];
    public int Rank { get; set; }
    public int Lane { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }

    public float CenterX => X + Width * 0.5f;
    public float CenterY => Y + Height * 0.5f;
    public float Right => X + Width;
    public float Bottom => Y + Height;
}

internal sealed class FlowchartEdge
{
    public required string From { get; set; }
    public required string To { get; set; }
    public string? Label { get; set; }
    public FlowchartEdgeStyle Style { get; set; } = FlowchartEdgeStyle.Solid;
    public bool ArrowStart { get; set; }
    public bool ArrowEnd { get; set; } = true;
    public bool IsBackEdge { get; set; }
}

internal sealed class FlowchartSubgraph
{
    public required string Id { get; init; }
    public required string Label { get; set; }
    public string? ParentId { get; init; }
    public int Order { get; init; }
    public List<string> NodeIds { get; } = [];
    public List<string> ChildSubgraphIds { get; } = [];

    // Computed during layout
    public float X { get; set; }
    public float Y { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }
    public float Right => X + Width;
    public float Bottom => Y + Height;
}

internal sealed class FlowchartGraph
{
    public FlowchartDirection Direction { get; set; } = FlowchartDirection.TD;
    public List<FlowchartNode> Nodes { get; } = [];
    public Dictionary<string, FlowchartNode> NodeById { get; } = new(StringComparer.Ordinal);
    public List<FlowchartEdge> Edges { get; } = [];
    public List<FlowchartSubgraph> Subgraphs { get; } = [];
    public Dictionary<string, FlowchartSubgraph> SubgraphById { get; } = new(StringComparer.Ordinal);
    public MermaidDiagramKind Kind { get; set; } = MermaidDiagramKind.Flowchart;

    public FlowchartNode GetOrAddNode(string id, string? currentSubgraphId)
    {
        if (NodeById.TryGetValue(id, out FlowchartNode? existing))
        {
            if (existing.SubgraphId is null && currentSubgraphId is not null)
            {
                existing.SubgraphId = currentSubgraphId;
                SubgraphById[currentSubgraphId].NodeIds.Add(id);
            }
            return existing;
        }

        var node = new FlowchartNode
        {
            Id = id,
            Label = id,
            Order = Nodes.Count,
            SubgraphId = currentSubgraphId
        };
        Nodes.Add(node);
        NodeById[id] = node;
        if (currentSubgraphId is not null)
            SubgraphById[currentSubgraphId].NodeIds.Add(id);
        return node;
    }

    public FlowchartSubgraph AddSubgraph(string id, string label, string? parentId)
    {
        if (SubgraphById.TryGetValue(id, out FlowchartSubgraph? existing))
        {
            if (!string.IsNullOrWhiteSpace(label))
                existing.Label = label;
            return existing;
        }

        var sg = new FlowchartSubgraph
        {
            Id = id,
            Label = label,
            ParentId = parentId,
            Order = Subgraphs.Count
        };
        Subgraphs.Add(sg);
        SubgraphById[id] = sg;
        if (parentId is not null && SubgraphById.TryGetValue(parentId, out FlowchartSubgraph? parent))
            parent.ChildSubgraphIds.Add(id);
        return sg;
    }
}

internal sealed record FlowchartLayoutResult(FlowchartGraph Graph, float Width, float Height);

internal static partial class NotebookMermaid
{
    private const float FLOW_FONT_SIZE = 12.5f;
    private const float FLOW_LINE_HEIGHT = 16.5f;
    private const float FLOW_SUBGRAPH_FONT = 12.0f;
    private const float FLOW_EDGE_FONT = 11.0f;
    private const float FLOW_NODE_PAD_X = 14.0f;
    private const float FLOW_NODE_PAD_Y = 10.0f;
    private const float FLOW_SUBGRAPH_PAD_X = 14.0f;
    private const float FLOW_SUBGRAPH_HEADER_H = 30.0f;
    private const float FLOW_SUBGRAPH_PAD_BOTTOM = 14.0f;
    private const float FLOW_CANVAS_MARGIN = 20.0f;

    private static bool TryRenderFlowchart(List<string> lines, MermaidTheme theme, out MermaidSvg result, out string? error)
    {
        result = default;
        if (!TryParseFlowchart(lines, out FlowchartGraph? graph, out error) || graph is null)
            return false;

        FlowchartLayoutResult layout = LayoutFlowchart(graph);
        string svg = RenderFlowchartSvg(layout, theme);
        result = new MermaidSvg(svg, layout.Width, layout.Height, graph.Kind);
        return true;
    }

    internal static bool TryParseFlowchart(string source, out FlowchartGraph? graph, out string? error)
    {
        List<string> lines = PreprocessLines(source);
        if (lines.Count == 0)
        {
            graph = null;
            error = "Mermaid block is empty.";
            return false;
        }
        return TryParseFlowchart(lines, out graph, out error);
    }

    internal static bool TryParseFlowchart(List<string> lines, out FlowchartGraph? graph, out string? error)
    {
        graph = null;
        error = null;
        if (lines.Count == 0)
        {
            error = "Empty flowchart.";
            return false;
        }

        string header = lines[0].TrimEnd(';').Trim();
        string[] headerParts = header.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (headerParts.Length == 0 || (!headerParts[0].Equals("flowchart", StringComparison.OrdinalIgnoreCase)
            && !headerParts[0].Equals("graph", StringComparison.OrdinalIgnoreCase)))
        {
            error = "Expected flowchart or graph header.";
            return false;
        }

        var model = new FlowchartGraph();
        if (headerParts.Length >= 2)
        {
            if (TryParseDirection(headerParts[1], out FlowchartDirection dir))
                model.Direction = dir;
            else
            {
                error = $"Unknown flowchart direction '{headerParts[1]}'.";
                return false;
            }
        }

        var subgraphStack = new Stack<string>();
        int autoSubgraphIndex = 0;

        for (int lineIdx = 1; lineIdx < lines.Count; lineIdx++)
        {
            foreach (string rawStmt in SplitStatements(lines[lineIdx]))
            {
                string stmt = rawStmt.Trim();
                if (stmt.Length == 0)
                    continue;

                string first = FirstWord(stmt);
                if (first.Equals("end", StringComparison.OrdinalIgnoreCase) && stmt.Length == 3)
                {
                    if (subgraphStack.Count > 0)
                        subgraphStack.Pop();
                    continue;
                }

                if (first.Equals("subgraph", StringComparison.OrdinalIgnoreCase))
                {
                    ParseSubgraphHeader(stmt[8..].Trim(), ref autoSubgraphIndex, out string sgId, out string sgLabel);
                    string? parentId = subgraphStack.Count > 0 ? subgraphStack.Peek() : null;
                    model.AddSubgraph(sgId, sgLabel, parentId);
                    subgraphStack.Push(sgId);
                    continue;
                }

                if (first.Equals("direction", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = stmt[9..].Trim();
                    if (subgraphStack.Count == 0 && TryParseDirection(rest, out FlowchartDirection dir))
                        model.Direction = dir;
                    continue;
                }

                // Styling / metadata directives are safely ignored rather than treated as bogus nodes.
                if (first.Equals("classDef", StringComparison.OrdinalIgnoreCase)
                    || first.Equals("class", StringComparison.OrdinalIgnoreCase)
                    || first.Equals("style", StringComparison.OrdinalIgnoreCase)
                    || first.Equals("linkStyle", StringComparison.OrdinalIgnoreCase)
                    || first.Equals("click", StringComparison.OrdinalIgnoreCase)
                    || first.Equals("accTitle", StringComparison.OrdinalIgnoreCase)
                    || first.Equals("accDescr", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? currentSubgraph = subgraphStack.Count > 0 ? subgraphStack.Peek() : null;
                if (!ParseFlowchartStatement(stmt, model, currentSubgraph, out error))
                    return false;

                if (model.Nodes.Count > MaxNodes || model.Edges.Count > MaxEdges)
                {
                    error = "Mermaid flowchart exceeds the maximum supported complexity.";
                    return false;
                }
            }
        }

        if (model.Nodes.Count == 0)
        {
            error = "Flowchart contains no nodes.";
            return false;
        }

        ResolveSubgraphEdges(model);
        graph = model;
        return true;
    }

    internal static bool TryParseDirection(string token, out FlowchartDirection direction)
    {
        switch (token.Trim().ToUpperInvariant())
        {
            case "TD":
            case "TB":
                direction = FlowchartDirection.TD;
                return true;
            case "BT":
                direction = FlowchartDirection.BT;
                return true;
            case "LR":
                direction = FlowchartDirection.LR;
                return true;
            case "RL":
                direction = FlowchartDirection.RL;
                return true;
            default:
                direction = FlowchartDirection.TD;
                return false;
        }
    }

    private static void ParseSubgraphHeader(string rest, ref int autoIndex, out string id, out string label)
    {
        if (string.IsNullOrWhiteSpace(rest))
        {
            id = $"_sg_{autoIndex++}";
            label = string.Empty;
            return;
        }

        // Pattern 1: subgraph id["Label"] or subgraph id [Label]
        int pos = 0;
        if (rest[0] != '"' && rest[0] != '\'')
        {
            int idEnd = ReadIdentifierLength(rest, 0);
            if (idEnd > 0)
            {
                string candidateId = rest[..idEnd];
                int afterId = SkipSpaces(rest, idEnd);
                if (afterId < rest.Length && rest[afterId] == '[' && rest[^1] == ']')
                {
                    id = candidateId;
                    label = DecodeLabel(rest[(afterId + 1)..^1]);
                    return;
                }
                if (afterId == rest.Length)
                {
                    id = candidateId;
                    label = candidateId;
                    return;
                }
            }
        }

        // Pattern 2: subgraph "Label" or subgraph Multi word label
        id = $"_sg_{autoIndex++}";
        label = DecodeLabel(rest[pos..]);
    }

    private static List<string> SplitStatements(string line)
    {
        var result = new List<string>();
        bool inQuotes = false;
        int bracketDepth = 0;
        int start = 0;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"' && (i == 0 || line[i - 1] != '\\'))
                inQuotes = !inQuotes;
            else if (!inQuotes)
            {
                if (c is '[' or '(' or '{') bracketDepth++;
                else if (c is ']' or ')' or '}' && bracketDepth > 0) bracketDepth--;
                else if (c == ';' && bracketDepth == 0)
                {
                    result.Add(line[start..i]);
                    start = i + 1;
                }
            }
        }
        if (start <= line.Length)
            result.Add(line[start..]);
        return result;
    }

    private static bool ParseFlowchartStatement(string stmt, FlowchartGraph graph, string? currentSubgraph, out string? error)
    {
        error = null;
        int pos = 0;
        if (!TryReadNodeGroup(stmt, ref pos, graph, currentSubgraph, out List<string> leftGroup))
        {
            error = $"Could not parse flowchart statement: '{stmt}'.";
            return false;
        }

        while (true)
        {
            pos = SkipSpaces(stmt, pos);
            if (pos >= stmt.Length)
                break;

            if (!TryReadEdgeOperator(stmt, ref pos, out FlowchartEdgeStyle style, out bool arrowStart, out bool arrowEnd, out string? label))
            {
                // Tolerate trailing class shorthand (:::className) on a node declaration
                if (stmt.AsSpan(pos).StartsWith(":::"))
                {
                    while (pos < stmt.Length && !char.IsWhiteSpace(stmt[pos]))
                        pos++;
                    continue;
                }
                error = $"Unexpected token at position {pos} in flowchart statement: '{stmt}'.";
                return false;
            }

            pos = SkipSpaces(stmt, pos);
            if (!TryReadNodeGroup(stmt, ref pos, graph, currentSubgraph, out List<string> rightGroup))
            {
                error = $"Expected target node after edge in statement: '{stmt}'.";
                return false;
            }

            foreach (string from in leftGroup)
            {
                foreach (string to in rightGroup)
                {
                    graph.Edges.Add(new FlowchartEdge
                    {
                        From = from,
                        To = to,
                        Label = label,
                        Style = style,
                        ArrowStart = arrowStart,
                        ArrowEnd = arrowEnd
                    });
                }
            }

            leftGroup = rightGroup;
        }

        return true;
    }

    private static bool TryReadNodeGroup(string s, ref int pos, FlowchartGraph graph, string? currentSubgraph, out List<string> ids)
    {
        ids = [];
        pos = SkipSpaces(s, pos);
        if (!TryReadNodeSpec(s, ref pos, graph, currentSubgraph, out string? first))
            return false;
        ids.Add(first!);

        while (true)
        {
            int save = pos;
            pos = SkipSpaces(s, pos);
            if (pos < s.Length && s[pos] == '&')
            {
                pos++;
                pos = SkipSpaces(s, pos);
                if (TryReadNodeSpec(s, ref pos, graph, currentSubgraph, out string? next))
                {
                    ids.Add(next!);
                    continue;
                }
            }
            pos = save;
            break;
        }
        return true;
    }

    private static bool TryReadNodeSpec(string s, ref int pos, FlowchartGraph graph, string? currentSubgraph, out string? nodeId)
    {
        nodeId = null;
        pos = SkipSpaces(s, pos);
        int idLen = ReadIdentifierLength(s, pos);
        if (idLen <= 0)
            return false;

        string id = s.Substring(pos, idLen);
        pos += idLen;

        // If this ID already matches a subgraph and has no node shape attached, keep referencing the subgraph ID
        // (ResolveSubgraphEdges maps edges targeting/originating at subgraphs).
        bool hasShape = TryReadNodeShape(s, ref pos, out FlowchartNodeShape shape, out string? label);

        // Skip optional :::className suffix
        if (pos + 2 < s.Length && s.AsSpan(pos).StartsWith(":::"))
        {
            pos += 3;
            while (pos < s.Length && (char.IsLetterOrDigit(s[pos]) || s[pos] is '_' or '-'))
                pos++;
        }

        if (!hasShape && graph.SubgraphById.ContainsKey(id) && !graph.NodeById.ContainsKey(id))
        {
            nodeId = id;
            return true;
        }

        FlowchartNode node = graph.GetOrAddNode(id, currentSubgraph);
        if (hasShape)
        {
            node.Shape = shape;
            node.Label = label ?? id;
            node.ExplicitLabel = true;
        }

        nodeId = id;
        return true;
    }

    private static int ReadIdentifierLength(string s, int start)
    {
        int i = start;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsLetterOrDigit(c) || c == '_' || c == '.')
            {
                i++;
                continue;
            }
            // Allow single hyphen inside an identifier (e.g., "api-gateway") when followed by an alphanumeric char
            // and NOT preceded by another hyphen, so "P1-->P2" and "A-.->B" stop before the edge operator.
            if (c == '-' && i > start && s[i - 1] != '-' && i + 1 < s.Length && char.IsLetterOrDigit(s[i + 1]))
            {
                i++;
                continue;
            }
            break;
        }
        return i - start;
    }

    private static bool TryReadNodeShape(string s, ref int pos, out FlowchartNodeShape shape, out string? label)
    {
        shape = FlowchartNodeShape.Rectangle;
        label = null;
        if (pos >= s.Length)
            return false;

        ReadOnlySpan<char> span = s.AsSpan(pos);
        // Check multi-char delimiters before single-char delimiters.
        (string Open, string Close, FlowchartNodeShape Shape)[] shapes =
        [
            ("(((", ")))", FlowchartNodeShape.DoubleCircle),
            ("((", "))", FlowchartNodeShape.Circle),
            ("([", "])", FlowchartNodeShape.Stadium),
            ("[[", "]]", FlowchartNodeShape.Subroutine),
            ("[(", ")]", FlowchartNodeShape.Cylinder),
            ("{{", "}}", FlowchartNodeShape.Hexagon),
            ("[/", "/]", FlowchartNodeShape.Parallelogram),
            ("[\\", "\\]", FlowchartNodeShape.Parallelogram),
            ("[", "]", FlowchartNodeShape.Rectangle),
            ("(", ")", FlowchartNodeShape.Rounded),
            ("{", "}", FlowchartNodeShape.Diamond),
            (">", "]", FlowchartNodeShape.Asymmetric)
        ];

        foreach (var (open, close, candidate) in shapes)
        {
            if (!span.StartsWith(open, StringComparison.Ordinal))
                continue;

            int contentStart = pos + open.Length;
            int closeIdx = FindClosingDelimiter(s, contentStart, open, close);
            if (closeIdx < 0)
                continue;

            shape = candidate;
            label = DecodeLabel(s[contentStart..closeIdx]);
            pos = closeIdx + close.Length;
            return true;
        }

        return false;
    }

    private static int FindClosingDelimiter(string s, int start, string open, string close)
    {
        bool inQuotes = false;
        int nesting = 0;
        char singleOpen = open.Length == 1 && open[0] != '>' ? open[0] : '\0';
        char singleClose = close.Length == 1 ? close[0] : '\0';

        for (int i = start; i <= s.Length - close.Length; i++)
        {
            char c = s[i];
            if (c == '"' && (i == start || s[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (inQuotes)
                continue;

            if (singleOpen != '\0' && c == singleOpen)
            {
                nesting++;
                continue;
            }

            if (s.AsSpan(i).StartsWith(close, StringComparison.Ordinal))
            {
                if (nesting == 0)
                    return i;
                if (singleClose != '\0')
                    nesting--;
            }
        }
        return -1;
    }

    private static bool TryReadEdgeOperator(
        string s,
        ref int pos,
        out FlowchartEdgeStyle style,
        out bool arrowStart,
        out bool arrowEnd,
        out string? label)
    {
        style = FlowchartEdgeStyle.Solid;
        arrowStart = false;
        arrowEnd = true;
        label = null;

        int start = pos;
        if (pos >= s.Length)
            return false;

        if (s[pos] == '<')
        {
            arrowStart = true;
            pos++;
        }

        // Case 1: Dotted edges: -.->, -..->, -.-, -. label .->, -. label .-
        if (pos + 1 < s.Length && s[pos] == '-' && s[pos + 1] == '.')
        {
            style = FlowchartEdgeStyle.Dotted;
            pos += 2;
            while (pos < s.Length && s[pos] == '.') pos++;

            // Direct -.-> or -.-
            if (pos < s.Length && s[pos] == '-')
            {
                while (pos < s.Length && s[pos] == '-') pos++;
                arrowEnd = ReadArrowEndMarker(s, ref pos);
                TryReadPipeLabel(s, ref pos, out label);
                return true;
            }

            // Inline label: -. text .-> or -. text .-
            int dotArrow = s.IndexOf(".->", pos, StringComparison.Ordinal);
            int dotLine = s.IndexOf(".-", pos, StringComparison.Ordinal);
            if (dotArrow >= 0 && (dotLine < 0 || dotArrow <= dotLine))
            {
                label = DecodeLabel(s[pos..dotArrow]);
                pos = dotArrow + 3;
                arrowEnd = true;
                return true;
            }
            if (dotLine >= 0)
            {
                label = DecodeLabel(s[pos..dotLine]);
                pos = dotLine + 2;
                arrowEnd = ReadArrowEndMarker(s, ref pos);
                return true;
            }

            pos = start;
            return false;
        }

        // Case 2: Thick edges: ==>, ===>, ===, == label ==>, == label ===
        if (pos + 1 < s.Length && s[pos] == '=' && s[pos + 1] == '=')
        {
            style = FlowchartEdgeStyle.Thick;
            int eqCount = 0;
            while (pos < s.Length && s[pos] == '=') { pos++; eqCount++; }

            if (pos < s.Length && s[pos] is '>' or 'o' or 'x')
            {
                arrowEnd = ReadArrowEndMarker(s, ref pos);
                TryReadPipeLabel(s, ref pos, out label);
                return true;
            }
            if (eqCount >= 3 && (pos >= s.Length || s[pos] is ' ' or '\t' or '|'))
            {
                arrowEnd = false;
                TryReadPipeLabel(s, ref pos, out label);
                return true;
            }

            // Inline label: == text ==> or == text ===
            int endArrow = s.IndexOf("==>", pos, StringComparison.Ordinal);
            int endLine = s.IndexOf("===", pos, StringComparison.Ordinal);
            if (endArrow >= 0 && (endLine < 0 || endArrow <= endLine))
            {
                label = DecodeLabel(s[pos..endArrow]);
                pos = endArrow + 3;
                arrowEnd = true;
                return true;
            }
            if (endLine >= 0)
            {
                label = DecodeLabel(s[pos..endLine]);
                pos = endLine + 3;
                arrowEnd = false;
                return true;
            }

            pos = start;
            return false;
        }

        // Case 3: Solid edges: -->, --->, ---, --o, --x, -- label -->, -- label ---
        if (pos + 1 < s.Length && s[pos] == '-' && s[pos + 1] == '-')
        {
            style = FlowchartEdgeStyle.Solid;
            int dashCount = 0;
            while (pos < s.Length && s[pos] == '-') { pos++; dashCount++; }

            if (pos < s.Length && s[pos] is '>' or 'o' or 'x')
            {
                arrowEnd = ReadArrowEndMarker(s, ref pos);
                TryReadPipeLabel(s, ref pos, out label);
                return true;
            }

            // Look ahead for inline label (-- text --> or -- text ---)
            if (dashCount == 2 && pos < s.Length && s[pos] == ' ')
            {
                int endArrow = s.IndexOf("-->", pos, StringComparison.Ordinal);
                int endLine = s.IndexOf("---", pos, StringComparison.Ordinal);
                if (endArrow >= 0 && (endLine < 0 || endArrow <= endLine))
                {
                    label = DecodeLabel(s[pos..endArrow]);
                    pos = endArrow + 3;
                    arrowEnd = true;
                    return true;
                }
                if (endLine >= 0)
                {
                    label = DecodeLabel(s[pos..endLine]);
                    pos = endLine + 3;
                    arrowEnd = false;
                    return true;
                }
            }

            if (dashCount >= 3)
            {
                arrowEnd = false;
                TryReadPipeLabel(s, ref pos, out label);
                return true;
            }
        }

        pos = start;
        return false;
    }

    private static bool ReadArrowEndMarker(string s, ref int pos)
    {
        if (pos < s.Length && s[pos] == '>')
        {
            pos++;
            return true;
        }
        if (pos < s.Length && s[pos] is 'o' or 'x')
        {
            pos++;
            return false;
        }
        return false;
    }

    private static void TryReadPipeLabel(string s, ref int pos, out string? label)
    {
        label = null;
        int save = pos;
        pos = SkipSpaces(s, pos);
        if (pos < s.Length && s[pos] == '|')
        {
            int close = s.IndexOf('|', pos + 1);
            if (close > pos)
            {
                label = DecodeLabel(s[(pos + 1)..close]);
                pos = close + 1;
                return;
            }
        }
        pos = save;
    }

    private static int SkipSpaces(string s, int pos)
    {
        while (pos < s.Length && s[pos] is ' ' or '\t')
            pos++;
        return pos;
    }

    private static void ResolveSubgraphEdges(FlowchartGraph graph)
    {
        string? FirstDescendant(string sgId)
        {
            if (!graph.SubgraphById.TryGetValue(sgId, out FlowchartSubgraph? sg))
                return null;
            if (sg.NodeIds.Count > 0)
                return sg.NodeIds[0];
            foreach (string child in sg.ChildSubgraphIds)
                if (FirstDescendant(child) is { } found)
                    return found;
            return null;
        }

        string? LastDescendant(string sgId)
        {
            if (!graph.SubgraphById.TryGetValue(sgId, out FlowchartSubgraph? sg))
                return null;
            if (sg.NodeIds.Count > 0)
                return sg.NodeIds[^1];
            for (int i = sg.ChildSubgraphIds.Count - 1; i >= 0; i--)
                if (LastDescendant(sg.ChildSubgraphIds[i]) is { } found)
                    return found;
            return null;
        }

        for (int i = graph.Edges.Count - 1; i >= 0; i--)
        {
            FlowchartEdge edge = graph.Edges[i];
            if (!graph.NodeById.ContainsKey(edge.From) && graph.SubgraphById.ContainsKey(edge.From))
            {
                if (LastDescendant(edge.From) is { } resolved) edge.From = resolved;
                else { graph.Edges.RemoveAt(i); continue; }
            }
            if (!graph.NodeById.ContainsKey(edge.To) && graph.SubgraphById.ContainsKey(edge.To))
            {
                if (FirstDescendant(edge.To) is { } resolved) edge.To = resolved;
                else { graph.Edges.RemoveAt(i); continue; }
            }
        }
    }

    /* Layered Sugiyama-style layout engine with subgraph clustering and zero-overlap guarantees */

    internal static FlowchartLayoutResult LayoutFlowchart(FlowchartGraph graph)
    {
        bool horizontal = graph.Direction is FlowchartDirection.LR or FlowchartDirection.RL;

        // 1. Detect cycle back-edges via 3-color DFS so rank assignment always terminates on cyclic graphs.
        MarkBackEdges(graph);

        // 2. Assign topological ranks (longest path from sources).
        int maxRank = AssignRanks(graph);

        // 3. Wrap node labels and compute exact node dimensions.
        float wrapTarget = horizontal
            ? (maxRank >= 4 ? 168.0f : 196.0f)
            : 224.0f;
        MeasureNodes(graph, wrapTarget);

        // 4. Order nodes within each rank to minimize crossings while clustering subgraphs together.
        List<List<FlowchartNode>> ranks = AssignLanes(graph, maxRank);

        // 5. Compute subgraph rank/lane spans so we insert clean visual padding at every subgraph boundary.
        var subgraphBoundsByRank = ComputeSubgraphSpans(graph);

        // 6. Assign canonical coordinates: rankAxis (flow direction) and laneAxis (cross direction).
        float[] rankStart = new float[maxRank + 1];
        float[] rankExtent = new float[maxRank + 1];
        for (int r = 0; r <= maxRank; r++)
        {
            float maxExt = 0.0f;
            foreach (FlowchartNode n in ranks[r])
                maxExt = MathF.Max(maxExt, horizontal ? n.Width : n.Height);
            rankExtent[r] = maxExt;
        }

        // Precompute widest edge label between consecutive ranks so labels always have clean room.
        var edgeLabelSpace = new Dictionary<int, float>();
        foreach (FlowchartEdge edge in graph.Edges)
        {
            if (edge.IsBackEdge || string.IsNullOrEmpty(edge.Label))
                continue;
            FlowchartNode u = graph.NodeById[edge.From];
            FlowchartNode v = graph.NodeById[edge.To];
            if (v.Rank == u.Rank + 1)
            {
                float needed = horizontal
                    ? MeasureTextWidth(edge.Label, FLOW_EDGE_FONT) + 26.0f
                    : FLOW_EDGE_FONT + 24.0f;
                edgeLabelSpace[u.Rank] = MathF.Max(edgeLabelSpace.GetValueOrDefault(u.Rank), needed);
            }
        }

        float cursor = 0.0f;
        for (int r = 0; r <= maxRank; r++)
        {
            rankStart[r] = cursor;
            if (r < maxRank)
            {
                float baseGap = horizontal ? 32.0f : 36.0f;
                if (edgeLabelSpace.TryGetValue(r, out float labelNeed))
                    baseGap = MathF.Max(baseGap, labelNeed);

                int closingCount = CountSubgraphBoundary(subgraphBoundsByRank, r, isEnd: true);
                int openingCount = CountSubgraphBoundary(subgraphBoundsByRank, r + 1, isEnd: false);
                float boundaryExtra = 0.0f;
                if (closingCount > 0)
                    boundaryExtra += closingCount * (horizontal ? FLOW_SUBGRAPH_PAD_X : FLOW_SUBGRAPH_PAD_BOTTOM);
                if (openingCount > 0)
                    boundaryExtra += openingCount * (horizontal ? FLOW_SUBGRAPH_PAD_X : FLOW_SUBGRAPH_HEADER_H);
                if (closingCount > 0 && openingCount > 0)
                    boundaryExtra += 14.0f;

                cursor += rankExtent[r] + baseGap + boundaryExtra;
            }
        }

        // Assign cross-axis (lane) coordinates per rank, adding separation whenever adjacent lanes cross subgraphs.
        float[] rankCrossTotal = new float[maxRank + 1];
        float maxCrossTotal = 0.0f;
        float laneGapBase = horizontal ? 22.0f : 26.0f;

        for (int r = 0; r <= maxRank; r++)
        {
            List<FlowchartNode> column = ranks[r];
            float cross = 0.0f;
            for (int i = 0; i < column.Count; i++)
            {
                FlowchartNode node = column[i];
                float nodeCross = horizontal ? node.Height : node.Width;
                if (i > 0)
                {
                    FlowchartNode prev = column[i - 1];
                    float gap = laneGapBase;
                    if (!string.Equals(prev.SubgraphId, node.SubgraphId, StringComparison.Ordinal))
                    {
                        float extra = 0.0f;
                        if (prev.SubgraphId is not null)
                            extra += horizontal ? FLOW_SUBGRAPH_PAD_BOTTOM : FLOW_SUBGRAPH_PAD_X;
                        if (node.SubgraphId is not null)
                            extra += horizontal ? FLOW_SUBGRAPH_HEADER_H : FLOW_SUBGRAPH_PAD_X;
                        gap += extra + 12.0f;
                    }
                    cross += gap;
                }

                float rankPos = rankStart[r] + (rankExtent[r] - (horizontal ? node.Width : node.Height)) * 0.5f;
                if (horizontal)
                {
                    node.X = rankPos;
                    node.Y = cross;
                }
                else
                {
                    node.X = cross;
                    node.Y = rankPos;
                }
                cross += nodeCross;
            }
            rankCrossTotal[r] = cross;
            maxCrossTotal = MathF.Max(maxCrossTotal, cross);
        }

        // Center narrower ranks along the cross axis so straight chains and fan-out/fan-in align symmetrically.
        for (int r = 0; r <= maxRank; r++)
        {
            float shift = (maxCrossTotal - rankCrossTotal[r]) * 0.5f;
            if (shift <= 0.01f)
                continue;
            foreach (FlowchartNode node in ranks[r])
            {
                if (horizontal) node.Y += shift;
                else node.X += shift;
            }
        }

        // 7. Compute subgraph bounding boxes bottom-up, ensuring subgraph titles never clip.
        ComputeSubgraphBoxes(graph, horizontal);

        // 8. Mirror coordinates for RL or BT directions.
        ComputeWorldBounds(graph, out float minX, out float minY, out float maxX, out float maxY);
        if (graph.Direction == FlowchartDirection.RL)
        {
            float spanX = maxX + minX;
            foreach (FlowchartNode n in graph.Nodes)
                n.X = spanX - n.X - n.Width;
            foreach (FlowchartSubgraph sg in graph.Subgraphs)
                sg.X = spanX - sg.X - sg.Width;
        }
        else if (graph.Direction == FlowchartDirection.BT)
        {
            float spanY = maxY + minY;
            foreach (FlowchartNode n in graph.Nodes)
                n.Y = spanY - n.Y - n.Height;
            foreach (FlowchartSubgraph sg in graph.Subgraphs)
                sg.Y = spanY - sg.Y - sg.Height;
        }

        // 9. Reserve extra room on the outer edge if back-edges or self-loops arc outside nodes.
        float extraTop = 0.0f;
        float extraRight = 0.0f;
        foreach (FlowchartEdge edge in graph.Edges)
        {
            if (edge.From == edge.To)
                extraRight = MathF.Max(extraRight, 28.0f);
            else if (edge.IsBackEdge)
                extraTop = MathF.Max(extraTop, 28.0f);
        }

        // 10. Normalize everything to start at (FLOW_CANVAS_MARGIN, FLOW_CANVAS_MARGIN + extraTop).
        ComputeWorldBounds(graph, out minX, out minY, out maxX, out maxY);
        float offsetX = FLOW_CANVAS_MARGIN - minX;
        float offsetY = FLOW_CANVAS_MARGIN + extraTop - minY;
        foreach (FlowchartNode n in graph.Nodes)
        {
            n.X += offsetX;
            n.Y += offsetY;
        }
        foreach (FlowchartSubgraph sg in graph.Subgraphs)
        {
            sg.X += offsetX;
            sg.Y += offsetY;
        }

        float totalWidth = MathF.Max(120.0f, (maxX - minX) + FLOW_CANVAS_MARGIN * 2.0f + extraRight);
        float totalHeight = MathF.Max(80.0f, (maxY - minY) + FLOW_CANVAS_MARGIN * 2.0f + extraTop);
        return new FlowchartLayoutResult(graph, totalWidth, totalHeight);
    }

    private static void MarkBackEdges(FlowchartGraph graph)
    {
        var adj = new Dictionary<string, List<FlowchartEdge>>(StringComparer.Ordinal);
        var inDegree = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (FlowchartNode n in graph.Nodes)
        {
            adj[n.Id] = [];
            inDegree[n.Id] = 0;
        }
        foreach (FlowchartEdge e in graph.Edges)
        {
            e.IsBackEdge = false;
            if (e.From == e.To)
            {
                e.IsBackEdge = true;
                continue;
            }
            if (adj.TryGetValue(e.From, out var list) && inDegree.ContainsKey(e.To))
            {
                list.Add(e);
                inDegree[e.To]++;
            }
        }

        // 0 = unvisited, 1 = on recursion stack, 2 = finished
        var state = new Dictionary<string, int>(StringComparer.Ordinal);

        void Dfs(string id)
        {
            state[id] = 1;
            foreach (FlowchartEdge e in adj[id])
            {
                int targetState = state.GetValueOrDefault(e.To);
                if (targetState == 1)
                    e.IsBackEdge = true;
                else if (targetState == 0)
                    Dfs(e.To);
            }
            state[id] = 2;
        }

        // Start from true sources first so topological flow direction matches author intent.
        foreach (FlowchartNode n in graph.Nodes)
            if (inDegree[n.Id] == 0 && state.GetValueOrDefault(n.Id) == 0)
                Dfs(n.Id);
        foreach (FlowchartNode n in graph.Nodes)
            if (state.GetValueOrDefault(n.Id) == 0)
                Dfs(n.Id);
    }

    private static int AssignRanks(FlowchartGraph graph)
    {
        var outgoing = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var incoming = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var inDeg = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (FlowchartNode n in graph.Nodes)
        {
            n.Rank = 0;
            outgoing[n.Id] = [];
            incoming[n.Id] = [];
            inDeg[n.Id] = 0;
        }

        foreach (FlowchartEdge e in graph.Edges)
        {
            if (e.IsBackEdge)
                continue;
            outgoing[e.From].Add(e.To);
            incoming[e.To].Add(e.From);
            inDeg[e.To]++;
        }

        var queue = new Queue<string>();
        foreach (FlowchartNode n in graph.Nodes)
            if (inDeg[n.Id] == 0)
                queue.Enqueue(n.Id);

        while (queue.Count > 0)
        {
            string uId = queue.Dequeue();
            int uRank = graph.NodeById[uId].Rank;
            foreach (string vId in outgoing[uId])
            {
                FlowchartNode v = graph.NodeById[vId];
                if (v.Rank < uRank + 1)
                    v.Rank = uRank + 1;
                if (--inDeg[vId] == 0)
                    queue.Enqueue(vId);
            }
        }

        // Pull pure source nodes closer to their earliest successor if they otherwise sit far away.
        foreach (FlowchartNode n in graph.Nodes)
        {
            if (incoming[n.Id].Count == 0 && outgoing[n.Id].Count > 0)
            {
                int minSucc = int.MaxValue;
                foreach (string vId in outgoing[n.Id])
                    minSucc = Math.Min(minSucc, graph.NodeById[vId].Rank);
                if (minSucc > 1 && minSucc < int.MaxValue)
                    n.Rank = minSucc - 1;
            }
        }

        int maxRank = 0;
        foreach (FlowchartNode n in graph.Nodes)
            maxRank = Math.Max(maxRank, n.Rank);
        return maxRank;
    }

    private static void MeasureNodes(FlowchartGraph graph, float maxTextWidth)
    {
        foreach (FlowchartNode node in graph.Nodes)
        {
            if (node.Shape == FlowchartNodeShape.StartDot)
            {
                node.Lines = [];
                node.Width = 18.0f;
                node.Height = 18.0f;
                continue;
            }
            if (node.Shape == FlowchartNodeShape.EndBullseye)
            {
                node.Lines = [];
                node.Width = 24.0f;
                node.Height = 24.0f;
                continue;
            }

            float target = node.Shape is FlowchartNodeShape.Diamond or FlowchartNodeShape.Circle or FlowchartNodeShape.DoubleCircle
                ? MathF.Min(maxTextWidth, 148.0f)
                : maxTextWidth;

            List<string> wrapped = WrapText(node.Label, FLOW_FONT_SIZE, target);
            node.Lines = wrapped;

            float textW = MathF.Max(28.0f, MaxLineWidth(wrapped, FLOW_FONT_SIZE));
            float textH = MathF.Max(FLOW_LINE_HEIGHT, wrapped.Count * FLOW_LINE_HEIGHT);

            switch (node.Shape)
            {
                case FlowchartNodeShape.Diamond:
                    node.Width = MathF.Max(84.0f, textW * 1.42f + 26.0f);
                    node.Height = MathF.Max(58.0f, textH * 1.48f + 22.0f);
                    break;
                case FlowchartNodeShape.Circle:
                case FlowchartNodeShape.DoubleCircle:
                    float d = MathF.Max(48.0f, MathF.Sqrt(textW * textW + textH * textH) + 20.0f);
                    node.Width = d;
                    node.Height = d;
                    break;
                case FlowchartNodeShape.Hexagon:
                    node.Width = MathF.Max(84.0f, textW + FLOW_NODE_PAD_X * 2.0f + 24.0f);
                    node.Height = MathF.Max(38.0f, textH + FLOW_NODE_PAD_Y * 2.0f);
                    break;
                case FlowchartNodeShape.Subroutine:
                    node.Width = MathF.Max(84.0f, textW + FLOW_NODE_PAD_X * 2.0f + 16.0f);
                    node.Height = MathF.Max(38.0f, textH + FLOW_NODE_PAD_Y * 2.0f);
                    break;
                case FlowchartNodeShape.Cylinder:
                    node.Width = MathF.Max(84.0f, textW + FLOW_NODE_PAD_X * 2.0f);
                    node.Height = MathF.Max(48.0f, textH + FLOW_NODE_PAD_Y * 2.0f + 14.0f);
                    break;
                case FlowchartNodeShape.Parallelogram:
                case FlowchartNodeShape.Asymmetric:
                    node.Width = MathF.Max(84.0f, textW + FLOW_NODE_PAD_X * 2.0f + 20.0f);
                    node.Height = MathF.Max(38.0f, textH + FLOW_NODE_PAD_Y * 2.0f);
                    break;
                case FlowchartNodeShape.Stadium:
                    node.Width = MathF.Max(78.0f, textW + FLOW_NODE_PAD_X * 2.0f + 14.0f);
                    node.Height = MathF.Max(36.0f, textH + FLOW_NODE_PAD_Y * 2.0f);
                    break;
                default:
                    node.Width = MathF.Max(74.0f, textW + FLOW_NODE_PAD_X * 2.0f);
                    node.Height = MathF.Max(36.0f, textH + FLOW_NODE_PAD_Y * 2.0f);
                    break;
            }
        }
    }

    private static List<List<FlowchartNode>> AssignLanes(FlowchartGraph graph, int maxRank)
    {
        var ranks = new List<List<FlowchartNode>>(maxRank + 1);
        for (int r = 0; r <= maxRank; r++)
            ranks.Add([]);

        foreach (FlowchartNode n in graph.Nodes)
            ranks[n.Rank].Add(n);

        int SubgraphOrder(FlowchartNode n) =>
            n.SubgraphId is { } sgId && graph.SubgraphById.TryGetValue(sgId, out FlowchartSubgraph? sg) ? sg.Order : int.MaxValue;

        for (int r = 0; r <= maxRank; r++)
        {
            ranks[r].Sort((a, b) =>
            {
                int sgCmp = SubgraphOrder(a).CompareTo(SubgraphOrder(b));
                return sgCmp != 0 ? sgCmp : a.Order.CompareTo(b.Order);
            });
            for (int i = 0; i < ranks[r].Count; i++)
                ranks[r][i].Lane = i;
        }

        // Barycenter sweeps to reduce edge crossings across ranks.
        var preds = new Dictionary<string, List<FlowchartNode>>(StringComparer.Ordinal);
        var succs = new Dictionary<string, List<FlowchartNode>>(StringComparer.Ordinal);
        foreach (FlowchartNode n in graph.Nodes)
        {
            preds[n.Id] = [];
            succs[n.Id] = [];
        }
        foreach (FlowchartEdge e in graph.Edges)
        {
            if (e.IsBackEdge) continue;
            preds[e.To].Add(graph.NodeById[e.From]);
            succs[e.From].Add(graph.NodeById[e.To]);
        }

        for (int pass = 0; pass < 3; pass++)
        {
            for (int r = 1; r <= maxRank; r++)
                SortByBarycenter(ranks[r], preds, SubgraphOrder);
            for (int r = maxRank - 1; r >= 0; r--)
                SortByBarycenter(ranks[r], succs, SubgraphOrder);
        }

        return ranks;
    }

    private static void SortByBarycenter(List<FlowchartNode> layer, Dictionary<string, List<FlowchartNode>> neighbors, Func<FlowchartNode, int> sgOrder)
    {
        if (layer.Count <= 1)
            return;

        var scores = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (FlowchartNode n in layer)
        {
            List<FlowchartNode> list = neighbors[n.Id];
            if (list.Count == 0)
            {
                scores[n.Id] = n.Lane;
            }
            else
            {
                float sum = 0.0f;
                foreach (FlowchartNode nb in list)
                    sum += nb.Lane;
                scores[n.Id] = sum / list.Count;
            }
        }

        layer.Sort((a, b) =>
        {
            int cmp = scores[a.Id].CompareTo(scores[b.Id]);
            if (cmp != 0) return cmp;
            int sgCmp = sgOrder(a).CompareTo(sgOrder(b));
            return sgCmp != 0 ? sgCmp : a.Order.CompareTo(b.Order);
        });

        for (int i = 0; i < layer.Count; i++)
            layer[i].Lane = i;
    }

    private static Dictionary<string, (int MinRank, int MaxRank)> ComputeSubgraphSpans(FlowchartGraph graph)
    {
        var spans = new Dictionary<string, (int MinRank, int MaxRank)>(StringComparer.Ordinal);

        (int Min, int Max)? SpanOf(string sgId)
        {
            if (spans.TryGetValue(sgId, out var cached))
                return cached;
            if (!graph.SubgraphById.TryGetValue(sgId, out FlowchartSubgraph? sg))
                return null;

            int minR = int.MaxValue, maxR = int.MinValue;
            foreach (string nId in sg.NodeIds)
            {
                int r = graph.NodeById[nId].Rank;
                minR = Math.Min(minR, r);
                maxR = Math.Max(maxR, r);
            }
            foreach (string childId in sg.ChildSubgraphIds)
            {
                if (SpanOf(childId) is { } childSpan)
                {
                    minR = Math.Min(minR, childSpan.Min);
                    maxR = Math.Max(maxR, childSpan.Max);
                }
            }

            if (minR > maxR)
                return null;
            spans[sgId] = (minR, maxR);
            return (minR, maxR);
        }

        foreach (FlowchartSubgraph sg in graph.Subgraphs)
            SpanOf(sg.Id);

        return spans;
    }

    private static int CountSubgraphBoundary(Dictionary<string, (int MinRank, int MaxRank)> spans, int rank, bool isEnd)
    {
        int count = 0;
        foreach (var (_, (minR, maxR)) in spans)
        {
            if (isEnd ? maxR == rank : minR == rank)
                count++;
        }
        return count;
    }

    private static void ComputeSubgraphBoxes(FlowchartGraph graph, bool horizontal)
    {
        // Compute depth so children are always measured before parents.
        int DepthOf(FlowchartSubgraph sg)
        {
            int d = 0;
            string? p = sg.ParentId;
            while (p is not null && graph.SubgraphById.TryGetValue(p, out FlowchartSubgraph? parent) && d < 32)
            {
                d++;
                p = parent.ParentId;
            }
            return d;
        }

        var ordered = graph.Subgraphs.OrderByDescending(DepthOf).ToList();
        foreach (FlowchartSubgraph sg in ordered)
        {
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;

            foreach (string nId in sg.NodeIds)
            {
                FlowchartNode n = graph.NodeById[nId];
                minX = MathF.Min(minX, n.X);
                minY = MathF.Min(minY, n.Y);
                maxX = MathF.Max(maxX, n.Right);
                maxY = MathF.Max(maxY, n.Bottom);
            }
            foreach (string childId in sg.ChildSubgraphIds)
            {
                FlowchartSubgraph child = graph.SubgraphById[childId];
                if (child.Width <= 0 || child.Height <= 0) continue;
                minX = MathF.Min(minX, child.X);
                minY = MathF.Min(minY, child.Y);
                maxX = MathF.Max(maxX, child.Right);
                maxY = MathF.Max(maxY, child.Bottom);
            }

            if (!float.IsFinite(minX))
            {
                sg.Width = 0;
                sg.Height = 0;
                continue;
            }

            float headerH = string.IsNullOrEmpty(sg.Label) ? FLOW_SUBGRAPH_PAD_BOTTOM : FLOW_SUBGRAPH_HEADER_H;
            sg.X = minX - FLOW_SUBGRAPH_PAD_X;
            sg.Y = minY - headerH;
            sg.Width = (maxX - minX) + FLOW_SUBGRAPH_PAD_X * 2.0f;
            sg.Height = (maxY - minY) + headerH + FLOW_SUBGRAPH_PAD_BOTTOM;

            // Ensure subgraph title fits cleanly inside its header without clipping.
            if (!string.IsNullOrEmpty(sg.Label))
            {
                float titleNeed = MeasureTextWidth(sg.Label, FLOW_SUBGRAPH_FONT, bold: true) + 24.0f;
                if (sg.Width < titleNeed)
                {
                    float grow = titleNeed - sg.Width;
                    sg.X -= grow * 0.5f;
                    sg.Width = titleNeed;
                }
            }
        }

        // Ensure sibling top-level subgraphs never overlap even if a subgraph expanded to fit a wide title.
        var topLevelSiblings = graph.Subgraphs.Where(sg => sg.ParentId is null && sg.Width > 0 && sg.Height > 0).ToList();
        if (topLevelSiblings.Count > 1)
        {
            const float minSiblingGap = 16.0f;
            void ShiftSubgraph(FlowchartSubgraph target, float dx, float dy)
            {
                target.X += dx;
                target.Y += dy;
                foreach (string nId in target.NodeIds)
                {
                    FlowchartNode n = graph.NodeById[nId];
                    n.X += dx;
                    n.Y += dy;
                }
                foreach (string childId in target.ChildSubgraphIds)
                    ShiftSubgraph(graph.SubgraphById[childId], dx, dy);
            }

            if (horizontal)
            {
                topLevelSiblings.Sort((a, b) => a.X.CompareTo(b.X));
                for (int i = 1; i < topLevelSiblings.Count; i++)
                {
                    FlowchartSubgraph prev = topLevelSiblings[i - 1];
                    FlowchartSubgraph curr = topLevelSiblings[i];
                    bool yOverlaps = curr.Y < prev.Bottom && prev.Y < curr.Bottom;
                    if (yOverlaps && curr.X < prev.Right + minSiblingGap)
                    {
                        float shift = (prev.Right + minSiblingGap) - curr.X;
                        for (int k = i; k < topLevelSiblings.Count; k++)
                            ShiftSubgraph(topLevelSiblings[k], shift, 0.0f);
                    }
                }
            }
            else
            {
                topLevelSiblings.Sort((a, b) => a.Y.CompareTo(b.Y));
                for (int i = 1; i < topLevelSiblings.Count; i++)
                {
                    FlowchartSubgraph prev = topLevelSiblings[i - 1];
                    FlowchartSubgraph curr = topLevelSiblings[i];
                    bool xOverlaps = curr.X < prev.Right && prev.X < curr.Right;
                    if (xOverlaps && curr.Y < prev.Bottom + minSiblingGap)
                    {
                        float shift = (prev.Bottom + minSiblingGap) - curr.Y;
                        for (int k = i; k < topLevelSiblings.Count; k++)
                            ShiftSubgraph(topLevelSiblings[k], 0.0f, shift);
                    }
                }
            }
        }

        // Ensure no non-member node collides with a subgraph container (e.g. a sibling branch placed beside a composite state).
        bool IsInSubgraph(FlowchartNode node, string targetSgId)
        {
            string? cur = node.SubgraphId;
            int guard = 0;
            while (cur is not null && guard++ < 32)
            {
                if (string.Equals(cur, targetSgId, StringComparison.Ordinal))
                    return true;
                cur = graph.SubgraphById.TryGetValue(cur, out FlowchartSubgraph? parent) ? parent.ParentId : null;
            }
            return false;
        }

        foreach (FlowchartSubgraph sg in graph.Subgraphs)
        {
            if (sg.Width <= 0 || sg.Height <= 0) continue;
            foreach (FlowchartNode n in graph.Nodes)
            {
                if (IsInSubgraph(n, sg.Id)) continue;
                const float clear = 16.0f;
                bool overlaps = n.X < sg.Right + clear && sg.X < n.Right + clear
                    && n.Y < sg.Bottom + clear && sg.Y < n.Bottom + clear;
                if (!overlaps) continue;

                if (horizontal)
                    n.Y = sg.Bottom + clear;
                else
                    n.X = sg.Right + clear;
            }
        }

        // Align sibling top-level subgraphs in LR/RL mode to share uniform vertical bounds when their bands overlap,
        // giving multi-pillar architecture diagrams crisp horizontal visual alignment.
        if (horizontal && topLevelSiblings.Count > 1)
        {
            var topLevel = topLevelSiblings;
            if (topLevel.Count > 1)
            {
                bool allSameBand = true;
                float bandTop = topLevel[0].Y;
                float bandBottom = topLevel[0].Bottom;
                for (int i = 1; i < topLevel.Count; i++)
                {
                    if (topLevel[i].Bottom < bandTop || topLevel[i].Y > bandBottom)
                    {
                        allSameBand = false;
                        break;
                    }
                    bandTop = MathF.Min(bandTop, topLevel[i].Y);
                    bandBottom = MathF.Max(bandBottom, topLevel[i].Bottom);
                }

                if (allSameBand)
                {
                    float unifiedHeight = bandBottom - bandTop;
                    foreach (FlowchartSubgraph sg in topLevel)
                    {
                        sg.Y = bandTop;
                        sg.Height = unifiedHeight;
                    }
                }
            }
        }
    }

    private static void ComputeWorldBounds(FlowchartGraph graph, out float minX, out float minY, out float maxX, out float maxY)
    {
        minX = float.PositiveInfinity;
        minY = float.PositiveInfinity;
        maxX = float.NegativeInfinity;
        maxY = float.NegativeInfinity;

        foreach (FlowchartNode n in graph.Nodes)
        {
            minX = MathF.Min(minX, n.X);
            minY = MathF.Min(minY, n.Y);
            maxX = MathF.Max(maxX, n.Right);
            maxY = MathF.Max(maxY, n.Bottom);
        }
        foreach (FlowchartSubgraph sg in graph.Subgraphs)
        {
            if (sg.Width <= 0 || sg.Height <= 0) continue;
            minX = MathF.Min(minX, sg.X);
            minY = MathF.Min(minY, sg.Y);
            maxX = MathF.Max(maxX, sg.Right);
            maxY = MathF.Max(maxY, sg.Bottom);
        }

        if (!float.IsFinite(minX))
        {
            minX = minY = 0;
            maxX = 120;
            maxY = 80;
        }
    }

    /* SVG Renderer */

    internal static string RenderFlowchartSvg(FlowchartLayoutResult layout, MermaidTheme theme)
    {
        FlowchartGraph graph = layout.Graph;
        var sb = new StringBuilder(4096);
        AppendSvgHeader(sb, layout.Width, layout.Height, theme);

        // 1. Subgraph containers (outermost first so nested subgraphs sit cleanly on top).
        for (int i = 0; i < graph.Subgraphs.Count; i++)
        {
            FlowchartSubgraph sg = graph.Subgraphs[i];
            if (sg.Width <= 0 || sg.Height <= 0)
                continue;

            MermaidAccent accent = theme.SubgraphAccentAt(sg.Order);
            sb.Append("<rect x=\"").Append(Fmt(sg.X))
              .Append("\" y=\"").Append(Fmt(sg.Y))
              .Append("\" width=\"").Append(Fmt(sg.Width))
              .Append("\" height=\"").Append(Fmt(sg.Height))
              .Append("\" rx=\"8\" ry=\"8\" fill=\"").Append(accent.SubgraphFill)
              .Append("\" stroke=\"").Append(accent.SubgraphBorder)
              .Append("\" stroke-width=\"1.25\"/>\n");

            if (!string.IsNullOrEmpty(sg.Label))
            {
                AppendLeftText(sb, sg.Label, sg.X + 12.0f, sg.Y + 19.0f, FLOW_SUBGRAPH_FONT, accent.SubgraphHeader, theme.FontFamily, bold: true);
            }
        }

        // 2. Edges + arrowheads + edge labels (drawn under nodes so node cards sit cleanly over endpoints,
        //    with edge labels drawn after edge strokes).
        var edgeLabels = new List<(string Text, Vector2 Pos)>();
        foreach (FlowchartEdge edge in graph.Edges)
        {
            if (!graph.NodeById.TryGetValue(edge.From, out FlowchartNode? from)
                || !graph.NodeById.TryGetValue(edge.To, out FlowchartNode? to))
                continue;

            RenderFlowchartEdge(sb, graph, from, to, edge, theme, edgeLabels);
        }

        // 3. Nodes + node labels.
        foreach (FlowchartNode node in graph.Nodes)
            RenderFlowchartNode(sb, graph, node, theme);

        // 4. Edge label badges on top so they are never obscured.
        foreach (var (text, pos) in edgeLabels)
            RenderEdgeLabelBadge(sb, text, pos, theme);

        sb.Append("</svg>");
        return sb.ToString();
    }

    private static void RenderFlowchartEdge(
        StringBuilder sb,
        FlowchartGraph graph,
        FlowchartNode from,
        FlowchartNode to,
        FlowchartEdge edge,
        MermaidTheme theme,
        List<(string Text, Vector2 Pos)> edgeLabels)
    {
        float strokeWidth = edge.Style == FlowchartEdgeStyle.Thick ? 2.5f : 1.6f;
        string? dash = edge.Style == FlowchartEdgeStyle.Dotted ? "5,4" : null;
        string stroke = theme.EdgeStroke;

        // Self-loop
        if (ReferenceEquals(from, to))
        {
            float sx = from.Right;
            float sy = from.CenterY - from.Height * 0.2f;
            float ex = from.Right;
            float ey = from.CenterY + from.Height * 0.2f;
            float loopW = 28.0f;
            Vector2 p0 = new(sx, sy);
            Vector2 c1 = new(sx + loopW, sy - 16.0f);
            Vector2 c2 = new(ex + loopW, ey + 16.0f);
            Vector2 p3 = new(ex, ey);

            AppendBezierPath(sb, p0, c1, c2, p3, stroke, strokeWidth, dash);
            if (edge.ArrowEnd)
                AppendArrowHead(sb, p3, p3 - c2, 8.0f, 4.2f, stroke);
            if (!string.IsNullOrEmpty(edge.Label))
                edgeLabels.Add((edge.Label, EvalBezier(p0, c1, c2, p3, 0.5f) + new Vector2(10.0f, 0.0f)));
            return;
        }

        bool horizontal = graph.Direction is FlowchartDirection.LR or FlowchartDirection.RL;
        bool reversedAxis = graph.Direction is FlowchartDirection.RL or FlowchartDirection.BT;

        // Back-edge or cycle edge: arc cleanly outside the flow axis (clearing any owning subgraph header).
        if (edge.IsBackEdge)
        {
            Vector2 p0, p3, c1, c2;
            if (horizontal)
            {
                p0 = new Vector2(from.CenterX, from.Y);
                p3 = new Vector2(to.CenterX, to.Y);
                float ceiling = MathF.Min(from.Y, to.Y);
                if (from.SubgraphId is { } fSg && graph.SubgraphById.TryGetValue(fSg, out FlowchartSubgraph? fBox))
                    ceiling = MathF.Min(ceiling, fBox.Y);
                if (to.SubgraphId is { } tSg && graph.SubgraphById.TryGetValue(tSg, out FlowchartSubgraph? tBox))
                    ceiling = MathF.Min(ceiling, tBox.Y);
                float archY = ceiling - 30.0f;
                c1 = new Vector2(p0.X, archY);
                c2 = new Vector2(p3.X, archY);
            }
            else
            {
                p0 = new Vector2(from.Right, from.CenterY);
                p3 = new Vector2(to.Right, to.CenterY);
                float wall = MathF.Max(from.Right, to.Right);
                if (from.SubgraphId is { } fSg && graph.SubgraphById.TryGetValue(fSg, out FlowchartSubgraph? fBox))
                    wall = MathF.Max(wall, fBox.Right);
                if (to.SubgraphId is { } tSg && graph.SubgraphById.TryGetValue(tSg, out FlowchartSubgraph? tBox))
                    wall = MathF.Max(wall, tBox.Right);
                float archX = wall + 34.0f;
                c1 = new Vector2(archX, p0.Y);
                c2 = new Vector2(archX, p3.Y);
            }

            AppendBezierPath(sb, p0, c1, c2, p3, stroke, strokeWidth, dash);
            if (edge.ArrowEnd)
                AppendArrowHead(sb, p3, p3 - c2, 8.0f, 4.2f, stroke);
            if (edge.ArrowStart)
                AppendArrowHead(sb, p0, p0 - c1, 8.0f, 4.2f, stroke);
            if (!string.IsNullOrEmpty(edge.Label))
                edgeLabels.Add((edge.Label, EvalBezier(p0, c1, c2, p3, 0.5f)));
            return;
        }

        Vector2 start, end;
        if (horizontal)
        {
            bool goingRight = !reversedAxis ? from.CenterX <= to.CenterX : from.CenterX < to.CenterX;
            start = new Vector2(goingRight ? from.Right : from.X, from.CenterY);
            end = new Vector2(goingRight ? to.X : to.Right, to.CenterY);
        }
        else
        {
            bool goingDown = !reversedAxis ? from.CenterY <= to.CenterY : from.CenterY < to.CenterY;
            start = new Vector2(from.CenterX, goingDown ? from.Bottom : from.Y);
            end = new Vector2(to.CenterX, goingDown ? to.Y : to.Bottom);
        }

        int rankSpan = Math.Abs(to.Rank - from.Rank);
        bool straight = rankSpan <= 1 && (horizontal ? MathF.Abs(start.Y - end.Y) < 1.0f : MathF.Abs(start.X - end.X) < 1.0f);

        if (straight)
        {
            Vector2 dir = end - start;
            float len = dir.Length();
            Vector2 lineEnd = edge.ArrowEnd && len > 8.0f ? end - Vector2.Normalize(dir) * 5.0f : end;
            Vector2 lineStart = edge.ArrowStart && len > 8.0f ? start + Vector2.Normalize(dir) * 5.0f : start;

            sb.Append("<line x1=\"").Append(Fmt(lineStart.X))
              .Append("\" y1=\"").Append(Fmt(lineStart.Y))
              .Append("\" x2=\"").Append(Fmt(lineEnd.X))
              .Append("\" y2=\"").Append(Fmt(lineEnd.Y))
              .Append("\" stroke=\"").Append(stroke)
              .Append("\" stroke-width=\"").Append(Fmt(strokeWidth)).Append('"');
            if (dash is not null)
                sb.Append(" stroke-dasharray=\"").Append(dash).Append('"');
            sb.Append("/>\n");

            if (edge.ArrowEnd)
                AppendArrowHead(sb, end, dir, 8.0f, 4.2f, stroke);
            if (edge.ArrowStart)
                AppendArrowHead(sb, start, -dir, 8.0f, 4.2f, stroke);
            if (!string.IsNullOrEmpty(edge.Label))
                edgeLabels.Add((edge.Label, (start + end) * 0.5f));
            return;
        }

        // Smooth cubic Bézier (with gentle arc offset when skipping intermediate ranks along the same centerline).
        Vector2 ctrl1, ctrl2;
        if (horizontal)
        {
            float dx = (end.X - start.X) * 0.48f;
            float arcY = rankSpan > 1 && MathF.Abs(start.Y - end.Y) < 20.0f ? -MathF.Max(from.Height, to.Height) * 0.65f : 0.0f;
            ctrl1 = new Vector2(start.X + dx, start.Y + arcY);
            ctrl2 = new Vector2(end.X - dx, end.Y + arcY);
        }
        else
        {
            float dy = (end.Y - start.Y) * 0.48f;
            float arcX = rankSpan > 1 && MathF.Abs(start.X - end.X) < 20.0f ? MathF.Max(from.Width, to.Width) * 0.65f : 0.0f;
            ctrl1 = new Vector2(start.X + arcX, start.Y + dy);
            ctrl2 = new Vector2(end.X + arcX, end.Y - dy);
        }

        AppendBezierPath(sb, start, ctrl1, ctrl2, end, stroke, strokeWidth, dash);
        if (edge.ArrowEnd)
            AppendArrowHead(sb, end, end - ctrl2, 8.0f, 4.2f, stroke);
        if (edge.ArrowStart)
            AppendArrowHead(sb, start, start - ctrl1, 8.0f, 4.2f, stroke);
        if (!string.IsNullOrEmpty(edge.Label))
            edgeLabels.Add((edge.Label, EvalBezier(start, ctrl1, ctrl2, end, 0.5f)));
    }

    private static void AppendBezierPath(StringBuilder sb, Vector2 p0, Vector2 c1, Vector2 c2, Vector2 p3, string stroke, float strokeWidth, string? dash)
    {
        sb.Append("<path d=\"M ").Append(Fmt(p0.X)).Append(' ').Append(Fmt(p0.Y))
          .Append(" C ").Append(Fmt(c1.X)).Append(' ').Append(Fmt(c1.Y))
          .Append(", ").Append(Fmt(c2.X)).Append(' ').Append(Fmt(c2.Y))
          .Append(", ").Append(Fmt(p3.X)).Append(' ').Append(Fmt(p3.Y))
          .Append("\" fill=\"none\" stroke=\"").Append(stroke)
          .Append("\" stroke-width=\"").Append(Fmt(strokeWidth)).Append('"');
        if (dash is not null)
            sb.Append(" stroke-dasharray=\"").Append(dash).Append('"');
        sb.Append("/>\n");
    }

    private static Vector2 EvalBezier(Vector2 p0, Vector2 c1, Vector2 c2, Vector2 p3, float t)
    {
        float u = 1.0f - t;
        return u * u * u * p0 + 3.0f * u * u * t * c1 + 3.0f * u * t * t * c2 + t * t * t * p3;
    }

    private static void RenderFlowchartNode(StringBuilder sb, FlowchartGraph graph, FlowchartNode node, MermaidTheme theme)
    {
        string fill = theme.NodeFill;
        string border = theme.NodeBorder;
        if (node.SubgraphId is { } sgId && graph.SubgraphById.TryGetValue(sgId, out FlowchartSubgraph? sg))
            border = theme.SubgraphAccentAt(sg.Order).SubgraphBorder;

        float x = node.X, y = node.Y, w = node.Width, h = node.Height;
        float cx = node.CenterX, cy = node.CenterY;

        switch (node.Shape)
        {
            case FlowchartNodeShape.StartDot:
                sb.Append("<circle cx=\"").Append(Fmt(cx)).Append("\" cy=\"").Append(Fmt(cy))
                  .Append("\" r=\"").Append(Fmt(w * 0.45f))
                  .Append("\" fill=\"").Append(theme.Accent).Append("\"/>\n");
                return;

            case FlowchartNodeShape.EndBullseye:
                sb.Append("<circle cx=\"").Append(Fmt(cx)).Append("\" cy=\"").Append(Fmt(cy))
                  .Append("\" r=\"").Append(Fmt(w * 0.46f))
                  .Append("\" fill=\"").Append(theme.CanvasFill)
                  .Append("\" stroke=\"").Append(theme.Accent).Append("\" stroke-width=\"1.8\"/>\n");
                sb.Append("<circle cx=\"").Append(Fmt(cx)).Append("\" cy=\"").Append(Fmt(cy))
                  .Append("\" r=\"").Append(Fmt(w * 0.25f))
                  .Append("\" fill=\"").Append(theme.Accent).Append("\"/>\n");
                return;

            case FlowchartNodeShape.Rounded:
                sb.Append("<rect x=\"").Append(Fmt(x)).Append("\" y=\"").Append(Fmt(y))
                  .Append("\" width=\"").Append(Fmt(w)).Append("\" height=\"").Append(Fmt(h))
                  .Append("\" rx=\"10\" ry=\"10\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                break;

            case FlowchartNodeShape.Stadium:
                float pillR = h * 0.5f;
                sb.Append("<rect x=\"").Append(Fmt(x)).Append("\" y=\"").Append(Fmt(y))
                  .Append("\" width=\"").Append(Fmt(w)).Append("\" height=\"").Append(Fmt(h))
                  .Append("\" rx=\"").Append(Fmt(pillR)).Append("\" ry=\"").Append(Fmt(pillR))
                  .Append("\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                break;

            case FlowchartNodeShape.Diamond:
                sb.Append("<polygon points=\"")
                  .Append(Fmt(cx)).Append(',').Append(Fmt(y)).Append(' ')
                  .Append(Fmt(x + w)).Append(',').Append(Fmt(cy)).Append(' ')
                  .Append(Fmt(cx)).Append(',').Append(Fmt(y + h)).Append(' ')
                  .Append(Fmt(x)).Append(',').Append(Fmt(cy))
                  .Append("\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                break;

            case FlowchartNodeShape.Circle:
                sb.Append("<circle cx=\"").Append(Fmt(cx)).Append("\" cy=\"").Append(Fmt(cy))
                  .Append("\" r=\"").Append(Fmt(w * 0.5f))
                  .Append("\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                break;

            case FlowchartNodeShape.DoubleCircle:
                sb.Append("<circle cx=\"").Append(Fmt(cx)).Append("\" cy=\"").Append(Fmt(cy))
                  .Append("\" r=\"").Append(Fmt(w * 0.5f))
                  .Append("\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                sb.Append("<circle cx=\"").Append(Fmt(cx)).Append("\" cy=\"").Append(Fmt(cy))
                  .Append("\" r=\"").Append(Fmt(MathF.Max(4.0f, w * 0.5f - 4.0f)))
                  .Append("\" fill=\"none\" stroke=\"").Append(border).Append("\" stroke-width=\"1.1\"/>\n");
                break;

            case FlowchartNodeShape.Hexagon:
                float inset = 12.0f;
                sb.Append("<polygon points=\"")
                  .Append(Fmt(x + inset)).Append(',').Append(Fmt(y)).Append(' ')
                  .Append(Fmt(x + w - inset)).Append(',').Append(Fmt(y)).Append(' ')
                  .Append(Fmt(x + w)).Append(',').Append(Fmt(cy)).Append(' ')
                  .Append(Fmt(x + w - inset)).Append(',').Append(Fmt(y + h)).Append(' ')
                  .Append(Fmt(x + inset)).Append(',').Append(Fmt(y + h)).Append(' ')
                  .Append(Fmt(x)).Append(',').Append(Fmt(cy))
                  .Append("\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                break;

            case FlowchartNodeShape.Subroutine:
                sb.Append("<rect x=\"").Append(Fmt(x)).Append("\" y=\"").Append(Fmt(y))
                  .Append("\" width=\"").Append(Fmt(w)).Append("\" height=\"").Append(Fmt(h))
                  .Append("\" rx=\"4\" ry=\"4\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                sb.Append("<line x1=\"").Append(Fmt(x + 8.0f)).Append("\" y1=\"").Append(Fmt(y))
                  .Append("\" x2=\"").Append(Fmt(x + 8.0f)).Append("\" y2=\"").Append(Fmt(y + h))
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                sb.Append("<line x1=\"").Append(Fmt(x + w - 8.0f)).Append("\" y1=\"").Append(Fmt(y))
                  .Append("\" x2=\"").Append(Fmt(x + w - 8.0f)).Append("\" y2=\"").Append(Fmt(y + h))
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                break;

            case FlowchartNodeShape.Cylinder:
                float ry = 7.0f;
                float rx = w * 0.5f;
                sb.Append("<path d=\"M ").Append(Fmt(x)).Append(' ').Append(Fmt(y + ry))
                  .Append(" A ").Append(Fmt(rx)).Append(' ').Append(Fmt(ry)).Append(" 0 0 1 ").Append(Fmt(x + w)).Append(' ').Append(Fmt(y + ry))
                  .Append(" L ").Append(Fmt(x + w)).Append(' ').Append(Fmt(y + h - ry))
                  .Append(" A ").Append(Fmt(rx)).Append(' ').Append(Fmt(ry)).Append(" 0 0 1 ").Append(Fmt(x)).Append(' ').Append(Fmt(y + h - ry))
                  .Append(" Z\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                sb.Append("<ellipse cx=\"").Append(Fmt(cx)).Append("\" cy=\"").Append(Fmt(y + ry))
                  .Append("\" rx=\"").Append(Fmt(rx)).Append("\" ry=\"").Append(Fmt(ry))
                  .Append("\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                break;

            case FlowchartNodeShape.Parallelogram:
                float skew = 10.0f;
                sb.Append("<polygon points=\"")
                  .Append(Fmt(x + skew)).Append(',').Append(Fmt(y)).Append(' ')
                  .Append(Fmt(x + w)).Append(',').Append(Fmt(y)).Append(' ')
                  .Append(Fmt(x + w - skew)).Append(',').Append(Fmt(y + h)).Append(' ')
                  .Append(Fmt(x)).Append(',').Append(Fmt(y + h))
                  .Append("\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                break;

            case FlowchartNodeShape.Asymmetric:
                float notch = 10.0f;
                sb.Append("<polygon points=\"")
                  .Append(Fmt(x)).Append(',').Append(Fmt(y)).Append(' ')
                  .Append(Fmt(x + w)).Append(',').Append(Fmt(y)).Append(' ')
                  .Append(Fmt(x + w)).Append(',').Append(Fmt(y + h)).Append(' ')
                  .Append(Fmt(x)).Append(',').Append(Fmt(y + h)).Append(' ')
                  .Append(Fmt(x + notch)).Append(',').Append(Fmt(cy))
                  .Append("\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                break;

            default:
                sb.Append("<rect x=\"").Append(Fmt(x)).Append("\" y=\"").Append(Fmt(y))
                  .Append("\" width=\"").Append(Fmt(w)).Append("\" height=\"").Append(Fmt(h))
                  .Append("\" rx=\"6\" ry=\"6\" fill=\"").Append(fill)
                  .Append("\" stroke=\"").Append(border).Append("\" stroke-width=\"1.25\"/>\n");
                break;
        }

        float textCenterY = node.Shape == FlowchartNodeShape.Cylinder ? cy + 3.0f : cy;
        AppendCenteredLines(sb, node.Lines, cx, textCenterY, FLOW_FONT_SIZE, FLOW_LINE_HEIGHT, theme.NodeText, theme.FontFamily);
    }

    private static void RenderEdgeLabelBadge(StringBuilder sb, string text, Vector2 center, MermaidTheme theme)
    {
        List<string> lines = WrapText(text, FLOW_EDGE_FONT, 140.0f);
        float textW = MaxLineWidth(lines, FLOW_EDGE_FONT);
        float lineH = FLOW_EDGE_FONT + 3.5f;
        float padX = 6.0f, padY = 3.0f;
        float w = textW + padX * 2.0f;
        float h = lines.Count * lineH + padY * 2.0f;

        sb.Append("<rect x=\"").Append(Fmt(center.X - w * 0.5f))
          .Append("\" y=\"").Append(Fmt(center.Y - h * 0.5f))
          .Append("\" width=\"").Append(Fmt(w))
          .Append("\" height=\"").Append(Fmt(h))
          .Append("\" rx=\"4\" ry=\"4\" fill=\"").Append(theme.EdgeLabelFill)
          .Append("\" stroke=\"").Append(theme.EdgeLabelBorder)
          .Append("\" stroke-width=\"1\"/>\n");

        AppendCenteredLines(sb, lines, center.X, center.Y, FLOW_EDGE_FONT, lineH, theme.EdgeLabelText, theme.FontFamily);
    }
}
