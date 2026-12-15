using System.Text.Json;

record Observation(string Marketplace, string Account, string Sku, string Name,
    DateOnly Date, int? Sold, int? Stock, int? LeadDays, DateTimeOffset? StockObservedAt = null, string? SalesBasis = null,
    bool? FromMarketplaceApi = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public (string Marketplace, string Account, string Sku, DateOnly Date) Key =>
        (Marketplace, Account, Sku, Date);
}

static class Observations
{
    public static void Validate(Observation[]? rows, int maximum = 20000)
    {
        if (rows is null || rows.Length < 1 || rows.Length > maximum)
            throw new InvalidDataException($"Добавьте от 1 до {maximum:N0} строк.");
        var keys = new HashSet<(string, string, string, DateOnly)>();
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row is null || row.Marketplace is not ("Wildberries" or "Ozon" or "Яндекс Маркет")
                || !ValidText(row.Account) || !ValidText(row.Sku, 255) || !ValidText(row.Name)
                || row.Date.Year is < 2000 or > 2099 || row.Sold is < 0 or > 10000000
                || row.Stock is < 0 or > 10000000 || row.LeadDays is < 1 or > 365)
                throw new InvalidDataException($"Строка {i + 1}: проверьте площадку, товар, дату и числовые поля.");
            if (!keys.Add(row.Key))
                throw new InvalidDataException($"Строка {i + 1}: повторяется дата для товара в одном кабинете.");
        }
    }

    static bool ValidText(string? value, int limit = 150) => !string.IsNullOrWhiteSpace(value) && value.Length <= limit
        && value == value.Trim();

    public static object[] Analyze(Observation[] rows, DemandModel model, bool includeChart = false)
    {
        return rows.GroupBy(row => (row.Marketplace, row.Account, row.Sku)).Select(group =>
        {
            var recent = group.OrderByDescending(row => row.Date).Take(14).Reverse().ToArray();
            var last = recent[^1];
            var complete = recent.Length == 14 && last.Date.DayNumber - recent[0].Date.DayNumber == 13
                && recent.All(row => row.Sold.HasValue);
            var history = complete ? recent.Select(row => row.Sold!.Value).ToArray() : null;
            var ranges = history is null ? ((ForecastRange Week, ForecastRange Fortnight)?)null : model.Forecast(history);
            double? daily = history is null ? null : Math.Round(model.Predict(history), 2);
            int? forecast = ranges?.Fortnight.Estimate;
            int? replenish = forecast.HasValue && last.Stock.HasValue && last.LeadDays is <= 14
                ? Math.Max(0, forecast.Value - last.Stock.Value) : null;
            int? demandUntilDelivery = ranges is { } demand && last.LeadDays is { } days && days <= 14
                ? (int)Math.Ceiling(days <= 7
                    ? demand.Week.Estimate * days / 7.0
                    : demand.Week.Estimate + (demand.Fortnight.Estimate - demand.Week.Estimate) * (days - 7) / 7.0)
                : null;
            int? unitsAtRisk = demandUntilDelivery.HasValue && last.Stock.HasValue
                ? Math.Max(0, demandUntilDelivery.Value - last.Stock.Value) : null;
            bool? risk = unitsAtRisk.HasValue ? unitsAtRisk.Value > 0 : null;
            var issue = !complete ? "Нужны продажи за 14 календарных дней подряд."
                : last.Stock is null || last.LeadDays is null ? "Укажите остаток и срок поставки для последней даты."
                : last.LeadDays > 14 ? "Срок поставки выходит за горизонт прогноза." : null;
            return (object)new
            {
                last.Marketplace, last.Account, last.Sku, last.Name, last.Stock, last.LeadDays, last.StockObservedAt, last.SalesBasis,
                asOf = last.Date, forecastFrom = complete ? last.Date.AddDays(1) : (DateOnly?)null,
                forecastTo = complete ? last.Date.AddDays(14) : (DateOnly?)null,
                daily, forecast, sevenDayForecast = ranges?.Week, fourteenDayForecast = ranges?.Fortnight,
                replenish, demandUntilDelivery, unitsAtRisk, risk, issue,
                chartHistory = includeChart ? group.OrderBy(row => row.Date).Select(row => new { row.Date, row.Sold, row.SalesBasis }).ToArray() : null,
                history = recent.Select(row => new { row.Date, row.Sold }).ToArray()
            };
        }).ToArray();
    }

    public static SalesDay[] SummarizeSales(Observation[] rows) =>
        rows.GroupBy(row => (row.Date, row.Marketplace, row.SalesBasis))
            .OrderBy(group => group.Key.Date)
            .ThenBy(group => group.Key.Marketplace, StringComparer.Ordinal)
            .Select(group =>
            {
                var known = group.Where(row => row.Sold.HasValue).ToArray();
                return new SalesDay(group.Key.Date, group.Key.Marketplace,
                    known.Length == 0 ? null : known.Sum(row => (long)row.Sold!.Value),
                    known.Length, group.Count() - known.Length, group.Key.SalesBasis);
            }).ToArray();

    public static Observation[] Demo()
    {
        var end = new DateOnly(2026, 11, 26);
        return new[] {
            ("Ozon", "OZ-204", "Термокружка 500 мл", 32, 10, 5, 14),
            ("Яндекс Маркет", "YM-312", "Настольная лампа", 152, 12, 4, 14),
            ("Ozon", "OZ-401", "Чехол для планшета", 16, 6, 2, 6)
        }.SelectMany(item => Enumerable.Range(0, item.Item7).Select(index =>
            new Observation(item.Item1, "Демо", item.Item2, item.Item3,
                end.AddDays(index - item.Item7 + 1), item.Item6 + index % 3 - 1,
                index == item.Item7 - 1 ? item.Item4 : null, item.Item5))).ToArray();
    }
}

record SalesDay(DateOnly Date, string Marketplace, long? Sold, int KnownRows, int UnknownRows, string? SalesBasis);

sealed class ObservationStore(string path)
{
    private readonly object gate = new();

    public Observation[] ReadForAnalytics() => Read().Where(row => row.Marketplace != "Wildberries"
        || row.FromMarketplaceApi == true
        // Earlier live imports already carried this account prefix and sales basis.
        || (row.FromMarketplaceApi is null && row.Account.StartsWith("WB ", StringComparison.Ordinal)
            && row.SalesBasis == "Выкупы WB по дате операции")).ToArray();

    private Observation[] Read()
    {
        lock (gate)
            return File.Exists(path) ? JsonSerializer.Deserialize<Observation[]>(File.ReadAllText(path))! : [];
    }

    public void Merge(Observation[] rows)
    {
        lock (gate)
        {
            var merged = Read().ToDictionary(row => row.Key);
            foreach (var row in rows)
            {
                if (merged.TryGetValue(row.Key, out var previous) && previous.StockObservedAt is { } old &&
                    row.StockObservedAt is { } incoming && old > incoming) continue;
                merged[row.Key] = row;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(merged.Values));
            File.Move(temporary, path, overwrite: true);
        }
    }
}
