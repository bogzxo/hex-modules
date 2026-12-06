using System.Text;

using Horizon.UI.Scripting;

namespace Hex.Core.Notebooks;

/// <summary>
/// Text written with ANSI escapes (a Python traceback, what a program printed in colour) as the text alone and where its
/// colours are, as spans of the sixteen Ansi kinds an editor draws in the terminal's colours. Bold makes the eight plain
/// colours the bright ones, the way most terminals have it. Colours by number past sixteen and by red, green and blue are
/// drawn as the nearest of the sixteen. Backgrounds and the rest of what escapes say are dropped with the escapes, the
/// text stays.
/// </summary>
internal static class AnsiText
{
    /// <summary>The text without its escapes, and the coloured pieces of it by line and column.</summary>
    public static (string Text, List<SemanticSpan> Colours) Read(string written)
    {
        if (written.IndexOf('\x1b') < 0)
            return (written, []);

        var text = new StringBuilder(written.Length);
        var colours = new List<SemanticSpan>();
        int line = 0, column = 0, colour = -1, from = 0;
        bool bold = false;

        void Close()
        {
            if (colour >= 0 && column > from)
                colours.Add(new SemanticSpan(line, from, column - from, SyntaxKind.Ansi0 + Shown()));
            from = column;
        }

        int Shown() => bold && colour < 8 ? colour + 8 : colour;

        for (int i = 0; i < written.Length; i++)
        {
            char c = written[i];
            if (c == '\x1b' && i + 1 < written.Length && written[i + 1] == '[')
            {
                int end = i + 2;
                while (end < written.Length && written[end] is >= '0' and <= '9' or ';' or '?')
                    end++;
                if (end >= written.Length)
                    break;

                if (written[end] == 'm')
                {
                    Close();
                    Apply(written.AsSpan(i + 2, end - (i + 2)), ref colour, ref bold);
                }

                i = end;
                continue;
            }

            if (c == '\n')
            {
                Close();
                text.Append('\n');
                line++;
                column = from = 0;
                continue;
            }

            text.Append(c);
            column++;
        }

        Close();
        return (text.ToString(), colours);
    }

    // The sixteen as xterm has them, to find the one a colour by number or by its red, green and blue is nearest
    private static readonly (int R, int G, int B)[] Sixteen =
    [
        (0, 0, 0), (205, 0, 0), (0, 205, 0), (205, 205, 0), (0, 0, 238), (205, 0, 205), (0, 205, 205), (229, 229, 229),
        (127, 127, 127), (255, 0, 0), (0, 255, 0), (255, 255, 0), (92, 92, 255), (255, 0, 255), (0, 255, 255), (255, 255, 255)
    ];

    // Helper method for one of the 256 past the first sixteen, a 6 by 6 by 6 cube of colours then 24 greys
    private static (int R, int G, int B) Of256(int number)
    {
        if (number >= 232)
        {
            int grey = 8 + (number - 232) * 10;
            return (grey, grey, grey);
        }

        int cube = number - 16;
        static int Level(int step) => step == 0 ? 0 : 55 + step * 40;
        return (Level(cube / 36), Level(cube / 6 % 6), Level(cube % 6));
    }

    // Helper method for which of the sixteen a colour is closest to. IPython colours a traceback's code by number past
    // sixteen (its keywords are 28, a green), dropped they were the plain colour and the code read as all one
    private static int Nearest((int R, int G, int B) colour)
    {
        int best = 7, least = int.MaxValue;
        for (int i = 0; i < Sixteen.Length; i++)
        {
            int r = colour.R - Sixteen[i].R, g = colour.G - Sixteen[i].G, b = colour.B - Sixteen[i].B;
            int distance = r * r + g * g + b * b;
            if (distance < least)
            {
                least = distance;
                best = i;
            }
        }

        return best;
    }

    // Helper method for what one SGR escape says, its numbers one after the other
    private static void Apply(ReadOnlySpan<char> said, ref int colour, ref bool bold)
    {
        if (said.IsEmpty)
        {
            colour = -1;
            bold = false;
            return;
        }

        int pos = 0;
        while (NextToken(said, ref pos, out ReadOnlySpan<char> token))
        {
            if (!int.TryParse(token, out int code))
                continue;

            switch (code)
            {
                case 0:
                    colour = -1;
                    bold = false;
                    break;
                case 1:
                    bold = true;
                    break;
                case 22:
                    bold = false;
                    break;
                case >= 30 and <= 37:
                    colour = code - 30;
                    break;
                case >= 90 and <= 97:
                    colour = code - 90 + 8;
                    break;
                case 39:
                    colour = -1;
                    break;
                case 38 when NextToken(said, ref pos, out ReadOnlySpan<char> modeSpan) && int.TryParse(modeSpan, out int mode):
                    if (mode == 5 && NextToken(said, ref pos, out ReadOnlySpan<char> numSpan))
                    {
                        if (int.TryParse(numSpan, out int numbered) && numbered is >= 0 and < 256)
                            colour = numbered < 16 ? numbered : Nearest(Of256(numbered));
                    }
                    else if (mode == 2
                        && NextToken(said, ref pos, out ReadOnlySpan<char> rSpan)
                        && NextToken(said, ref pos, out ReadOnlySpan<char> gSpan)
                        && NextToken(said, ref pos, out ReadOnlySpan<char> bSpan)
                        && int.TryParse(rSpan, out int r) && int.TryParse(gSpan, out int g) && int.TryParse(bSpan, out int b))
                    {
                        colour = Nearest((r, g, b));
                    }
                    break;
                case 48 when NextToken(said, ref pos, out ReadOnlySpan<char> bgSpan) && int.TryParse(bgSpan, out int bgMode):
                    if (bgMode == 5)
                        NextToken(said, ref pos, out _);
                    else if (bgMode == 2)
                    {
                        NextToken(said, ref pos, out _);
                        NextToken(said, ref pos, out _);
                        NextToken(said, ref pos, out _);
                    }
                    break;
            }
        }
    }

    private static bool NextToken(ReadOnlySpan<char> said, ref int pos, out ReadOnlySpan<char> token)
    {
        if (pos > said.Length)
        {
            token = default;
            return false;
        }

        int sep = said[pos..].IndexOf(';');
        token = sep < 0 ? said[pos..] : said.Slice(pos, sep);
        pos = sep < 0 ? said.Length + 1 : pos + sep + 1;
        return true;
    }
}
