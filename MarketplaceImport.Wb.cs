using System.Text.Json;

sealed partial class MarketplaceImport
{
    private const string WbCommon = "https://common-api.wildberries.ru";
    private const string WbStatistics = "https://statistics-api.wildberries.ru";
    private const string WbAnalytics = "https://seller-analytics-api.wildberries.ru";

    private const string WbContent = "https://content-api.wildberries.ru";

    private static (bool IsBase, bool HasContent) ReadWbToken(string token)
    {
        const string invalid = "WB: вставьте полный токен из раздела «Интеграции по API» кабинета WB Partners.";
        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(part => part.Length == 0 ||
            part.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))))
            throw new InvalidDataException(invalid);

        // These unverified claims are used only for diagnostics. WB validates the signature.
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        try
        {
            using var json = JsonDocument.Parse(Convert.FromBase64String(payload));
            var claims = json.RootElement;
            if (claims.ValueKind != JsonValueKind.Object) throw new InvalidDataException(invalid);
            if (claims.TryGetProperty("t", out var test) && test.ValueKind == JsonValueKind.True)
                throw new InvalidDataException("Это тестовый токен WB. Для загрузки данных нужен токен реального кабинета.");
            if (claims.TryGetProperty("exp", out var exp) && exp.ValueKind == JsonValueKind.Number &&
                exp.TryGetInt64(out var expiry) && expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                throw new InvalidDataException("Срок действия токена WB истёк. Выпустите новый токен в WB Partners.");
            var isBase = claims.TryGetProperty("acc", out var access) && access.ValueKind == JsonValueKind.Number &&
                access.TryGetInt32(out var accessType) && accessType == 1;
            var hasContent = claims.TryGetProperty("s", out var scope) && scope.ValueKind == JsonValueKind.Number &&
                scope.TryGetUInt32(out var mask) && (mask & (1u << 1)) != 0;
            return (isBase, hasContent);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new InvalidDataException(invalid);
        }
    }

    private async Task<LiveImport> Wildberries(string token, (bool IsBase, bool HasContent) access, DateOnly start, DateOnly end, CancellationToken cancellation)
    {
        const string operation = "WB, продажи";
        var preview = access.IsBase;
        if (preview)
        {
            // The one-page preview includes the current Moscow day as provisional data.
            end = end.AddDays(1);
            start = end.AddDays(-6);
        }
        var account = "";
        if (!preview)
        {
            var seller = await Read<WbSeller>(WbCommon, "/api/v1/seller-info", token, "WB, кабинет", cancellation);
            if (string.IsNullOrWhiteSpace(seller.Sid)) throw BadResponse("WB, кабинет");
            account = "WB " + seller.Sid;
        }
        var sales = new Dictionary<string, LiveSale>(StringComparer.Ordinal);
        var cursor = start.ToString("yyyy-MM-dd");
        var cursors = new HashSet<string>(StringComparer.Ordinal) { cursor };
        for (var page = 0; ; page++)
        {
            if (page == 8) throw PageLimit(operation);
            var batch = await Read<WbSale[]>(WbStatistics,
                "/api/v1/supplier/sales?flag=0&dateFrom=" + Uri.EscapeDataString(cursor),
                token, operation, cancellation);
            if (batch.Length == 0) break;
            foreach (var row in batch)
            {
                if (string.IsNullOrWhiteSpace(row.SaleId)) throw BadResponse(operation);
                if (row.SaleId.StartsWith('R')) continue;
                if (!row.SaleId.StartsWith('S')) throw BadResponse(operation);
                var day = ParseDay(row.Date, operation);
                if (day >= start && day <= end)
                    sales[row.SaleId] = new LiveSale(Sku(row.NmId, operation), day, 1, row.SupplierArticle);
            }
            if (preview) break;
            cursor = batch[^1].LastChangeDate ?? throw BadResponse(operation);
            if (!cursors.Add(cursor)) throw BadResponse(operation);
            await Task.Delay(SalesInterval, cancellation);
        }

        if (preview)
            return new("Wildberries", account, "Выкупы WB по дате операции", start, end,
                DateTimeOffset.UtcNow, sales.Values.ToArray(), [], IsPartial: true,
                ProductTitles: access.HasContent && sales.Count > 0 ? await WbTitles(token, cancellation) : null);

        var marketplaceStock = await WbStocks(token, "wb-warehouses", cancellation);
        await Task.Delay(WbStockInterval, cancellation);
        var sellerStock = await WbStocks(token, "seller-warehouses", cancellation);
        var stocks = marketplaceStock.Concat(sellerStock).GroupBy(row => row.Sku)
            .Select(group => new LiveStock(group.Key, group.Sum(row => row.Quantity))).ToArray();
        return new("Wildberries", account, "Выкупы WB по дате операции", start, end,
            DateTimeOffset.UtcNow, sales.Values.ToArray(), stocks);
    }

    private async Task<IReadOnlyDictionary<string, string>?> WbTitles(string token, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var response = await Read<WbCards>(WbContent, "/content/v2/get/cards/list", token,
                "WB, карточки", timeout.Token, new
                {
                    settings = new { cursor = new { limit = 100 }, filter = new { withPhoto = -1 } }
                });
            return (response.Cards ?? []).Where(card => card.NmId > 0 && !string.IsNullOrWhiteSpace(card.Title))
                .DistinctBy(card => card.NmId).ToDictionary(card => Sku(card.NmId, "WB, карточки"), card => card.Title!);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidDataException
            or OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            // Card enrichment is optional; the sales response is usable on its own.
            return null;
        }
    }

    private sealed record WbCards(WbCard[]? Cards);
    private sealed record WbCard(long NmId, string? Title);

    private async Task<LiveStock[]> WbStocks(string token, string report, CancellationToken cancellation)
    {
        const int limit = 10000;
        const string operation = "WB, остатки";
        var rows = new Dictionary<(long NmId, ulong ChrtId, long WarehouseId, string? RegionName), int>();
        var empty = new WbStockResponse(new WbStockData([]));
        for (var offset = 0; ; offset += limit)
        {
            if (offset >= limit * 20) throw PageLimit(operation);
            var response = await Read<WbStockResponse>(WbAnalytics, "/api/analytics/v1/stocks-report/" + report,
                token, operation, cancellation, new { limit, offset }, noContent: empty);
            var items = response.Data?.Items ?? throw BadResponse(operation);
            foreach (var item in items)
            {
                if (item.NmId <= 0 || item.Quantity is null or < 0) throw BadResponse(operation);
                rows[(item.NmId, item.ChrtId, item.WarehouseId, item.RegionName)] = item.Quantity.Value;
            }
            if (items.Length < limit) break;
            await Task.Delay(WbStockInterval, cancellation);
        }

        return rows.GroupBy(row => row.Key.NmId).Select(group =>
            new LiveStock(Sku(group.Key, operation), group.Sum(row => row.Value))).ToArray();
    }

    private sealed record WbSeller(string? Sid);
    private sealed record WbSale(long NmId, string? SaleId, string? Date, string? LastChangeDate, string? SupplierArticle);
    private sealed record WbStockResponse(WbStockData? Data);
    private sealed record WbStockData(WbStockRow[]? Items);
    private sealed record WbStockRow(long NmId, ulong ChrtId, long WarehouseId, string? RegionName, int? Quantity);
}
