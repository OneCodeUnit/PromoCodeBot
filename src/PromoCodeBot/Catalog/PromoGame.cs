namespace PromoCodeBot.Catalog;

public enum GameId
{
    Unknown,
    ZenlessZoneZero,
    PetitPlanet,
    GenshinImpact,
    HonkaiStarRail
}

public sealed record SourcePage(string SourceId, string SourceName, Uri SourceUrl);

public sealed record PromoGame(
    string Id,
    string GameName,
    string SourceId,
    string SourceName,
    Uri SourceUrl,
    string RedemptionUrlTemplate,
    GameId Game = GameId.Unknown)
{
    public static PromoGame ZenlessZoneZero { get; } = new(
        Game: GameId.ZenlessZoneZero,
        Id: "zzz-game8",
        GameName: "Zenless Zone Zero",
        SourceId: "game8",
        SourceName: "Game8",
        SourceUrl: new Uri("https://game8.co/games/Zenless-Zone-Zero/archives/435683"),
        RedemptionUrlTemplate: "https://zenless.hoyoverse.com/redemption?code={code}&lang=ru-ru");

    public static PromoGame PetitPlanet { get; } = new(
        Game: GameId.PetitPlanet,
        Id: "petit-planet-game8",
        GameName: "Petit Planet",
        SourceId: "game8",
        SourceName: "Game8",
        SourceUrl: new Uri("https://game8.co/games/Petit-Planet/archives/636577"),
        RedemptionUrlTemplate: "https://planet.hoyoverse.com/ru-ru/redeem?code={code}");

    public static PromoGame GenshinImpact { get; } = new(
        Game: GameId.GenshinImpact,
        Id: "genshin-impact-game8",
        GameName: "Genshin Impact",
        SourceId: "game8",
        SourceName: "Game8",
        SourceUrl: new Uri("https://game8.co/games/Genshin-Impact/archives/304759"),
        RedemptionUrlTemplate: "https://genshin.hoyoverse.com/ru/gift?code={code}");

    public static PromoGame HonkaiStarRail { get; } = new(
        Game: GameId.HonkaiStarRail,
        Id: "honkai-star-rail-game8",
        GameName: "Honkai: Star Rail",
        SourceId: "game8",
        SourceName: "Game8",
        SourceUrl: new Uri("https://game8.co/games/Honkai-Star-Rail/archives/410296"),
        RedemptionUrlTemplate: "https://hsr.hoyoverse.com/gift?code={code}");

    public SourcePage[] Pages => Game switch
    {
        GameId.ZenlessZoneZero => [Game8Page, Prydwen("zenless")],
        GameId.HonkaiStarRail => [Game8Page, Prydwen("star-rail")],
        GameId.GenshinImpact => [Game8Page, Prydwen("genshin-impact")],
        GameId.PetitPlanet => [Game8Page, new("petithub", "PetitHub", new("https://petithub.ru/promocodes/"))],
        _ => [Game8Page]
    };

    private SourcePage Game8Page => new(SourceId, SourceName, SourceUrl);
    private static SourcePage Prydwen(string path) => new("prydwen", "Prydwen", new($"https://www.prydwen.gg/{path}/codes"));

    /// <summary>Подставляет код в ссылку погашения, предварительно кодируя его для URL.</summary>
    public Uri GetRedemptionUrl(string code) =>
        new(RedemptionUrlTemplate.Replace("{code}", Uri.EscapeDataString(code), StringComparison.Ordinal));
}
