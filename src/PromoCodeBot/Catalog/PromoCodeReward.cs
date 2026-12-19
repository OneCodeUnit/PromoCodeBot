using System.Globalization;

namespace PromoCodeBot.Catalog;

public sealed record PromoCodeReward(string Name, long Quantity, Uri? ImageUrl)
{
    /// <summary>Возвращает название награды и количество с разделителями разрядов.</summary>
    public string DisplayText => $"{Name} ×{Quantity.ToString("N0", CultureInfo.InvariantCulture)}";
}
