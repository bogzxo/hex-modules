using System.Numerics;
using Hex.Dawn;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.Notebooks;

/// <summary>A Markdown table is document content: its rows grow to fit wrapped, formatted cells.</summary>
internal sealed class NotebookMarkdownTable : StackPanel, INotebookTablePanel
{
    public List<StackPanel[]> Cells { get; } = [];
    public float[] Weights { get; set; } = [];
    public float[] NaturalWidths { get; set; } = [];
    private Horizon.UI.Skinning.UISkin? coloredSkin;
    private int coloredRows = -1;

    StackPanel INotebookTablePanel.StripComponent => this;
    int INotebookTablePanel.RowCount => Cells.Count;
    bool INotebookTablePanel.HasCsvTools => false;
    Table? INotebookTablePanel.TableComponent => null;
    IReadOnlyList<StackPanel[]>? INotebookTablePanel.CellRows => Cells;
    Button? INotebookTablePanel.CopyCsvButton => null;
    Button? INotebookTablePanel.ExportCsvButton => null;
    string INotebookTablePanel.CsvText => string.Empty;
    void INotebookTablePanel.CopyCsv() { }
    void INotebookTablePanel.ExportCsvTo(string path) { }

    public NotebookMarkdownTable()
    {
        Direction = UIDirection.Vertical;
        Spacing = 1;
        Anchor = Origin.TopLeft;
        Pivot = Origin.TopLeft;
    }

    public void Fit(float width, float zoom)
    {
        bool useNatural = false;
        float tableWidth = width;
        if (NaturalWidths.Length == Weights.Length && NaturalWidths.Length > 0)
        {
            float natural = NaturalWidths.Length - 1;
            for (int i = 0; i < NaturalWidths.Length; i++)
                natural += NaturalWidths[i] * zoom;
            if (natural <= width)
            {
                useNatural = true;
                tableWidth = MathF.Ceiling(natural);
            }
        }

        Size = Size with { X = tableWidth };
        float total = Weights.Sum();
        foreach (var row in Cells)
            for (int i = 0; i < row.Length; i++)
            {
                float cellWidth = useNatural
                    ? MathF.Max(12, NaturalWidths[i] * zoom)
                    : MathF.Max(12, (tableWidth - row.Length + 1) * Weights[i] / total);
                row[i].Size = row[i].Size with { X = cellWidth };
                NotebookController.FitNotebookMarkdownCell(row[i], MathF.Max(4, cellWidth - 12), zoom);
            }
    }

    protected override void OnSkinChanged(Horizon.UI.Skinning.UISkin skin)
    {
        base.OnSkinChanged(skin);
        ApplySkin(skin);
    }

    private void ApplySkin(Horizon.UI.Skinning.UISkin skin)
    {
        if (ReferenceEquals(coloredSkin, skin) && coloredRows == Cells.Count)
            return;

        coloredSkin = skin;
        coloredRows = Cells.Count;
        for (int r = 0; r < Cells.Count; r++)
            foreach (var cell in Cells[r])
                cell.Color = r == 0 ? skin.PanelColor : skin.FieldColor;
    }
}
