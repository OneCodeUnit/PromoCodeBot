using PromoCodeBot.Catalog;

namespace PromoCodeBot.Telegram;

internal static class RewardLocalization
{
    private static readonly Dictionary<string, (string Name, string Emoji)> ZzzRewards = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Polychrome"] = ("Полихромы", "🌈"),
        ["Denny"] = ("Денни", "🪙"),
        ["Official Investigator Log"] = ("Журнал специалиста", "📘"),
        ["Senior Investigator Log"] = ("Журнал эксперта", "📕"),
        ["W-Engine Energy Module"] = ("Энергомодуль амплификатора", "🔋"),
        ["W-Engine Power Supply"] = ("Источник питания амплификатора", "🔌"),
        ["Concentrated Cooling Fluid"] = ("Концентрированный хладагент", "🧊"),
        ["Energy Transfer Fluid"] = ("Жидкий проводник", "💧"),
        ["Bangboo System Widget"] = ("Виджет системы банбу", "🤖"),
        ["Bangboo Algorithm Module"] = ("Алгоритмический модуль банбу", "💾"),
        ["Ether Plating Agent"] = ("Эфирное покрытие", "✨"),
        ["Crystallized Plating Agent"] = ("Кристаллическое покрытие", "💎")
    };
    private static readonly Dictionary<string, (string Name, string Emoji)> GenshinRewards = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Primogem"] = ("Камень Истока", "🌟"),
        ["Mora"] = ("Мора", "🪙"),
        ["Fine Enhancement Ore"] = ("Превосходная руда усиления", "⛏️"),
        ["Mystic Enhancement Ore"] = ("Волшебная руда усиления", "💎"),
        ["Adventurer's Experience"] = ("Опыт искателя приключений", "📘"),
        ["Hero's Wit"] = ("Опыт героя", "📕"),
        ["Geode of Replication"] = ("Жеода воссоздания", "🔮")
    };
    private static readonly Dictionary<string, (string Name, string Emoji)> StarRailRewards = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Stellar Jade"] = ("Звёздный нефрит", "💎"),
        ["Stellar Jades"] = ("Звёздный нефрит", "💎"),
        ["Fuel"] = ("Топливо", "⛽"),
        ["Refined Aether"] = ("Очищенный эфир", "🧪"),
        ["Traveler's Guide"] = ("Путеводитель путешественника", "📖"),
        ["Credit"] = ("Кредиты", "🪙"),
        ["Credits"] = ("Кредиты", "🪙")
    };
    private static readonly Dictionary<string, (string Name, string Emoji)> PetitPlanetRewards = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Quartz"] = ("Кварц", "💎"),
        ["Dough"] = ("Монетка", "🪙"),
        ["Broken Seashell"] = ("Ракушка", "🐚"),
        ["Broken Wood"] = ("Щепка", "🪓"),
        ["Stone"] = ("Камень", "🪨"),
        ["Iron Ore"] = ("Железная жеода", "⛏️"),
        ["Raw Timber"] = ("Бревно", "🪵"),
        ["Flamewood"] = ("Огнедерево", "🔥"),
        ["Sea Whistle"] = ("Морской рожок", "📯"),
        ["Lucasprout"] = ("Росток Луки", "🌱"),
        ["Curio Sea Whistle"] = ("Чудесный морской рожок", "🎺")
    };

    internal static IReadOnlyDictionary<string, (string Name, string Emoji)>? For(GameId game) => game switch
    {
        GameId.ZenlessZoneZero => ZzzRewards,
        GameId.GenshinImpact => GenshinRewards,
        GameId.HonkaiStarRail => StarRailRewards,
        GameId.PetitPlanet => PetitPlanetRewards,
        _ => null
    };
}
