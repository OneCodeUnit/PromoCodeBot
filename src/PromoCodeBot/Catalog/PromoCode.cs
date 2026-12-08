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
    /// <summary>Проверяет, можно ли показывать код в указанный момент с учётом срока и статуса источника.</summary>
    public bool IsActiveAt(DateTimeOffset now) =>
        !DeclaredExpired && (ExpiresAt is null || now < ExpiresAt);
}

public sealed record PromoCodeSnapshot(IReadOnlyList<PromoCode> Codes, string? AlternativeCodesNote);
