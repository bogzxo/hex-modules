namespace Hex.Core;

/// <summary>The source of the cells round the one being edited, in notebook order and bounded for the prompt.</summary>
internal sealed record PredictionNotebookContext(string Before, string After);
