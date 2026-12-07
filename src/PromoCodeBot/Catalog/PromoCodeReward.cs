using System.Globalization;

namespace PromoCodeBot.Catalog;

public sealed record PromoCodeReward(string Name, long Quantity, Uri? Url, Uri? ImageUrl)
{
    public string DisplayText => $"{Name} ×{Quantity.ToString("N0", CultureInfo.InvariantCulture)}";
}
