using PromoCodeBot.Catalog;

namespace PromoCodeBot.Game8;

internal sealed class Game8Source(Game8PageClient client, Game8PageParser parser) : IPromoCodeSource
{
    public string SourceId => "game8";

    public async Task<PromoCodeSnapshot> ReadSnapshotAsync(PromoCodePair pair, CancellationToken cancellationToken)
    {
        var html = await client.GetHtmlAsync(pair, cancellationToken);
        return parser.Parse(html, pair);
    }
}
