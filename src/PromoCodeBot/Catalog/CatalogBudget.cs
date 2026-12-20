namespace PromoCodeBot.Catalog;

internal sealed class CatalogBudget(string source)
{
    private long size;

    public void Add(PromoCode code, int codeCount)
    {
        if (code.Rewards.Count > 50 || code.Rewards.Any(reward => reward.Name.Length > 256) ||
            code.Note?.Length > 8192 || code.Region?.Length > 256)
        {
            throw new InvalidDataException($"{source} reward or note exceeds the limit.");
        }

        size += code.Code.Length + (code.Region?.Length ?? 0) + (code.Note?.Length ?? 0) +
            code.Rewards.Sum(reward => reward.Name.Length + 32);
        if (size > 128 * 1024 || codeCount > 500)
        {
            throw new InvalidDataException($"{source} catalog exceeds the delivery budget.");
        }
    }
}
