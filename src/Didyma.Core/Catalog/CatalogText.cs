namespace Didyma.Core.Catalog;

/// <summary>Text from the catalog made fit for a tooltip.</summary>
public static class CatalogText
{
    /// <summary>The longest description kept: a tooltip is no place for a manual.</summary>
    public const int MaxDescription = 500;

    /// <summary>Trimmed, and cut at a word with "…" when longer than <paramref name="max"/>; null when empty.</summary>
    public static string? Description(string? text, int max = MaxDescription)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text!.Length <= max) return text;
        var cut = text.LastIndexOf(' ', max - 1);
        return text.Substring(0, cut > max / 2 ? cut : max - 1).TrimEnd() + "…";
    }
}
