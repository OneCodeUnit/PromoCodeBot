using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;
using PromoCodeBot.Scheduling;
using PromoCodeBot.Storage;
using PromoCodeBot.Telegram;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace PromoCodeBot.Tests;
public sealed class TelegramCardsTests : TelegramTestContext
{
    [Fact]
    public async Task ZzzWelcomeRendersARewardWithAnImageAsLocalizedPlainText()
    {
        var html = await System.IO.File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "Game8", "zzz-codes.html"), TestContext.Current.CancellationToken);
        var rewardCode = new Game8PageParser().Parse(html, Pair).Codes[0];
        Apply(rewardCode);
        await Callback($"confirm:{Pair.Id}:text");
        using var delivery = CreateDeliveryWorker();
        await delivery.RunOneAsync(TestContext.Current.CancellationToken);

        var welcome = api.Last("sendMessage");
        var text = WebUtility.HtmlDecode(Text(welcome));
        Assert.Contains("<code>3BRINGER1202</code>", text);
        Assert.Contains("🌈 Полихромы ×120", text);
        Assert.DoesNotContain("<a href=", text);
        Assert.DoesNotContain(rewardCode.Rewards[0].ImageUrl!.AbsoluteUri, text);
        Assert.True(welcome.Payload.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());
        Assert.Equal(1, api.Count("sendMessage"));
        Assert.Equal(0, api.Count("sendPhoto"));
        Assert.Empty(store.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public void GenshinRewardsUseTheSameLabelsInAnotherSourceAndSavedCards()
    {
        var pair = PromoCodePair.GenshinImpactGame8 with
        {
            Id = "genshin-second", SourceId = "second", SourceName = "Second", SourceUrl = new Uri("https://example.org/")
        };
        (string Name, string Label)[] rewards =
        [
            ("Primogem", "🌟 Камень Истока"),
            ("Mora", "🪙 Мора"),
            ("Fine Enhancement Ore", "⛏️ Превосходная руда усиления"),
            ("Mystic Enhancement Ore", "💎 Волшебная руда усиления"),
            ("Adventurer's Experience", "📘 Опыт искателя приключений"),
            ("Hero's Wit", "📕 Опыт героя"),
            ("Geode of Replication", "🔮 Жеода воссоздания"),
            ("Bonus", "🎁 Bonus")
        ];
        var code = Code("ALPHA") with
        {
            Rewards = rewards.Select(item => new PromoCodeReward(item.Name, 1000, null)).ToArray()
        };
        var card = Assert.Single(TelegramCards.Render("Codes", pair, SubscriptionFormat.Text, [code]));
        var saved = string.Join("\n", rewards.Select(item =>
            $"{TelegramCards.Escape("🎁")} <a href=\"{pair.SourceUrl}\">{TelegramCards.Escape(item.Name + " ×1,000")}</a>"));
        foreach (var html in new[] { card, TelegramCards.PrepareSavedHtml(pair, saved) })
        {
            Assert.DoesNotContain("<a ", html);
            var text = WebUtility.HtmlDecode(html);
            Assert.All(rewards, item => Assert.Contains($"{item.Label} ×1,000", text));
        }
    }

    [Fact]
    public void SavedGenshinCodeLinksToRussianRedemptionPage()
    {
        const string saved = "<a href=\"https://genshin.hoyoverse.com/en/gift?code=ALPHA\">ALPHA</a>";
        Assert.Equal("<a href=\"https://genshin.hoyoverse.com/ru/gift?code=ALPHA\">ALPHA</a>",
            TelegramCards.PrepareSavedHtml(PromoCodePair.GenshinImpactGame8, saved));
    }

    [Theory]
    [InlineData("Stellar Jade", "💎 Звёздный нефрит")]
    [InlineData("Stellar Jades", "💎 Звёздный нефрит")]
    [InlineData("Fuel", "⛽ Топливо")]
    [InlineData("Refined Aether", "🧪 Очищенный эфир")]
    [InlineData("Traveler's Guide", "📖 Путеводитель путешественника")]
    [InlineData("Credit", "🪙 Кредиты")]
    [InlineData("Credits", "🪙 Кредиты")]
    [InlineData("Bottled Soda", "🎁 Bottled Soda")]
    public void StarRailRewardsAreLocalizedAcrossSourcesAndKeepOnlyTheRedemptionLink(string name, string label)
    {
        var pair = PromoCodePair.HonkaiStarRailGame8;
        var link = $"<a href=\"{pair.GetRedemptionUrl("ALPHA")}\">ALPHA</a>";
        var saved = $"{link}\n{TelegramCards.Escape("🎁")} <a href=\"https://game8.co/item\">{TelegramCards.Escape(name + " ×50")}</a>";
        Assert.Equal($"{link}\n{label} ×50", WebUtility.HtmlDecode(TelegramCards.PrepareSavedHtml(pair, saved)));

        var other = pair with { Id = "hsr-second", SourceId = "second", SourceName = "Second", SourceUrl = new Uri("https://example.org/") };
        var code = Code("ALPHA") with { Rewards = [new PromoCodeReward(name, 50, null)] };
        var card = Assert.Single(TelegramCards.Render("Codes", other, SubscriptionFormat.Link, [code]));
        Assert.Contains($"{link}\n{label} ×50", WebUtility.HtmlDecode(card));
    }

    [Fact]
    public void RewardsArePlainTextInBothFormatsForAnyGameAndSource()
    {
        var otherSource = PetitPlanet with
        {
            Id = "planet-second", SourceId = "second", SourceName = "Second", SourceUrl = new Uri("https://example.org/")
        };
        foreach (var pair in new[] { Pair, PetitPlanet, PromoCodePair.GenshinImpactGame8, PromoCodePair.HonkaiStarRailGame8,
            otherSource, otherSource with { GameName = "Переименованная игра" }, otherSource with { GameName = "Other game", Game = GameId.Unknown } })
        {
            var code = Code("ALPHA") with
            {
                Rewards = [new PromoCodeReward("Quartz", 3, null), new PromoCodeReward("Bonus", 2, null)]
            };
            var draft = TelegramCards.Plan(pair, DeliveryKind.NewCodes, [new(new DeliveryCode(code.Key, 1), code)]);
            var fragment = Assert.Single(Assert.Single(draft.Parts));
            var textCard = Assert.Single(TelegramCards.Render("Codes", pair, SubscriptionFormat.Text, [code]));
            var linkCard = Assert.Single(TelegramCards.Render("Codes", pair, SubscriptionFormat.Link, [code]));

            foreach (var html in new[] { textCard, fragment.Text, linkCard, fragment.Link })
            {
                var markup = XElement.Parse($"<root>{html}</root>");
                var quartz = pair.Game == GameId.PetitPlanet ? "💎 Кварц" : "🎁 Quartz";
                Assert.Contains($"{quartz} ×3\n🎁 Bonus ×2", markup.Value);
                if (html == textCard || html == fragment.Text)
                {
                    Assert.Empty(markup.Elements("a"));
                    Assert.Equal("ALPHA", Assert.Single(markup.Elements("code")).Value);
                }
                else
                {
                    var anchor = Assert.Single(markup.Elements("a"));
                    Assert.Equal(pair.GetRedemptionUrl(code.Code).AbsoluteUri, anchor.Attribute("href")?.Value);
                    Assert.Equal(code.Code, anchor.Value);
                }
            }

            var legacy = $"<a href=\"{TelegramCards.Escape(pair.GetRedemptionUrl(code.Code).AbsoluteUri)}\">ALPHA</a>\n" +
                $"{TelegramCards.Escape("🎁 ")}<a href=\"{TelegramCards.Escape(pair.SourceUrl.AbsoluteUri)}\">{TelegramCards.Escape("Bonus ×2")}</a>";
            var restored = XElement.Parse($"<root>{TelegramCards.PrepareSavedHtml(pair, legacy)}</root>");
            Assert.Contains("🎁 Bonus ×2", restored.Value);
            Assert.Equal(pair.GetRedemptionUrl(code.Code).AbsoluteUri, Assert.Single(restored.Elements("a")).Attribute("href")?.Value);
        }
    }

    [Fact]
    public async Task SavedZzzDeliveryLocalizesRewardsAndKeepsOnlyTheRedemptionLink()
    {
        Apply(Code("ALPHA"));
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Link);
        var job = Assert.Single(store.GetDueImmediateDeliveries(10));
        var redemptionUrl = Pair.GetRedemptionUrl("ALPHA").AbsoluteUri;
        var html = $"<a href=\"{WebUtility.HtmlEncode(redemptionUrl)}\">ALPHA</a>\n" +
            $"{WebUtility.HtmlEncode("📘 ")}<a href=\"https://game8.co/item\">{WebUtility.HtmlEncode("Senior Investigator Log ×1,200")}</a>\n" +
            WebUtility.HtmlEncode("🎁 Energy Transfer Fluid ×2");
        store.PlanDelivery([job], (_, items) => new DeliveryDraft("Welcome",
            [[new DeliveryFragment(items[0].Identity, html, html)]]));

        using var worker = CreateDeliveryWorker(ReopenStore());
        await worker.RunOneAsync(TestContext.Current.CancellationToken);

        var message = XElement.Parse($"<root>{Text(api.Last("sendMessage"))}</root>");
        Assert.Equal(redemptionUrl, Assert.Single(message.Elements("a")).Attribute("href")?.Value);
        Assert.Contains("📕 Журнал эксперта ×1,200\n💧 Жидкий проводник ×2", message.Value);
    }

    [Theory]
    [InlineData("https://game8.co/item")]
    [InlineData("https://elsewhere.example/reward")]
    [InlineData("https://game8.co.example/reward")]
    [InlineData("https://game8.co:8443/reward")]
    [InlineData("https://name@game8.co/reward")]
    public async Task PetitPlanetCatalogAndPersistedDeliveriesKeepRewardsAsPlainText(string href)
    {
        var reward = new PromoCodeReward("Energy & Power", 2, null);
        var code = Code("ALPHA") with { Rewards = [reward] };
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, FirstDay, 1, new PromoCodeSnapshot([code], null)));
        var card = Assert.Single(TelegramCards.Render("Codes", PetitPlanet, SubscriptionFormat.Link, [code]));
        Assert.DoesNotContain(href, card);
        Assert.Contains("Energy &amp; Power", card);

        store.Subscribe(Owner, PetitPlanet.Id, SubscriptionFormat.Link);
        var job = Assert.Single(store.GetDueImmediateDeliveries(10));
        var legacyHtml = $"<a href=\"{PetitPlanet.GetRedemptionUrl(code.Code)}\">ALPHA</a> <a href=\"{href}\">Energy &amp; Power ×2</a>";
        store.PlanDelivery([job], (_, items) => new DeliveryDraft("Welcome",
            [[new DeliveryFragment(items[0].Identity, legacyHtml, legacyHtml)]]));
        using var worker = CreateDeliveryWorker(ReopenStore());
        await worker.RunOneAsync(TestContext.Current.CancellationToken);

        var message = XElement.Parse($"<root>{Text(api.Last("sendMessage"))}</root>");
        Assert.Contains("Energy & Power ×2", message.Value);
        Assert.Equal(PetitPlanet.GetRedemptionUrl(code.Code).AbsoluteUri, Assert.Single(message.Elements("a")).Attribute("href")?.Value);
    }

    [Fact]
    public void CardsSplitLongHtmlWithCompleteTagsAndEmojis()
    {
        var code = Code("ALPHA") with
        {
            Note = string.Concat(Enumerable.Repeat("<&🌟", 1500)),
            Rewards = [new PromoCodeReward("Polychrome", 120, new Uri("https://img.game8.co/icon.png"))]
        };

        var cards = TelegramCards.Render("Коды", Pair, SubscriptionFormat.Text, [code]);

        Assert.True(cards.Count > 1);
        Assert.All(cards, card =>
        {
            var parsed = XElement.Parse($"<root>{card}</root>");
            Assert.InRange(parsed.Value.Length, 1, 4096);
            Assert.InRange(Encoding.UTF8.GetByteCount(card), 1, TelegramCards.HtmlByteLimit);
            Assert.DoesNotContain("�", parsed.Value);
        });
        var text = string.Concat(cards.Select(card => XElement.Parse($"<root>{card}</root>").Value));
        Assert.Contains("🌈 Полихромы ×120", text);
        Assert.EndsWith(code.Note, text);
    }

    [Fact]
    public void CardsAndDeliveryPartsKeepTheSameRewardsWithinTheHtmlByteLimit()
    {
        var pair = PetitPlanet with
        {
            RedemptionUrlTemplate = $"https://example.test/redeem?token={new string('a', 1800)}&code={{code}}"
        };
        var codes = Enumerable.Range(1, 20).Select(index => Code($"CODE{index}") with
        {
            Rewards = [new PromoCodeReward($"Награда {index}", 1, null)]
        }).ToArray();
        var cards = TelegramCards.Render("Коды", pair, SubscriptionFormat.Link, codes);
        var draft = TelegramCards.Plan(pair, DeliveryKind.NewCodes,
            codes.Select(code => new DeliveryItem(new DeliveryCode(code.Key, 1), code)).ToArray());
        var linkedParts = draft.Parts.Select(part => draft.Heading + "\n\n" + string.Join("\n\n", part.Select(item => item.Link))).ToArray();
        var textParts = draft.Parts.Select(part => draft.Heading + "\n\n" + string.Join("\n\n", part.Select(item => item.Text))).ToArray();
        var expectedLinks = codes.Select(code => pair.GetRedemptionUrl(code.Code).AbsoluteUri);

        Assert.True(cards.Count > 1);
        Assert.True(draft.Parts.Length > 1);
        Assert.Equal(expectedLinks, Links(cards));
        Assert.Equal(expectedLinks, Links(linkedParts));
        Assert.Empty(Links(textParts));
        foreach (var parts in new[] { cards, linkedParts, textParts })
        {
            var displayedText = string.Join("\n", parts.Select(part => XElement.Parse($"<root>{part}</root>").Value));
            Assert.All(codes, code => Assert.Contains(Assert.Single(code.Rewards).DisplayText + "\n", displayedText + "\n"));
        }
        Assert.All(cards.Concat(linkedParts).Concat(textParts),
            html => Assert.InRange(Encoding.UTF8.GetByteCount(html), 1, TelegramCards.HtmlByteLimit));

        var oversized = pair with { RedemptionUrlTemplate = $"https://example.test/redeem?token={new string('a', 3000)}&code={{code}}" };
        var fallback = Assert.Single(TelegramCards.Render("Коды", oversized, SubscriptionFormat.Link, [codes[0]]));
        Assert.Contains($"<code>{codes[0].Code}</code>", fallback);
        Assert.DoesNotContain("<a ", fallback);

        var oversizedSaved = "<b>Коды</b>\n" + string.Join("\n", codes.Select(code =>
            $"<a href=\"{TelegramCards.Escape(pair.GetRedemptionUrl(code.Code).AbsoluteUri)}\">{code.Code}</a>"));
        var restored = TelegramCards.PrepareSavedHtml(pair, oversizedSaved);
        Assert.InRange(Encoding.UTF8.GetByteCount(restored), 1, TelegramCards.HtmlByteLimit);
        Assert.Equal("Коды\n" + string.Join("\n", codes.Select(code => code.Code)), restored);

        static IEnumerable<string?> Links(IEnumerable<string> parts) => parts
            .SelectMany(part => XElement.Parse($"<root>{part}</root>").Elements("a"))
            .Select(anchor => anchor.Attribute("href")?.Value);
    }

    [Fact]
    public void SavedLongRewardLinksAreRemovedWithoutRemovingOtherFormatting()
    {
        var pair = PetitPlanet with { GameName = "Other game", Game = GameId.Unknown };
        var codeLink = $"<a href=\"{pair.GetRedemptionUrl("ALPHA")}\">ALPHA</a>";
        var rewards = Enumerable.Range(1, 20).Select(index =>
            $"<a href=\"https://game8.co/items/{index}?description={new string('a', 1800)}\">Reward ×1</a>");
        var legacyHtml = $"<b>Codes</b>\n{codeLink}\n" + string.Join("\n", rewards);
        Assert.True(Encoding.UTF8.GetByteCount(legacyHtml) > TelegramCards.HtmlByteLimit);

        var restored = TelegramCards.PrepareSavedHtml(pair, legacyHtml);

        Assert.Equal($"<b>Codes</b>\n{codeLink}\n" + string.Join("\n", Enumerable.Repeat("Reward ×1", 20)), restored);
    }
}
