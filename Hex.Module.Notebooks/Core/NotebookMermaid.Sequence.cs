using System.Globalization;
using System.Numerics;
using System.Text;

namespace Hex.Core.Notebooks;

internal sealed class SequenceParticipant
{
    public required string Id { get; init; }
    public string Label { get; set; } = string.Empty;
    public bool IsActor { get; set; }
    public int Index { get; init; }
    public float CenterX { get; set; }
    public float BoxWidth { get; set; }
    public List<string> Lines { get; set; } = [];
}

internal enum SequenceArrowKind
{
    SolidArrow,
    DottedArrow,
    SolidLine,
    DottedLine,
    SolidCross,
    DottedCross,
    SolidOpen,
    DottedOpen
}

internal sealed class SequenceMessage
{
    public required string From { get; init; }
    public required string To { get; init; }
    public required string Text { get; init; }
    public SequenceArrowKind Arrow { get; init; }
    public int? Number { get; init; }
    public float RowY { get; set; }
    public List<string> Lines { get; set; } = [];
}

internal enum SequenceNotePlacement
{
    LeftOf,
    RightOf,
    Over
}

internal sealed class SequenceNote
{
    public SequenceNotePlacement Placement { get; init; }
    public required string FirstParticipant { get; init; }
    public string? SecondParticipant { get; init; }
    public required string Text { get; init; }
    public float RowY { get; set; }
    public float BoxHeight { get; set; }
    public List<string> Lines { get; set; } = [];
}

internal sealed class SequenceActivation
{
    public required string ParticipantId { get; init; }
    public int StartRow { get; init; }
    public int EndRow { get; set; }
    public int Depth { get; init; }
}

internal sealed class SequenceBlock
{
    public required string Kind { get; init; }
    public required string Label { get; init; }
    public int StartRow { get; init; }
    public int EndRow { get; set; }
    public int Depth { get; init; }
    public List<(int Row, string Label)> Dividers { get; } = [];
}

internal sealed class SequenceStep
{
    public SequenceMessage? Message { get; init; }
    public SequenceNote? Note { get; init; }
    public float TopY { get; set; }
    public float BottomY { get; set; }
}

internal sealed class SequenceModel
{
    public List<SequenceParticipant> Participants { get; } = [];
    public Dictionary<string, SequenceParticipant> ParticipantById { get; } = new(StringComparer.Ordinal);
    public List<SequenceStep> Steps { get; } = [];
    public List<SequenceActivation> Activations { get; } = [];
    public List<SequenceBlock> Blocks { get; } = [];

    public SequenceParticipant GetOrAddParticipant(string id, string? label = null, bool isActor = false)
    {
        if (ParticipantById.TryGetValue(id, out SequenceParticipant? existing))
        {
            if (label is not null) existing.Label = label;
            if (isActor) existing.IsActor = true;
            return existing;
        }

        var participant = new SequenceParticipant
        {
            Id = id,
            Label = label ?? id,
            IsActor = isActor,
            Index = Participants.Count
        };
        Participants.Add(participant);
        ParticipantById[id] = participant;
        return participant;
    }
}

internal static partial class NotebookMermaid
{
    private const float SEQ_PARTICIPANT_FONT = 12.5f;
    private const float SEQ_MSG_FONT = 11.5f;
    private const float SEQ_NOTE_FONT = 11.0f;
    private const float SEQ_LINE_HEIGHT = 15.5f;
    private const float SEQ_MARGIN = 22.0f;

    private static bool TryRenderSequence(List<string> lines, MermaidTheme theme, out MermaidSvg result, out string? error)
    {
        result = default;
        if (!TryParseSequence(lines, out SequenceModel? model, out error) || model is null)
            return false;

        string svg = LayoutAndRenderSequence(model, theme, out float width, out float height);
        result = new MermaidSvg(svg, width, height, MermaidDiagramKind.Sequence);
        return true;
    }

    internal static bool TryParseSequence(string source, out SequenceModel? model, out string? error)
    {
        List<string> lines = PreprocessLines(source);
        return TryParseSequence(lines, out model, out error);
    }

