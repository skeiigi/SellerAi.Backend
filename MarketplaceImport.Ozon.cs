using System.Text.Json.Serialization;

sealed partial class MarketplaceImport
{
    private const string OzonHost = "https://api-seller.ozon.ru";

    private async Task<LiveImport> Ozon(string token, long clientId, bool delivered,
        DateOnly start, DateOnly end, CancellationToken cancellation)
    {
        const string operation = "Ozon, аналитика";
        const int limit = 1000;
        var metric = delivered ? "delivered_units" : "ordered_units";
        var sales = new Dictionary<(string Sku, DateOnly Date), LiveSale>();
        for (var offset = 0; ; offset += limit)
        {
            if (offset >= limit * 10) throw PageLimit(operation);
            var page = await Read<OzonAnalytics>(OzonHost, "/v1/analytics/data", token, operation, cancellation,
                new { date_from = start, date_to = end, metrics = new[] { metric }, dimension = new[] { "sku", "day" },
                    filters = Array.Empty<object>(), sort = new[] { new { key = metric, order = "DESC" } }, limit, offset },
                clientId);
            var rows = page.Result?.Data ?? throw BadResponse(operation);
            foreach (var row in rows)
            {
                if (row.Dimensions is not { Length: 2 } dimensions || row.Metrics is not { Length: 1 } values
                    || string.IsNullOrWhiteSpace(dimensions[0].Id) || !double.IsFinite(values[0]) || values[0] is < 0 or > 10000000
                    || values[0] != Math.Truncate(values[0])) throw BadResponse(operation);
                var sku = dimensions[0].Id!;
                var day = ParseDay(dimensions[1].Id, operation);
                if (day >= start && day <= end &&
                    !sales.TryAdd((sku, day), new LiveSale(sku, day, (int)values[0], dimensions[0].Name)))
                    throw BadResponse(operation);
            }
            if (rows.Length < limit) break;
            await Task.Delay(SalesInterval, cancellation);
        }

        var stocks = new Dictionary<(long Sku, string? Type, string? ShipmentType), int>();
        var cursor = "";
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            if (cursors.Count == 100) throw PageLimit("Ozon, остатки");
            if (!cursors.Add(cursor)) throw BadResponse("Ozon, остатки");
            var page = await Read<OzonStockPage>(OzonHost, "/v4/product/info/stocks", token,
                "Ozon, остатки", cancellation, new { cursor, filter = new { visibility = "ALL" }, limit }, clientId);
            foreach (var item in page.Items ?? throw BadResponse("Ozon, остатки"))
            {
                foreach (var stock in item.Stocks ?? throw BadResponse("Ozon, остатки"))
                {
                    if (stock.Sku <= 0 || stock.Present is null or < 0 || stock.Reserved is null or < 0)
                        throw BadResponse("Ozon, остатки");
                    stocks[(stock.Sku, stock.Type, stock.ShipmentType)] =
                        Math.Max(0, stock.Present.Value - stock.Reserved.Value);
                }
            }
            cursor = page.Cursor ?? "";
        } while (cursor.Length > 0);

        return new("Ozon", "Ozon " + clientId, delivered ? "Доставлено единиц Ozon" : "Заказано единиц Ozon",
            start, end, DateTimeOffset.UtcNow, sales.Values.ToArray(),
            stocks.GroupBy(row => row.Key.Sku).Select(group =>
                new LiveStock(Sku(group.Key, "Ozon, остатки"), group.Sum(row => row.Value))).ToArray());
    }

    private sealed record OzonAnalytics(OzonAnalyticsData? Result);
    private sealed record OzonAnalyticsData(OzonMetricRow[]? Data);
    private sealed record OzonMetricRow(OzonDimension[]? Dimensions, double[]? Metrics);
    private sealed record OzonDimension(string? Id, string? Name);
    private sealed record OzonStockPage(OzonStockItem[]? Items, string? Cursor);
    private sealed record OzonStockItem(OzonStock[]? Stocks);
    private sealed record OzonStock(long Sku, int? Present, int? Reserved, string? Type,
        [property: JsonPropertyName("shipment_type")] string? ShipmentType);
}
