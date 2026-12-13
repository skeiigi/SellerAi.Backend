record WbPreviewItem(string Sku, string? Name, string? VendorCode, int Quantity, DateOnly LatestSale);
record WbPreviewDay(DateOnly Date, int Quantity);

sealed class WbSalesPreview(LiveImport import)
{
    public DateOnly From { get; } = import.From;
    public DateOnly To { get; } = import.To;

    public WbPreviewItem[] Items { get; } = import.Sales.GroupBy(sale => sale.Sku).Select(group =>
        new WbPreviewItem(group.Key, import.ProductTitles?.GetValueOrDefault(group.Key),
            group.LastOrDefault(sale => !string.IsNullOrWhiteSpace(sale.Name))?.Name,
            group.Sum(sale => sale.Quantity), group.Max(sale => sale.Date)))
        .OrderByDescending(item => item.LatestSale).ThenByDescending(item => item.Quantity)
        .ThenBy(item => item.Sku, StringComparer.Ordinal).ToArray();

    public object? AdviceContext(string? sku)
    {
        var selected = string.IsNullOrEmpty(sku) ? null : Items.FirstOrDefault(item => item.Sku == sku);
        if (!string.IsNullOrEmpty(sku) && selected is null) return null;
        var sales = selected is null ? import.Sales : import.Sales.Where(sale => sale.Sku == selected.Sku).ToArray();
        var byQuantity = Items.OrderByDescending(item => item.Quantity).ToArray();
        var topQuantity = byQuantity.FirstOrDefault()?.Quantity;
        var leaders = byQuantity.Where(item => item.Quantity == topQuantity).Take(10).ToArray();
        return new
        {
            source = "Первая страница предварительных выкупов WB",
            coverage = "Неполная выборка. Текущий день не завершён. Отсутствие записи не означает ноль.",
            From, To,
            totalUnits = sales.Length,
            totalProducts = Items.Length,
            selected,
            daily = sales.GroupBy(sale => sale.Date).OrderBy(group => group.Key)
                .Select(group => new WbPreviewDay(group.Key, group.Sum(sale => sale.Quantity))).ToArray(),
            leaders = selected is null ? leaders : [],
            items = selected is null ? byQuantity.Take(30).ToArray() : [selected]
        };
    }
}
