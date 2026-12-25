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
    SourcePage[] Pages,
    string RedemptionUrlTemplate,
    GameId Game = GameId.Unknown)
{
    public static PromoGame ZenlessZoneZero { get; } = new(
        Game: GameId.ZenlessZoneZero,
        Id: "zzz",
        GameName: "Zenless Zone Zero",
        Pages: [new("game8", "Game8", new("https://game8.co/games/Zenless-Zone-Zero/archives/435683")),
            Prydwen("zenless")],
        RedemptionUrlTemplate: "https://zenless.hoyoverse.com/redemption?code={code}&lang=ru-ru");

    public static PromoGame PetitPlanet { get; } = new(
        Game: GameId.PetitPlanet,
        Id: "petit-planet",
        GameName: "Petit Planet",
        Pages: [new("game8", "Game8", new("https://game8.co/games/Petit-Planet/archives/636577")),
            new("petithub", "PetitHub", new("https://petithub.ru/promocodes/"))],
        RedemptionUrlTemplate: "https://planet.hoyoverse.com/ru-ru/redeem?code={code}");

    public static PromoGame GenshinImpact { get; } = new(
        Game: GameId.GenshinImpact,
        Id: "genshin-impact",
        GameName: "Genshin Impact",
        Pages: [new("game8", "Game8", new("https://game8.co/games/Genshin-Impact/archives/304759")),
            Prydwen("genshin-impact")],
        RedemptionUrlTemplate: "https://genshin.hoyoverse.com/ru/gift?code={code}");

    public static PromoGame HonkaiStarRail { get; } = new(
        Game: GameId.HonkaiStarRail,
        Id: "honkai-star-rail",
        GameName: "Honkai: Star Rail",
        Pages: [new("game8", "Game8", new("https://game8.co/games/Honkai-Star-Rail/archives/410296")),
            Prydwen("star-rail")],
        RedemptionUrlTemplate: "https://hsr.hoyoverse.com/gift?code={code}");

    public Uri Game8Url => Pages.Single(page => page.SourceId == "game8").SourceUrl;

    private static SourcePage Prydwen(string path) => new("prydwen", "Prydwen", new($"https://www.prydwen.gg/{path}/codes"));

    /// <summary>Подставляет код в ссылку погашения, предварительно кодируя его для URL.</summary>
    public Uri GetRedemptionUrl(string code) =>
        new(RedemptionUrlTemplate.Replace("{code}", Uri.EscapeDataString(code), StringComparison.Ordinal));
}
