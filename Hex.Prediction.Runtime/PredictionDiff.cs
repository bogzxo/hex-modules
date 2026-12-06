using Hex.Core.Git;

namespace Hex.Core;

/// <summary>
/// The fewest edits that turn a model's old text into its new one: the lines that are the same at both ends dropped,
/// the lines between compared (Myers, as git does it), and each run that changed narrowed to the characters that differ.
/// </summary>
internal static class PredictionDiff
{
    /// <summary>
    /// The edits from <paramref name="old"/> to <paramref name="updated"/>, in order, their offsets those of the old
    /// text moved along by <paramref name="offset"/> (where the old text starts in the file).
    /// </summary>
    public static IReadOnlyList<PredictionEdit> Edits(string old, string updated, int offset)
    {
        if (old == updated)
            return [];

        string[] oldLines = SplitLines(old), newLines = SplitLines(updated);
        int[] oldStarts = Starts(oldLines), newStarts = Starts(newLines);

        var edits = new List<PredictionEdit>();
        foreach (GitHunk hunk in GitLineDiff.Diff(oldLines, newLines))
        {
            int from = oldStarts[hunk.OldStart], to = oldStarts[hunk.OldStart + hunk.OldCount];
            int newFrom = newStarts[hunk.NewStart], newTo = newStarts[hunk.NewStart + hunk.NewCount];

            // What's the same at the start and the end of the run isn't part of the edit
            int same = 0;
            while (from + same < to && newFrom + same < newTo && CharAt(old, from + same) == CharAt(updated, newFrom + same))
                same++;
            int sameEnd = 0;
            while (to - sameEnd > from + same && newTo - sameEnd > newFrom + same && CharAt(old, to - sameEnd - 1) == CharAt(updated, newTo - sameEnd - 1))
                sameEnd++;

            int start = from + same, end = to - sameEnd;
            int textStart = newFrom + same, textEnd = newTo - sameEnd;
            string text = textStart < updated.Length
                ? (textEnd > updated.Length ? updated[textStart..] + "\n" : updated[textStart..textEnd])
                : (textEnd > textStart ? "\n" : string.Empty);

            // The virtual newline at the end isn't the text's: an edit reaching it is moved back off it
            if (end > old.Length)
            {
                if (start > old.Length)
                {
                    // Lines put after the last one: the newline goes before them instead of after
                    start = old.Length;
                    text = "\n" + text[..^1];
                }
                else if (text.EndsWith('\n'))
                    text = text[..^1];
                else
                {
                    // Lines taken off the end: the newline before them goes too
                    start = Math.Max(0, start - 1);
                }
                end = old.Length;
            }

            if (start != end || text.Length > 0)
                edits.Add(new PredictionEdit(offset + start, offset + end, text));
        }
        return edits;
    }

    private static char CharAt(string text, int index) => index < text.Length ? text[index] : '\n';

    // Splits by '\n' preserving trailing empty line so edits at EOF behave identically to (text + "\n").Split('\n')[..^1].
    private static string[] SplitLines(string text)
    {
        int count = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                count++;
        }

        var lines = new string[count];
        int index = 0, pos = 0;
        ReadOnlySpan<char> span = text.AsSpan();
        while (index < count - 1)
        {
            int nl = span[pos..].IndexOf('\n');
            lines[index++] = nl == 0 ? string.Empty : text.Substring(pos, nl);
            pos += nl + 1;
        }
        lines[index] = pos < text.Length ? text[pos..] : string.Empty;
        return lines;
    }

    /// <summary>
    /// Whether edits are ghost text: one insertion at the caret, or one that replaces only what follows the caret on its
    /// line with text that starts with it.
    /// </summary>
    public static bool IsGhost(IReadOnlyList<PredictionEdit> edits, string text, int caret)
    {
        if (edits.Count != 1 || edits[0].Start != caret)
            return false;
        PredictionEdit edit = edits[0];
        if (edit.End == caret)
            return true;

        int lineEnd = text.IndexOf('\n', caret);
        if (lineEnd < 0)
            lineEnd = text.Length;
        return edit.End == lineEnd && edit.Text.AsSpan().StartsWith(text.AsSpan(caret, lineEnd - caret), StringComparison.Ordinal);
    }

    /// <summary>
    /// The edits with the caret line's indentation not written twice: when the caret sits after only whitespace on its
    /// line and the edit there starts with that same whitespace, the whitespace is taken off the edit.
    /// </summary>
    public static IReadOnlyList<PredictionEdit> WithoutRepeatedIndent(IReadOnlyList<PredictionEdit> edits, string region, int regionStart, int caret, ref int? caretAfter)
    {
        int rel = caret - regionStart;
        if (rel <= 0 || rel > region.Length)
            return edits;
        int lineStart = region.LastIndexOf('\n', rel - 1) + 1;
        string prefix = region[lineStart..rel];
        if (prefix.Length == 0 || !prefix.AsSpan().IsWhiteSpace() || prefix.Contains('\n'))
            return edits;

        for (int i = 0; i < edits.Count; i++)
        {
            PredictionEdit edit = edits[i];
            if (edit.Start != caret || !edit.Text.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var changed = new List<PredictionEdit>(edits);
            string text = edit.Text[prefix.Length..];
            if (text.Length == 0 && edit.End == edit.Start)
                changed.RemoveAt(i);
            else
                changed[i] = new PredictionEdit(edit.Start, edit.End, text);
            if (caretAfter is { } after && after > caret)
                caretAfter = Math.Max(caret, after - prefix.Length);
            return changed;
        }
        return edits;
    }

    // Where each line starts, and one more for where the text ends
    private static int[] Starts(string[] lines)
    {
        int[] starts = new int[lines.Length + 1];
        for (int i = 0; i < lines.Length; i++)
            starts[i + 1] = starts[i] + lines[i].Length + 1;
        return starts;
    }
}
