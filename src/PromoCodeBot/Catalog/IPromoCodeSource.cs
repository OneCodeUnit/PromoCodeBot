namespace PromoCodeBot.Catalog;

internal interface IPromoCodeSource
{
    string SourceId { get; }

    /// <summary>Загружает и проверяет полный снимок каталога для пары.</summary>
    /// <exception cref="HttpRequestException">Ошибка запроса к источнику.</exception>
    /// <exception cref="InvalidDataException">Ответ источника неполон или не соответствует ожидаемому формату.</exception>
    Task<PromoCodeSnapshot> ReadSnapshotAsync(PromoCodePair pair, CancellationToken cancellationToken);
}
