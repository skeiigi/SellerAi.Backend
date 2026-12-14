using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

record LiveConnectionInput(string? Marketplace, string? Token, long? ClientId, long? CampaignId,
    long? PartnerWarehouseId, int? LeadDays, bool? OzonDelivered);

record LiveSale(string Sku, DateOnly Date, int Quantity, string? Name);
record LiveStock(string Sku, int? Quantity);
record LiveImport(string Marketplace, string Account, string SalesBasis, DateOnly From, DateOnly To,
    DateTimeOffset StockObservedAt, LiveSale[] Sales, LiveStock[] Stocks, bool IsPartial = false, IReadOnlyDictionary<string, string>? ProductTitles = null, bool IsSampleReport = false)
{
    public Observation[] ToObservations(int? leadDays)
    {
        var sales = Sales.ToLookup(row => row.Sku);
        var stock = Stocks.ToDictionary(row => row.Sku, row => row.Quantity);
        return sales.Select(group => group.Key).Concat(stock.Keys).Distinct(StringComparer.Ordinal)
            .SelectMany(sku =>
            {
                var history = sales[sku].ToArray();
                var daily = history.GroupBy(row => row.Date)
                    .ToDictionary(group => group.Key, group => group.Sum(row => row.Quantity));
                var name = history.LastOrDefault(row => !string.IsNullOrWhiteSpace(row.Name))?.Name?.Trim() ?? sku;
                return Enumerable.Range(0, To.DayNumber - From.DayNumber + 1).Select(offset =>
                {
                    var day = From.AddDays(offset);
                    return new Observation(Marketplace, Account, sku, name[..Math.Min(name.Length, 150)], day,
                        daily.GetValueOrDefault(day), day == To ? stock.GetValueOrDefault(sku) : null,
                        leadDays, day == To ? StockObservedAt : null, SalesBasis, FromMarketplaceApi: !IsSampleReport);
                });
            }).ToArray();
    }
}

