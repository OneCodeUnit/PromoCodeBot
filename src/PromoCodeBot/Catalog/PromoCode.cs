namespace PromoCodeBot.Catalog;

[Flags]
public enum PromoCodeSection
{
    Active = 1,
    Livestream = 2
}

public sealed record PromoCode(
    string Code,
    string Key,
    string? Region,
    IReadOnlyList<PromoCodeReward> Rewards,
    PromoCodeSection Sections,
    string? Note,
    DateTimeOffset? ExpiresAt,
    bool DeclaredExpired)
{
    public string[] Sources { get; init; } = [];

    /// <summary>Дата добавления по данным источника в формате MM-dd, без года.</summary>
    public string? SourceDateAdded { get; init; }

    /// <summary>Проверяет, можно ли показывать код в указанный момент с учётом срока и статуса источника.</summary>
    public bool IsActiveAt(DateTimeOffset now) =>
        !DeclaredExpired && (ExpiresAt is null || now < ExpiresAt);
}

public sealed record PromoCodeSnapshot(IReadOnlyList<PromoCode> Codes, string? AlternativeCodesNote)
{
    // При недоступности Game8 отсутствие примечания не означает, что оно удалено.
    public bool PreserveAlternativeCodesNote { get; init; }

    public IReadOnlyCollection<string> ArchivedKeys { get; init; } = [];
}
