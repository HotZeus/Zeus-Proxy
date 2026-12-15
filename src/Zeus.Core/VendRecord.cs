namespace Zeus.Core;

/// <summary>
/// One vending machine as a Zeus user saw it (the /find network). Price as Growtopia stores it:
/// above 0 = that many World Locks for one item; below 0 = that many items for one World Lock.
/// </summary>
public sealed record VendRecord(string World, int X, int Y, int Item, int Price, long Seen)
{
    /// <summary>World Locks for one item (for sorting cheapest first).</summary>
    public double CostPerItem => Price > 0 ? Price : 1.0 / -Price;

    /// <summary>"5 WL / adet" or "1 WL = 20 adet".</summary>
    public string PriceText => Price > 0 ? $"{Price} WL / adet" : $"1 WL = {-Price} adet";

    /// <summary>How long ago it was seen, in plain Turkish ("3 dk önce", "2 sa önce", "4 gün önce").</summary>
    public string AgeText(long now)
    {
        long seconds = Math.Max(0, now - Seen);
        return seconds < 3600 ? $"{Math.Max(1, seconds / 60)} dk önce" : seconds < 86400 ? $"{seconds / 3600} sa önce" : $"{seconds / 86400} gün önce";
    }
}