sealed partial class MarketplaceImport(HttpClient client)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan SalesInterval = TimeSpan.FromSeconds(61);
    private static readonly TimeSpan WbStockInterval = TimeSpan.FromSeconds(21);

    public Task<LiveImport> Load(LiveConnectionInput input, CancellationToken cancellation)
    {
        var token = ValidateSettings(input);
        var end = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3)).DateTime).AddDays(-1);
        var start = end.AddDays(-27);
        if (IsSample(input)) return LoadSample(input, start, end, cancellation);
        return input.Marketplace switch
        {
            "Wildberries" => Wildberries(token, ReadWbToken(token), start, end, cancellation),
            "Ozon" when input.ClientId is > 0 => Ozon(token, input.ClientId.Value,
                input.OzonDelivered == true, start, end, cancellation),
            "Ozon" => throw new InvalidDataException("Укажите Client-Id кабинета Ozon."),
            "Яндекс Маркет" when input.CampaignId is > 0 && input.PartnerWarehouseId is not <= 0 =>
                Yandex(token, input.CampaignId.Value, input.PartnerWarehouseId, start, end, cancellation),
            "Яндекс Маркет" => throw new InvalidDataException("Укажите campaignId и проверьте ID склада."),
            _ => throw new InvalidDataException("Выберите поддерживаемую площадку.")
        };
    }

    private static string ValidateSettings(LiveConnectionInput input)
    {
        var token = input.Token?.Trim();
        if (input.Marketplace == "Wildberries" && token?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
            token = token[7..].Trim();
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096 || token.Any(ch => ch < 33 || ch > 126))
            throw new InvalidDataException("Введите действительный ключ API без пробелов.");
        if (input.LeadDays is < 1 or > 365)
            throw new InvalidDataException("Срок поставки должен быть от 1 до 365 дней.");

        return token;
    }

    public async Task<string> CheckAccess(LiveConnectionInput input, CancellationToken cancellation)
    {
        var token = ValidateSettings(input);
        if (IsSample(input))
        {
            await Task.Delay(Random.Shared.Next(1200, 2201), cancellation);
            return SampleAccount(input);
        }
        switch (input.Marketplace)
        {
            case "Wildberries":
                var access = ReadWbToken(token);
                await Read<System.Text.Json.Nodes.JsonObject>(WbStatistics, "/ping", token, "WB, статистика", cancellation);
                if (access.IsBase)
                {
                    var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
                    return "WB · предпросмотр " + Convert.ToHexString(hash)[..12];
                }
                await Read<System.Text.Json.Nodes.JsonObject>(WbAnalytics, "/ping", token, "WB, аналитика", cancellation);
                var seller = await Read<WbSeller>(WbCommon, "/api/v1/seller-info", token, "WB, кабинет", cancellation);
                return string.IsNullOrWhiteSpace(seller.Sid) ? throw BadResponse("WB, кабинет") : "WB " + seller.Sid;
            case "Ozon" when input.ClientId is > 0:
                var stocks = await Read<OzonStockPage>(OzonHost, "/v4/product/info/stocks", token,
                    "Ozon, остатки", cancellation, new { cursor = "", filter = new { visibility = "ALL" }, limit = 100 }, input.ClientId);
                if (stocks.Items is null) throw BadResponse("Ozon, остатки");
                return "Ozon " + input.ClientId;
            case "Яндекс Маркет" when input.CampaignId is > 0 && input.PartnerWarehouseId is not <= 0:
                var campaign = (await Read<YandexCampaignResponse>(YandexHost, $"/v2/campaigns/{input.CampaignId}",
                    token, "Яндекс Маркет, магазин", cancellation)).Campaign;
                if (campaign?.Id != input.CampaignId) throw BadResponse("Яндекс Маркет, магазин");
                return "Яндекс Маркет " + input.CampaignId;
            default:
                throw new InvalidDataException("Выберите площадку и проверьте параметры кабинета.");
        }
    }

    private async Task<T> Read<T>(string host, string path, string token, string operation,
        CancellationToken cancellation, object? body = null, long? clientId = null, T? noContent = default)
        where T : class
    {
        var isWb = host is WbCommon or WbStatistics or WbAnalytics or WbContent;
        var retried = false;
        while (true)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, host + path);
            request.Headers.TryAddWithoutValidation(isWb ? "Authorization" : "Api-Key", token);
            if (clientId is { } id) request.Headers.TryAddWithoutValidation("Client-Id", id.ToString(CultureInfo.InvariantCulture));
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await client.SendAsync(request, cancellation);
            if (isWb && response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var delay = WbRetryDelay(response, host);
                if (host != WbContent && !retried && delay <= TimeSpan.FromMinutes(2))
                {
                    retried = true;
                    response.Dispose();
                    await Task.Delay(delay, cancellation);
                    continue;
                }

                var minutes = Math.Max(1, (int)Math.Ceiling(delay.TotalMinutes));
                throw new InvalidDataException(
                    $"{operation}: WB вернул HTTP 429. Повторите не раньше чем через {minutes} мин. Данные не сохранены.");
            }

            if (response.StatusCode == HttpStatusCode.NoContent && noContent is not null) return noContent;
            if (!response.IsSuccessStatusCode)
            {
                var reason = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized when host == WbCommon || host == WbStatistics || host == WbAnalytics =>
                        "WB вернул HTTP 401. Скопируйте полный действующий токен из WB Partners и проверьте, не отозван ли он",
                    HttpStatusCode.Forbidden when host == WbStatistics =>
                        "WB вернул HTTP 403. У токена должен быть доступ на чтение к категории «Статистика»",
                    HttpStatusCode.Forbidden when host == WbAnalytics =>
                        "WB вернул HTTP 403. Нужен персональный токен локальной интеграции с доступом на чтение к категории «Аналитика»",
                    HttpStatusCode.Forbidden when host == WbCommon =>
                        "WB вернул HTTP 403. Проверьте тип токена и доступ к реальному кабинету",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "проверьте ключ и разрешения",
                    HttpStatusCode.PaymentRequired => "метод требует дополнительных условий доступа",
                    HttpStatusCode.TooManyRequests => "достигнут лимит запросов, повторите позже",
                    _ => $"HTTP {(int)response.StatusCode}: проверьте ID, схему работы и доступность метода"
                };
                throw new InvalidDataException($"{operation}: {reason}.");
            }
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellation)
                ?? throw new InvalidDataException($"{operation}: получен пустой ответ.");
        }
    }

    private static TimeSpan WbRetryDelay(HttpResponseMessage response, string host)
    {
        if (response.Headers.TryGetValues("X-Ratelimit-Retry", out var values) &&
            int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return TimeSpan.FromSeconds(seconds + 1.0);

        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta && delta > TimeSpan.Zero) return delta + TimeSpan.FromSeconds(1);
        if (retry?.Date is { } date && date > DateTimeOffset.UtcNow)
            return date - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1);
        return host == WbAnalytics ? WbStockInterval : SalesInterval;
    }

    private static InvalidDataException BadResponse(string operation) =>
        new($"{operation}: структура ответа отличается от ожидаемой. Данные не сохранены.");

    private static InvalidDataException PageLimit(string operation) =>
        new($"{operation}: выгрузка не поместилась в лимит одного запуска. Данные не сохранены.");

    private static string QueryPage(string path, int limit, string? next) =>
        path + $"?limit={limit}" + (string.IsNullOrEmpty(next) ? "" : "&pageToken=" + Uri.EscapeDataString(next));

    private static DateOnly ParseDay(string? date, string operation) =>
        date is { Length: >= 10 } && DateOnly.TryParseExact(date[..10], "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : throw BadResponse(operation);

    private static string Sku(long id, string operation) =>
        id > 0 ? id.ToString(CultureInfo.InvariantCulture) : throw BadResponse(operation);
}