    internal static bool TryParseSequence(List<string> lines, out SequenceModel? model, out string? error)
    {
        model = null;
        error = null;
        if (lines.Count == 0 || !FirstWord(lines[0]).Equals("sequenceDiagram", StringComparison.OrdinalIgnoreCase))
        {
            error = "Expected sequenceDiagram header.";
            return false;
        }

        var seq = new SequenceModel();
        var activeStacks = new Dictionary<string, Stack<SequenceActivation>>(StringComparer.Ordinal);
        var blockStack = new Stack<SequenceBlock>();
        bool autonumber = false;
        int messageNumber = 0;

        void Activate(string id, int row)
        {
            seq.GetOrAddParticipant(id);
            if (!activeStacks.TryGetValue(id, out var stack))
                activeStacks[id] = stack = new Stack<SequenceActivation>();
            var act = new SequenceActivation
            {
                ParticipantId = id,
                StartRow = row,
                EndRow = row,
                Depth = stack.Count
            };
            stack.Push(act);
            seq.Activations.Add(act);
        }

        void Deactivate(string id, int row)
        {
            if (activeStacks.TryGetValue(id, out var stack) && stack.Count > 0)
            {
                SequenceActivation act = stack.Pop();
                act.EndRow = Math.Max(act.StartRow, row);
            }
        }

        for (int i = 1; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0)
                continue;

            string first = FirstWord(line);

            if (first.Equals("autonumber", StringComparison.OrdinalIgnoreCase))
            {
                autonumber = true;
                continue;
            }

            if (first.Equals("title", StringComparison.OrdinalIgnoreCase)
                || first.Equals("accTitle", StringComparison.OrdinalIgnoreCase)
                || first.Equals("accDescr", StringComparison.OrdinalIgnoreCase)
                || first.Equals("box", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (first.Equals("participant", StringComparison.OrdinalIgnoreCase)
                || first.Equals("actor", StringComparison.OrdinalIgnoreCase))
            {
                bool isActor = first.Equals("actor", StringComparison.OrdinalIgnoreCase);
                string rest = line[first.Length..].Trim();
                ParseParticipantDecl(rest, out string id, out string label);
                if (id.Length > 0)
                    seq.GetOrAddParticipant(id, label, isActor);
                continue;
            }

            if (first.Equals("activate", StringComparison.OrdinalIgnoreCase))
            {
                string id = line[8..].Trim();
                if (id.Length > 0)
                    Activate(id, Math.Max(0, seq.Steps.Count - 1));
                continue;
            }

            if (first.Equals("deactivate", StringComparison.OrdinalIgnoreCase))
            {
                string id = line[10..].Trim();
                if (id.Length > 0)
                    Deactivate(id, Math.Max(0, seq.Steps.Count - 1));
                continue;
            }

            if (first.Equals("loop", StringComparison.OrdinalIgnoreCase)
                || first.Equals("alt", StringComparison.OrdinalIgnoreCase)
                || first.Equals("opt", StringComparison.OrdinalIgnoreCase)
                || first.Equals("par", StringComparison.OrdinalIgnoreCase)
                || first.Equals("critical", StringComparison.OrdinalIgnoreCase)
                || first.Equals("break", StringComparison.OrdinalIgnoreCase)
                || first.Equals("rect", StringComparison.OrdinalIgnoreCase))
            {
                string label = line[first.Length..].Trim();
                var block = new SequenceBlock
                {
                    Kind = first.ToLowerInvariant(),
                    Label = label,
                    StartRow = seq.Steps.Count,
                    EndRow = seq.Steps.Count,
                    Depth = blockStack.Count
                };
                blockStack.Push(block);
                seq.Blocks.Add(block);
                continue;
            }

            if (first.Equals("else", StringComparison.OrdinalIgnoreCase)
                || first.Equals("and", StringComparison.OrdinalIgnoreCase)
                || first.Equals("option", StringComparison.OrdinalIgnoreCase))
            {
                if (blockStack.Count > 0)
                    blockStack.Peek().Dividers.Add((seq.Steps.Count, line[first.Length..].Trim()));
                continue;
            }

            if (first.Equals("end", StringComparison.OrdinalIgnoreCase) && line.Length == 3)
            {
                if (blockStack.Count > 0)
                {
                    SequenceBlock block = blockStack.Pop();
                    block.EndRow = Math.Max(block.StartRow, seq.Steps.Count - 1);
                }
                continue;
            }

            if (first.Equals("Note", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseSequenceNote(line, seq, out SequenceNote? note) && note is not null)
                    seq.Steps.Add(new SequenceStep { Note = note });
                continue;
            }

            if (TryParseSequenceMessage(line, out string from, out string to, out SequenceArrowKind arrow, out char activationMod, out string text))
            {
                seq.GetOrAddParticipant(from);
                seq.GetOrAddParticipant(to);
                int rowIndex = seq.Steps.Count;
                int? num = autonumber ? ++messageNumber : null;
                seq.Steps.Add(new SequenceStep
                {
                    Message = new SequenceMessage
                    {
                        From = from,
                        To = to,
                        Text = text,
                        Arrow = arrow,
                        Number = num
                    }
                });

                if (activationMod == '+')
                    Activate(to, rowIndex);
                else if (activationMod == '-')
                    Deactivate(from, rowIndex);

                if (seq.Participants.Count > MaxNodes || seq.Steps.Count > MaxEdges)
                {
                    error = "Sequence diagram exceeds maximum supported size.";
                    return false;
                }
                continue;
            }
        }

        // Close any still-open activations or blocks cleanly at the last row.
        int lastRow = Math.Max(0, seq.Steps.Count - 1);
        foreach (var stack in activeStacks.Values)
            while (stack.Count > 0)
                stack.Pop().EndRow = lastRow;
        while (blockStack.Count > 0)
            blockStack.Pop().EndRow = lastRow;

        if (seq.Participants.Count == 0)
        {
            error = "Sequence diagram contains no participants or messages.";
            return false;
        }

        model = seq;
        return true;
    }

    private static void ParseParticipantDecl(string rest, out string id, out string label)
    {
        int asIdx = rest.IndexOf(" as ", StringComparison.OrdinalIgnoreCase);
        if (asIdx > 0)
        {
            id = rest[..asIdx].Trim();
            label = DecodeLabel(rest[(asIdx + 4)..]);
        }
        else
        {
            id = DecodeLabel(rest);
            label = id;
        }
    }

    private static bool TryParseSequenceNote(string line, SequenceModel seq, out SequenceNote? note)
    {
        note = null;
        int colon = line.IndexOf(':');
        if (colon < 0)
            return false;

        string head = line[4..colon].Trim();
        string text = DecodeLabel(line[(colon + 1)..]);

        SequenceNotePlacement placement;
        string target;
        if (head.StartsWith("left of ", StringComparison.OrdinalIgnoreCase))
        {
            placement = SequenceNotePlacement.LeftOf;
            target = head[8..].Trim();
        }
        else if (head.StartsWith("right of ", StringComparison.OrdinalIgnoreCase))
        {
            placement = SequenceNotePlacement.RightOf;
            target = head[9..].Trim();
        }
        else if (head.StartsWith("over ", StringComparison.OrdinalIgnoreCase))
        {
            placement = SequenceNotePlacement.Over;
            target = head[5..].Trim();
        }
        else
        {
            return false;
        }

        string first, second;
        int comma = target.IndexOf(',');
        if (comma > 0)
        {
            first = target[..comma].Trim();
            second = target[(comma + 1)..].Trim();
            seq.GetOrAddParticipant(first);
            seq.GetOrAddParticipant(second);
        }
        else
        {
            first = target;
            second = string.Empty;
            seq.GetOrAddParticipant(first);
        }

        note = new SequenceNote
        {
            Placement = placement,
            FirstParticipant = first,
            SecondParticipant = second.Length > 0 ? second : null,
            Text = text
        };
        return true;
    }

    private static bool TryParseSequenceMessage(
        string line,
        out string from,
        out string to,
        out SequenceArrowKind arrow,
        out char activationMod,
        out string text)
    {
        from = to = text = string.Empty;
        arrow = SequenceArrowKind.SolidArrow;
        activationMod = '\0';

        // Match longest arrow tokens first so "-->>" matches before "-->" or "->".
        (string Token, SequenceArrowKind Kind)[] arrows =
        [
            ("-->>", SequenceArrowKind.DottedArrow),
            ("->>", SequenceArrowKind.SolidArrow),
            ("--x", SequenceArrowKind.DottedCross),
            ("-x", SequenceArrowKind.SolidCross),
            ("--)", SequenceArrowKind.DottedOpen),
            ("-)", SequenceArrowKind.SolidOpen),
            ("-->", SequenceArrowKind.DottedLine),
            ("->", SequenceArrowKind.SolidLine)
        ];

        int foundIdx = -1;
        string foundToken = string.Empty;
        foreach (var (token, kind) in arrows)
        {
            int idx = line.IndexOf(token, StringComparison.Ordinal);
            if (idx > 0 && (foundIdx < 0 || idx < foundIdx))
            {
                foundIdx = idx;
                foundToken = token;
                arrow = kind;
            }
        }

        if (foundIdx <= 0)
            return false;

        from = line[..foundIdx].Trim();
        string after = line[(foundIdx + foundToken.Length)..];
        if (after.Length > 0 && (after[0] == '+' || after[0] == '-'))
        {
            activationMod = after[0];
            after = after[1..];
        }

        int colon = after.IndexOf(':');
        if (colon >= 0)
        {
            to = after[..colon].Trim();
            text = DecodeLabel(after[(colon + 1)..]);
        }
        else
        {
            to = after.Trim();
            text = string.Empty;
        }

        return from.Length > 0 && to.Length > 0;
    }

    private static string LayoutAndRenderSequence(SequenceModel model, MermaidTheme theme, out float width, out float height)
    {
        int count = model.Participants.Count;

        // 1. Measure participant boxes.
        float headerHeight = 36.0f;
        foreach (SequenceParticipant p in model.Participants)
        {
            p.Lines = WrapText(p.Label, SEQ_PARTICIPANT_FONT, 148.0f, bold: true);
            float textW = MaxLineWidth(p.Lines, SEQ_PARTICIPANT_FONT, bold: true);
            p.BoxWidth = MathF.Max(92.0f, textW + 26.0f);
            float boxH = MathF.Max(36.0f, p.Lines.Count * SEQ_LINE_HEIGHT + 16.0f);
            if (p.IsActor) boxH = MathF.Max(boxH, 48.0f);
            headerHeight = MathF.Max(headerHeight, boxH);
        }

        // 2. Compute horizontal gaps between adjacent participant lifelines.
        float[] gapAfter = new float[Math.Max(0, count - 1)];
        for (int i = 0; i < gapAfter.Length; i++)
        {
            float minGap = (model.Participants[i].BoxWidth + model.Participants[i + 1].BoxWidth) * 0.5f + 36.0f;
            gapAfter[i] = MathF.Max(148.0f, minGap);
        }

        float extraRightForSelf = 0.0f;
        float extraLeftForNote = 0.0f;
        float extraRightForNote = 0.0f;

        foreach (SequenceStep step in model.Steps)
        {
            if (step.Message is { } msg)
            {
                string display = msg.Number is { } num ? $"{num}. {msg.Text}" : msg.Text;
                msg.Lines = string.IsNullOrEmpty(display) ? [] : WrapText(display, SEQ_MSG_FONT, 190.0f);
                float msgW = msg.Lines.Count > 0 ? MaxLineWidth(msg.Lines, SEQ_MSG_FONT) + 32.0f : 60.0f;

                int iFrom = model.ParticipantById[msg.From].Index;
                int iTo = model.ParticipantById[msg.To].Index;
                if (iFrom == iTo)
                {
                    if (iFrom == count - 1)
                        extraRightForSelf = MathF.Max(extraRightForSelf, msgW + 38.0f);
                    else
                        gapAfter[iFrom] = MathF.Max(gapAfter[iFrom], msgW + 52.0f);
                }
                else if (Math.Abs(iFrom - iTo) == 1)
                {
                    int leftIdx = Math.Min(iFrom, iTo);
                    gapAfter[leftIdx] = MathF.Max(gapAfter[leftIdx], msgW + 18.0f);
                }
            }
            else if (step.Note is { } note)
            {
                note.Lines = WrapText(note.Text, SEQ_NOTE_FONT, 150.0f);
                float noteW = MathF.Max(80.0f, MaxLineWidth(note.Lines, SEQ_NOTE_FONT) + 22.0f);
                note.BoxHeight = MathF.Max(30.0f, note.Lines.Count * (SEQ_NOTE_FONT + 4.0f) + 14.0f);
                int idx = model.ParticipantById[note.FirstParticipant].Index;
                if (note.Placement == SequenceNotePlacement.LeftOf && idx == 0)
                    extraLeftForNote = MathF.Max(extraLeftForNote, noteW + 18.0f);
                else if (note.Placement == SequenceNotePlacement.RightOf && idx == count - 1)
                    extraRightForNote = MathF.Max(extraRightForNote, noteW + 18.0f);
            }
        }

        float blockPadX = model.Blocks.Count > 0 ? 18.0f : 0.0f;
        float leftCursor = SEQ_MARGIN + blockPadX + extraLeftForNote + model.Participants[0].BoxWidth * 0.5f;
        for (int i = 0; i < count; i++)
        {
            model.Participants[i].CenterX = leftCursor;
            if (i < count - 1)
                leftCursor += gapAfter[i];
        }

        // 3. Lay out vertical rows.
        float topBoxY = SEQ_MARGIN;
        float rowCursor = topBoxY + headerHeight + 22.0f;

        // Track extra vertical space needed at the start of any block or divider.
        var blockStartsAt = new Dictionary<int, int>();
        var dividerAt = new Dictionary<int, int>();
        foreach (SequenceBlock b in model.Blocks)
        {
            blockStartsAt[b.StartRow] = blockStartsAt.GetValueOrDefault(b.StartRow) + 1;
            foreach (var (row, _) in b.Dividers)
                dividerAt[row] = dividerAt.GetValueOrDefault(row) + 1;
        }

        for (int r = 0; r < model.Steps.Count; r++)
        {
            if (blockStartsAt.TryGetValue(r, out int starts))
                rowCursor += starts * 24.0f;
            if (dividerAt.TryGetValue(r, out int divs))
                rowCursor += divs * 22.0f;

            SequenceStep step = model.Steps[r];
            step.TopY = rowCursor;
            if (step.Message is { } msg)
            {
                bool self = msg.From == msg.To;
                float textH = MathF.Max(1, msg.Lines.Count) * (SEQ_MSG_FONT + 4.0f);
                if (self)
                {
                    msg.RowY = rowCursor + 6.0f;
                    rowCursor += MathF.Max(42.0f, textH + 26.0f);
                }
                else
                {
                    msg.RowY = rowCursor + textH + 8.0f;
                    rowCursor = msg.RowY + 18.0f;
                }
            }
            else if (step.Note is { } note)
            {
                note.RowY = rowCursor;
                rowCursor += note.BoxHeight + 16.0f;
            }
            step.BottomY = rowCursor;
        }

        bool showBottomBoxes = model.Steps.Count >= 4;
        float lifelineEndY = rowCursor + (model.Blocks.Count > 0 ? 18.0f : 8.0f);
        float bottomBoxY = lifelineEndY;
        height = showBottomBoxes ? bottomBoxY + headerHeight + SEQ_MARGIN : lifelineEndY + SEQ_MARGIN;

        float rightEdge = model.Participants[^1].CenterX + model.Participants[^1].BoxWidth * 0.5f;
        rightEdge = MathF.Max(rightEdge, model.Participants[^1].CenterX + MathF.Max(extraRightForSelf, extraRightForNote));
        width = rightEdge + blockPadX + SEQ_MARGIN;

        // 4. Emit SVG.
        var sb = new StringBuilder(4096);
        AppendSvgHeader(sb, width, height, theme);

        // 4a. Block frames (behind lifelines & messages)
        float frameLeft = model.Participants[0].CenterX - model.Participants[0].BoxWidth * 0.5f - 10.0f;
        float frameRight = MathF.Max(
            model.Participants[^1].CenterX + model.Participants[^1].BoxWidth * 0.5f + 10.0f,
            model.Participants[^1].CenterX + extraRightForSelf + 6.0f);
        foreach (SequenceBlock block in model.Blocks)
        {
            if (model.Steps.Count == 0) continue;
            int sIdx = Math.Clamp(block.StartRow, 0, model.Steps.Count - 1);
            int eIdx = Math.Clamp(block.EndRow, sIdx, model.Steps.Count - 1);
            float inset = block.Depth * 6.0f;
            float bx = frameLeft + inset;
            float bw = MathF.Max(80.0f, (frameRight - frameLeft) - inset * 2.0f);
            float by = model.Steps[sIdx].TopY - 22.0f;
            float bh = (model.Steps[eIdx].BottomY - by) + 6.0f;

            sb.Append("<rect x=\"").Append(Fmt(bx)).Append("\" y=\"").Append(Fmt(by))
              .Append("\" width=\"").Append(Fmt(bw)).Append("\" height=\"").Append(Fmt(bh))
              .Append("\" rx=\"6\" ry=\"6\" fill=\"").Append(theme.FrameFill)
              .Append("\" stroke=\"").Append(theme.FrameBorder).Append("\" stroke-width=\"1\"/>\n");

            string tag = block.Kind.ToUpperInvariant();
            float tagW = MeasureTextWidth(tag, 10.0f, bold: true) + 14.0f;
            sb.Append("<rect x=\"").Append(Fmt(bx)).Append("\" y=\"").Append(Fmt(by))
              .Append("\" width=\"").Append(Fmt(tagW)).Append("\" height=\"18\" rx=\"4\" ry=\"4\" fill=\"")
              .Append(theme.FrameLabelFill).Append("\" stroke=\"").Append(theme.FrameBorder).Append("\" stroke-width=\"1\"/>\n");
            AppendCenteredLines(sb, [tag], bx + tagW * 0.5f, by + 9.0f, 10.0f, 12.0f, theme.NodeText, theme.FontFamily, bold: true);

            if (!string.IsNullOrEmpty(block.Label))
                AppendLeftText(sb, $"[{block.Label}]", bx + tagW + 8.0f, by + 13.0f, 10.5f, theme.MutedText, theme.FontFamily);

            foreach (var (divRow, divLabel) in block.Dividers)
            {
                if (divRow >= model.Steps.Count) continue;
                float dy = model.Steps[divRow].TopY - 14.0f;
                sb.Append("<line x1=\"").Append(Fmt(bx)).Append("\" y1=\"").Append(Fmt(dy))
                  .Append("\" x2=\"").Append(Fmt(bx + bw)).Append("\" y2=\"").Append(Fmt(dy))
                  .Append("\" stroke=\"").Append(theme.FrameBorder).Append("\" stroke-width=\"1\" stroke-dasharray=\"5,4\"/>\n");
                if (!string.IsNullOrEmpty(divLabel))
                    AppendLeftText(sb, $"[{divLabel}]", bx + 10.0f, dy + 13.0f, 10.5f, theme.MutedText, theme.FontFamily);
            }
        }

        // 4b. Lifelines
        foreach (SequenceParticipant p in model.Participants)
        {
            sb.Append("<line x1=\"").Append(Fmt(p.CenterX)).Append("\" y1=\"").Append(Fmt(topBoxY + headerHeight))
              .Append("\" x2=\"").Append(Fmt(p.CenterX)).Append("\" y2=\"").Append(Fmt(lifelineEndY))
              .Append("\" stroke=\"").Append(theme.LifelineStroke).Append("\" stroke-width=\"1.2\" stroke-dasharray=\"5,4\"/>\n");
        }

        // 4c. Activations
        foreach (SequenceActivation act in model.Activations)
        {
            if (model.Steps.Count == 0 || !model.ParticipantById.TryGetValue(act.ParticipantId, out SequenceParticipant? p))
                continue;
            int sIdx = Math.Clamp(act.StartRow, 0, model.Steps.Count - 1);
            int eIdx = Math.Clamp(act.EndRow, sIdx, model.Steps.Count - 1);
            float ax = p.CenterX - 5.0f + act.Depth * 4.0f;
            float ay = model.Steps[sIdx].Message?.RowY ?? model.Steps[sIdx].TopY;
            float ey = (model.Steps[eIdx].Message?.RowY ?? model.Steps[eIdx].BottomY) + 6.0f;
            float ah = MathF.Max(18.0f, ey - ay);

            sb.Append("<rect x=\"").Append(Fmt(ax)).Append("\" y=\"").Append(Fmt(ay))
              .Append("\" width=\"10\" height=\"").Append(Fmt(ah))
              .Append("\" rx=\"2\" ry=\"2\" fill=\"").Append(theme.ActivationFill)
              .Append("\" stroke=\"").Append(theme.ActivationBorder).Append("\" stroke-width=\"1\"/>\n");
        }

        // 4d. Top & bottom participant boxes
        foreach (SequenceParticipant p in model.Participants)
        {
            RenderParticipantBox(sb, p, topBoxY, headerHeight, theme);
            if (showBottomBoxes)
                RenderParticipantBox(sb, p, bottomBoxY, headerHeight, theme);
        }

        // 4e. Messages & Notes
        foreach (SequenceStep step in model.Steps)
        {
            if (step.Message is { } msg)
                RenderSequenceMessage(sb, model, msg, theme);
            else if (step.Note is { } note)
                RenderSequenceNote(sb, model, note, theme);
        }

        sb.Append("</svg>");
        return sb.ToString();
    }

    private static void RenderParticipantBox(StringBuilder sb, SequenceParticipant p, float y, float height, MermaidTheme theme)
    {
        float x = p.CenterX - p.BoxWidth * 0.5f;
        float radius = p.IsActor ? height * 0.5f : 6.0f;
        sb.Append("<rect x=\"").Append(Fmt(x)).Append("\" y=\"").Append(Fmt(y))
          .Append("\" width=\"").Append(Fmt(p.BoxWidth)).Append("\" height=\"").Append(Fmt(height))
          .Append("\" rx=\"").Append(Fmt(radius)).Append("\" ry=\"").Append(Fmt(radius))
          .Append("\" fill=\"").Append(theme.NodeFill)
          .Append("\" stroke=\"").Append(p.IsActor ? theme.Accent : theme.NodeBorder)
          .Append("\" stroke-width=\"1.25\"/>\n");
        AppendCenteredLines(sb, p.Lines, p.CenterX, y + height * 0.5f, SEQ_PARTICIPANT_FONT, SEQ_LINE_HEIGHT, theme.NodeText, theme.FontFamily, bold: true);
    }

    private static void RenderSequenceMessage(StringBuilder sb, SequenceModel model, SequenceMessage msg, MermaidTheme theme)
    {
        SequenceParticipant from = model.ParticipantById[msg.From];
        SequenceParticipant to = model.ParticipantById[msg.To];
        bool dashed = msg.Arrow is SequenceArrowKind.DottedArrow or SequenceArrowKind.DottedLine or SequenceArrowKind.DottedCross or SequenceArrowKind.DottedOpen;
        string? dash = dashed ? "5,4" : null;
        string stroke = theme.EdgeStroke;

        if (ReferenceEquals(from, to))
        {
            float x = from.CenterX;
            float y1 = msg.RowY;
            float y2 = msg.RowY + 24.0f;
            float loopX = x + 32.0f;
            sb.Append("<path d=\"M ").Append(Fmt(x)).Append(' ').Append(Fmt(y1))
              .Append(" L ").Append(Fmt(loopX)).Append(' ').Append(Fmt(y1))
              .Append(" L ").Append(Fmt(loopX)).Append(' ').Append(Fmt(y2))
              .Append(" L ").Append(Fmt(x + 4.0f)).Append(' ').Append(Fmt(y2))
              .Append("\" fill=\"none\" stroke=\"").Append(stroke).Append("\" stroke-width=\"1.5\"");
            if (dash is not null)
                sb.Append(" stroke-dasharray=\"").Append(dash).Append('"');
            sb.Append("/>\n");

            AppendArrowHead(sb, new Vector2(x, y2), new Vector2(-1, 0), 8.0f, 4.0f, stroke);
            if (msg.Lines.Count > 0)
            {
                float textY = y1 + (y2 - y1) * 0.5f - (msg.Lines.Count - 1) * (SEQ_MSG_FONT + 3.0f) * 0.5f + 4.0f;
                for (int i = 0; i < msg.Lines.Count; i++)
                    AppendLeftText(sb, msg.Lines[i], loopX + 8.0f, textY + i * (SEQ_MSG_FONT + 3.0f), SEQ_MSG_FONT, theme.NodeText, theme.FontFamily);
            }
            return;
        }

        float dir = to.CenterX > from.CenterX ? 1.0f : -1.0f;
        float x1 = from.CenterX;
        float x2 = to.CenterX;
        float lineEndX = msg.Arrow is SequenceArrowKind.SolidArrow or SequenceArrowKind.DottedArrow ? x2 - dir * 5.0f : x2;

        sb.Append("<line x1=\"").Append(Fmt(x1)).Append("\" y1=\"").Append(Fmt(msg.RowY))
          .Append("\" x2=\"").Append(Fmt(lineEndX)).Append("\" y2=\"").Append(Fmt(msg.RowY))
          .Append("\" stroke=\"").Append(stroke).Append("\" stroke-width=\"1.5\"");
        if (dash is not null)
            sb.Append(" stroke-dasharray=\"").Append(dash).Append('"');
        sb.Append("/>\n");

        if (msg.Arrow is SequenceArrowKind.SolidArrow or SequenceArrowKind.DottedArrow)
        {
            AppendArrowHead(sb, new Vector2(x2, msg.RowY), new Vector2(dir, 0), 8.5f, 4.2f, stroke);
        }
        else if (msg.Arrow is SequenceArrowKind.SolidOpen or SequenceArrowKind.DottedOpen)
        {
            sb.Append("<path d=\"M ").Append(Fmt(x2 - dir * 8.0f)).Append(' ').Append(Fmt(msg.RowY - 4.5f))
              .Append(" L ").Append(Fmt(x2)).Append(' ').Append(Fmt(msg.RowY))
              .Append(" L ").Append(Fmt(x2 - dir * 8.0f)).Append(' ').Append(Fmt(msg.RowY + 4.5f))
              .Append("\" fill=\"none\" stroke=\"").Append(stroke).Append("\" stroke-width=\"1.5\"/>\n");
        }
        else if (msg.Arrow is SequenceArrowKind.SolidCross or SequenceArrowKind.DottedCross)
        {
            float cx = x2 - dir * 6.0f;
            sb.Append("<line x1=\"").Append(Fmt(cx - 4.0f)).Append("\" y1=\"").Append(Fmt(msg.RowY - 4.0f))
              .Append("\" x2=\"").Append(Fmt(cx + 4.0f)).Append("\" y2=\"").Append(Fmt(msg.RowY + 4.0f))
              .Append("\" stroke=\"").Append(stroke).Append("\" stroke-width=\"1.6\"/>\n");
            sb.Append("<line x1=\"").Append(Fmt(cx + 4.0f)).Append("\" y1=\"").Append(Fmt(msg.RowY - 4.0f))
              .Append("\" x2=\"").Append(Fmt(cx - 4.0f)).Append("\" y2=\"").Append(Fmt(msg.RowY + 4.0f))
              .Append("\" stroke=\"").Append(stroke).Append("\" stroke-width=\"1.6\"/>\n");
        }

        if (msg.Lines.Count > 0)
        {
            float midX = (x1 + x2) * 0.5f;
            float lineH = SEQ_MSG_FONT + 3.5f;
            float textCenterY = msg.RowY - 6.0f - (msg.Lines.Count * lineH) * 0.5f;
            AppendCenteredLines(sb, msg.Lines, midX, textCenterY, SEQ_MSG_FONT, lineH, theme.NodeText, theme.FontFamily);
        }
    }

    private static void RenderSequenceNote(StringBuilder sb, SequenceModel model, SequenceNote note, MermaidTheme theme)
    {
        SequenceParticipant first = model.ParticipantById[note.FirstParticipant];
        float noteW = MathF.Max(80.0f, MaxLineWidth(note.Lines, SEQ_NOTE_FONT) + 22.0f);
        float x;
        if (note.Placement == SequenceNotePlacement.LeftOf)
        {
            x = first.CenterX - noteW - 14.0f;
        }
        else if (note.Placement == SequenceNotePlacement.RightOf)
        {
            x = first.CenterX + 14.0f;
        }
        else if (note.SecondParticipant is { } secondId && model.ParticipantById.TryGetValue(secondId, out SequenceParticipant? second))
        {
            float minC = MathF.Min(first.CenterX, second.CenterX);
            float maxC = MathF.Max(first.CenterX, second.CenterX);
            noteW = MathF.Max(noteW, (maxC - minC) + 44.0f);
            x = (minC + maxC) * 0.5f - noteW * 0.5f;
        }
        else
        {
            x = first.CenterX - noteW * 0.5f;
        }

        sb.Append("<rect x=\"").Append(Fmt(x)).Append("\" y=\"").Append(Fmt(note.RowY))
          .Append("\" width=\"").Append(Fmt(noteW)).Append("\" height=\"").Append(Fmt(note.BoxHeight))
          .Append("\" rx=\"5\" ry=\"5\" fill=\"").Append(theme.NoteFill)
          .Append("\" stroke=\"").Append(theme.NoteBorder).Append("\" stroke-width=\"1.1\"/>\n");

        AppendCenteredLines(sb, note.Lines, x + noteW * 0.5f, note.RowY + note.BoxHeight * 0.5f,
            SEQ_NOTE_FONT, SEQ_NOTE_FONT + 4.0f, theme.NoteText, theme.FontFamily);
    }
}
