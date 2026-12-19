namespace PromoCodeBot.Catalog;

public enum GameId
{
    Unknown,
    ZenlessZoneZero,
    PetitPlanet,
    GenshinImpact,
    HonkaiStarRail
}

public sealed record PromoCodePair(
    string Id,
    string GameName,
    string SourceId,
    string SourceName,
    Uri SourceUrl,
    string RedemptionUrlTemplate,
    GameId Game = GameId.Unknown)
{
    public static PromoCodePair ZenlessZoneZeroGame8 { get; } = new(
        Game: GameId.ZenlessZoneZero,
        Id: "zzz-game8",
        GameName: "Zenless Zone Zero",
        SourceId: "game8",
        SourceName: "Game8",
        SourceUrl: new Uri("https://game8.co/games/Zenless-Zone-Zero/archives/435683"),
        RedemptionUrlTemplate: "https://zenless.hoyoverse.com/redemption?code={code}&lang=ru-ru");

    public static PromoCodePair PetitPlanetGame8 { get; } = new(
        Game: GameId.PetitPlanet,
        Id: "petit-planet-game8",
        GameName: "Petit Planet",
        SourceId: "game8",
        SourceName: "Game8",
        SourceUrl: new Uri("https://game8.co/games/Petit-Planet/archives/636577"),
        RedemptionUrlTemplate: "https://planet.hoyoverse.com/ru-ru/redeem?code={code}");

    public static PromoCodePair GenshinImpactGame8 { get; } = new(
        Game: GameId.GenshinImpact,
        Id: "genshin-impact-game8",
        GameName: "Genshin Impact",
        SourceId: "game8",
        SourceName: "Game8",
        SourceUrl: new Uri("https://game8.co/games/Genshin-Impact/archives/304759"),
        RedemptionUrlTemplate: "https://genshin.hoyoverse.com/ru/gift?code={code}");

    public static PromoCodePair HonkaiStarRailGame8 { get; } = new(
        Game: GameId.HonkaiStarRail,
        Id: "honkai-star-rail-game8",
        GameName: "Honkai: Star Rail",
        SourceId: "game8",
        SourceName: "Game8",
        SourceUrl: new Uri("https://game8.co/games/Honkai-Star-Rail/archives/410296"),
        RedemptionUrlTemplate: "https://hsr.hoyoverse.com/gift?code={code}");

    /// <summary>Подставляет код в ссылку погашения, предварительно кодируя его для URL.</summary>
    public Uri GetRedemptionUrl(string code) =>
        new(RedemptionUrlTemplate.Replace("{code}", Uri.EscapeDataString(code), StringComparison.Ordinal));
}
