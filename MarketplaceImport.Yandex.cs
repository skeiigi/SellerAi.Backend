sealed partial class MarketplaceImport
{
    private const string YandexHost = "https://api.partner.market.yandex.ru";

    private async Task<LiveImport> Yandex(string token, long campaignId, long? partnerWarehouseId,
        DateOnly start, DateOnly end, CancellationToken cancellation)
    {
        const string operation = "Яндекс Маркет, заказы";
        const string stockOperation = "Яндекс Маркет, остатки";
        var campaign = (await Read<YandexCampaignResponse>(YandexHost, $"/v2/campaigns/{campaignId}",
            token, "Яндекс Маркет, магазин", cancellation)).Campaign ?? throw BadResponse("Яндекс Маркет, магазин");
        if (campaign.Id != campaignId) throw BadResponse("Яндекс Маркет, магазин");
        if (partnerWarehouseId.HasValue && (campaign.Business is not { Id: > 0 } ||
            campaign.PlacementType is not ("FBS" or "DBS")))
            throw new InvalidDataException("ID склада партнёра применяется только для FBS, Экспресс и DBS без групп складов.");

        var sales = new List<LiveSale>();
        var seenOrders = new HashSet<long>();
        await YandexPages<YandexOrders>(token, $"/v2/campaigns/{campaignId}/stats/orders", 200,
            new { dateFrom = start, dateTo = end, statuses = new[] { "DELIVERED", "PARTIALLY_DELIVERED" } },
            operation, page =>
            {
                foreach (var order in page.Orders ?? throw BadResponse(operation))
                {
                    if (order.Fake || order.Status is not ("DELIVERED" or "PARTIALLY_DELIVERED")) continue;
                    if (order.Id <= 0) throw BadResponse(operation);
                    if (!seenOrders.Add(order.Id)) continue;
                    var date = ParseDay(order.CreationDate, operation);
                    if (date < start || date > end) continue;
                    foreach (var item in order.Items ?? throw BadResponse(operation))
                    {
                        if (!string.IsNullOrEmpty(item.ShopServiceType)) continue;
                        if (string.IsNullOrWhiteSpace(item.ShopSku) || item.Count is null or < 0)
                            throw BadResponse(operation);
                        sales.Add(new LiveSale(item.ShopSku, date, item.Count.Value, item.OfferName));
                    }
                }
            }, cancellation);

        var stocks = new Dictionary<(long Warehouse, string Sku), int?>();
        void AddOffers(long warehouse, YandexOffer[]? offers)
        {
            foreach (var offer in offers ?? throw BadResponse(stockOperation))
            {
                if (string.IsNullOrWhiteSpace(offer.OfferId)) throw BadResponse(stockOperation);
                var available = (offer.Stocks ?? []).Where(row => row.Type == "AVAILABLE").ToArray();
                if (available.Any(row => row.Count is null or < 0)) throw BadResponse(stockOperation);
                stocks[(warehouse, offer.OfferId)] = available.Length == 0 ? null : available.Sum(row => row.Count);
            }
        }

        if (partnerWarehouseId is { } warehouse)
        {
            await YandexPages<YandexWarehouse>(token, $"/v3/businesses/{campaign.Business!.Id}/offers/stocks", 100,
                new { partnerWarehouseId = warehouse }, stockOperation, page =>
                {
                    if (page.PartnerWarehouseId != warehouse) throw BadResponse(stockOperation);
                    AddOffers(warehouse, page.Offers);
                }, cancellation);
        }
        else
        {
            await YandexPages<YandexStocks>(token, $"/v2/campaigns/{campaignId}/offers/stocks", 100,
                new { }, stockOperation, page =>
                {
                    foreach (var item in page.Warehouses ?? throw BadResponse(stockOperation))
                        AddOffers(item.WarehouseId, item.Offers);
                }, cancellation);
        }

        return new("Яндекс Маркет", "Маркет " + campaignId, "Доставленные позиции по дате заказа",
            start, end, DateTimeOffset.UtcNow, sales.ToArray(), stocks.GroupBy(row => row.Key.Sku)
                .Select(group => new LiveStock(group.Key,
                    group.All(row => row.Value.HasValue) ? group.Sum(row => row.Value) : null)).ToArray());
    }

    private async Task YandexPages<T>(string token, string path, int limit, object body, string operation,
        Action<T> process, CancellationToken cancellation) where T : class, IYandexPage
    {
        string? next = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            if (seen.Count == 100) throw PageLimit(operation);
            var response = await Read<YandexResult<T>>(YandexHost, QueryPage(path, limit, next),
                token, operation, cancellation, body);
            var result = response.Status == "OK" && response.Result is { } value ? value : throw BadResponse(operation);
            process(result);
            next = result.Paging?.NextPageToken;
            if (!string.IsNullOrEmpty(next) && !seen.Add(next)) throw BadResponse(operation);
        } while (!string.IsNullOrEmpty(next));
    }

    private sealed record YandexCampaignResponse(YandexCampaign? Campaign);
    private sealed record YandexCampaign(long Id, YandexBusiness? Business, string? PlacementType);
    private sealed record YandexBusiness(long Id);
    private sealed record YandexResult<T>(string? Status, T? Result);
    private sealed record YandexPaging(string? NextPageToken);
    private interface IYandexPage { YandexPaging? Paging { get; } }
    private sealed record YandexOrders(YandexOrder[]? Orders, YandexPaging? Paging) : IYandexPage;
    private sealed record YandexOrder(long Id, string? CreationDate, string? Status, bool Fake, YandexItem[]? Items);
    private sealed record YandexItem(string? ShopSku, string? OfferName, int? Count, string? ShopServiceType);
    private sealed record YandexStocks(YandexWarehouse[]? Warehouses, YandexPaging? Paging) : IYandexPage;
    private sealed record YandexWarehouse(long WarehouseId, long PartnerWarehouseId, YandexOffer[]? Offers,
        YandexPaging? Paging) : IYandexPage;
    private sealed record YandexOffer(string? OfferId, YandexStock[]? Stocks);
    private sealed record YandexStock(string? Type, int? Count);
}
