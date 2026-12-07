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
    public bool IsActiveAt(DateTimeOffset now) =>
        ExpiresAt is { } deadline ? now < deadline : !DeclaredExpired;
}

public sealed record PromoCodeSnapshot(IReadOnlyList<PromoCode> Codes, string? AlternativeCodesNote);
