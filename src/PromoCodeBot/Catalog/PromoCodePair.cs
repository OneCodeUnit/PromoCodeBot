namespace PromoCodeBot.Catalog;

public sealed record PromoCodePair(
    string Id,
    string GameName,
    string SourceId,
    string SourceName,
    Uri SourceUrl,
    string RedemptionUrlTemplate)
{
    public static PromoCodePair ZenlessZoneZeroGame8 { get; } = new(
        Id: "zzz-game8",
        GameName: "Zenless Zone Zero",
        SourceId: "game8",
        SourceName: "Game8",
        SourceUrl: new Uri("https://game8.co/games/Zenless-Zone-Zero/archives/435683"),
        RedemptionUrlTemplate: "https://zenless.hoyoverse.com/redemption?code={code}&lang=ru-ru");

    public static PromoCodePair PetitPlanetGame8 { get; } = new(
        Id: "petit-planet-game8",
        GameName: "Petit Planet",
        SourceId: "game8",
        SourceName: "Game8",
        SourceUrl: new Uri("https://game8.co/games/Petit-Planet/archives/636577"),
        RedemptionUrlTemplate: "https://planet.hoyoverse.com/ru-ru/redeem?code={code}");

    /// <summary>Подставляет код в ссылку погашения, предварительно кодируя его для URL.</summary>
    public Uri GetRedemptionUrl(string code) =>
        new(RedemptionUrlTemplate.Replace("{code}", Uri.EscapeDataString(code), StringComparison.Ordinal));
}
