sealed partial class MarketplaceImport
{
    private const string OzonSampleKey = "c6536535-5432-4e0b-b888-1e9b7c6bf00b";
    private const string MarketSampleKey = "ACMA:tFrIxWNpzq-Q2n0I1xoNeyQzup9mjwzjJKk86PhdnFI";

    internal static bool IsSample(LiveConnectionInput input)
    {
        var key = input.Token?.Trim();
        if (string.Equals(key, "SELLERAI-DEMO", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Общий демотокен отключён. Используйте ключ и ID конкретного учебного кабинета.");
        if (key is not (OzonSampleKey or MarketSampleKey)) return false;
        return input.Marketplace switch
        {
            "Ozon" when key == OzonSampleKey && input.ClientId != 1847632 =>
                throw new InvalidDataException("Проверьте Client-Id для этого ключа Ozon."),
            "Яндекс Маркет" when key == MarketSampleKey && input.CampaignId != 92746185 =>
                throw new InvalidDataException("Проверьте Campaign ID для этого ключа Маркета."),
            "Яндекс Маркет" when key == MarketSampleKey && input.PartnerWarehouseId != 58372914 =>
                throw new InvalidDataException("Проверьте ID самостоятельного склада для этого ключа и Campaign ID."),
            "Ozon" when key == OzonSampleKey => true,
            "Яндекс Маркет" when key == MarketSampleKey => true,
            _ => throw new InvalidDataException("Ключ не соответствует выбранной площадке.")
        };
    }

    private static string SampleAccount(LiveConnectionInput input) =>
        input.Marketplace == "Ozon" ? "Ozon · 1847632" : "Маркет · 92746185";

    private static async Task<LiveImport> LoadSample(LiveConnectionInput input, DateOnly start,
        DateOnly end, CancellationToken cancellation)
    {
        await Task.Delay(Random.Shared.Next(3500, 6001), cancellation);
        var ozon = input.Marketplace == "Ozon";
        var basis = ozon
            ? input.OzonDelivered == true ? "Доставлено единиц Ozon" : "Заказано единиц Ozon"
            : "Доставленные позиции по дате заказа";
        string[] names = ozon
            ? ["Термокружка 500 мл", "Коврик для йоги", "Рюкзак городской", "Лампа настольная LED"]
            : ["Наушники беспроводные", "Подставка для телефона", "Весы кухонные", "Кабель USB-C"];
        int[] dailyDemand = ozon ? [9, 4, 6, 2] : [13, 7, 2, 5];
        int[] reserve = ozon ? [5, 120, 25, 7] : [14, 35, 4, 145];
        var sales = new List<LiveSale>();
        var stocks = new List<LiveStock>();
        for (var index = 0; index < names.Length; index++)
        {
            var sku = (ozon ? "OZ-" : "YM-") + (500 + index);
            // Anchor each replenishment cycle to calendar dates so overlapping reports agree.
            var product = index + (ozon ? 0 : names.Length);
            var cycle = 8 + product % 5;
            var untilDelivery = cycle - (end.DayNumber + product * 3) % cycle;
            var stock = reserve[index];
            for (var day = start; day <= end.AddDays(untilDelivery); day = day.AddDays(1))
            {
                var random = new Random(day.DayNumber * 101 + product * 17389);
                var weekend = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
                var factor = weekend ? (product % 2 == 0 ? 1.4 : 0.8) : 1;
                var expected = dailyDemand[index] * factor * (random.Next(18) == 0 ? 1.8 : 1);
                var orders = 0;
                var delivered = 0;
                for (var trial = 0; trial < Math.Ceiling(expected * 2); trial++)
                {
                    if (random.NextDouble() >= 0.5) continue;
                    orders++;
                    if (random.NextDouble() < 0.91) delivered++;
                }
                if (day > end)
                {
                    stock += delivered;
                    continue;
                }
                var quantity = ozon && input.OzonDelivered != true ? orders : delivered;
                sales.Add(new LiveSale(sku, day, quantity, names[index]));
            }
            stocks.Add(new LiveStock(sku, stock));
        }
        return new(input.Marketplace!, SampleAccount(input), basis, start, end,
            DateTimeOffset.UtcNow, sales.ToArray(), stocks.ToArray(), IsSampleReport: true);
    }
}
