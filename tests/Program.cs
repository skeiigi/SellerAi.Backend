using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

var oz = new LiveConnectionInput("Ozon","c6536535-5432-4e0b-b888-1e9b7c6bf00b",1847632,null,null,7,false);
var ym = new LiveConnectionInput("Яндекс Маркет","ACMA:tFrIxWNpzq-Q2n0I1xoNeyQzup9mjwzjJKk86PhdnFI",null,92746185,58372914,7,false);
using var client = new HttpClient(new Fixtures());
var api = new MarketplaceImport(client);
foreach (var invalid in new[]{oz with {ClientId=1}, ym with {CampaignId=2}, ym with {PartnerWarehouseId=null},
    oz with {Token=ym.Token}, oz with {Token="SELLERAI-DEMO"}, ym with {Token="denied"}})
{
    try { await api.CheckAccess(invalid,default); throw new Exception("Invalid credentials accepted"); }
    catch (InvalidDataException) {}
    try { await api.Load(invalid,default); throw new Exception("Invalid credentials loaded"); }
    catch (InvalidDataException) {}
}
var model = DemandModel.Train();
foreach (var input in new[]{oz,ym,oz with {Token="fixture"},ym with {Token="fixture"},ym with {Token="fixture",PartnerWarehouseId=null}})
{
    await api.CheckAccess(input,default);
    var report = await api.Load(input,default);
    var sample = input.Token!="fixture";
    var rows = report.ToObservations(7);
    Observations.Validate(rows);
    if (sample!=report.IsSampleReport || rows.Length!=(sample?112:28) || rows.Any(r=>r.FromMarketplaceApi==sample))
        throw new Exception("Wrong source");
    var daily = Observations.SummarizeSales(rows);
    var products = JsonSerializer.SerializeToElement(Observations.Analyze(rows,model,true));
    var total = products.EnumerateArray().Sum(p=>p.GetProperty("chartHistory").EnumerateArray().Sum(d=>d.GetProperty("Sold").GetInt32()));
    if (daily.Length!=28 || daily.Sum(d=>d.Sold)!=total || total<=0 || (!sample && (total!=17 || rows.Last().Stock!=8)))
        throw new Exception("Unexpected chart or stock");
    Console.WriteLine($"{input.Marketplace} sample={sample}, days={daily.Length}, units={total}");
}

sealed class Fixtures : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var key=req.Headers.GetValues("Api-Key").Single();
        if (key=="denied") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        if (key!="fixture") throw new Exception("Unexpected outgoing key");
        var uri=req.RequestUri!;
        if (uri.Host=="api-seller.ozon.ru" && req.Headers.GetValues("Client-Id").Single()!="1847632") throw new Exception();
        var date=DateTime.UtcNow.AddDays(-3).ToString("yyyy-MM-dd");
        var offers=new[]{new {offerId="42",stocks=new[]{new {type="AVAILABLE",count=8}}}};
        object body=(uri.Host,uri.AbsolutePath) switch
        {
            ("api-seller.ozon.ru","/v1/analytics/data")=>new {result=new {data=new[]{new {dimensions=new[]{new {id="42"},new {id=date}},metrics=new[]{17}}}}},
            ("api-seller.ozon.ru","/v4/product/info/stocks")=>new {items=new[]{new {stocks=new[]{new {sku=42,present=10,reserved=2}}}}},
            ("api.partner.market.yandex.ru","/v2/campaigns/92746185")=>new {campaign=new {id=92746185,business=new {id=3},placementType="FBS"}},
            ("api.partner.market.yandex.ru","/v2/campaigns/92746185/stats/orders")=>new {status="OK",result=new {orders=new[]{new {id=5,creationDate=date,status="DELIVERED",items=new[]{new {shopSku="42",count=17}}}}}},
            ("api.partner.market.yandex.ru","/v3/businesses/3/offers/stocks")=>new {status="OK",result=new {partnerWarehouseId=58372914,offers}},
            ("api.partner.market.yandex.ru","/v2/campaigns/92746185/offers/stocks")=>new {status="OK",result=new {warehouses=new[]{new {warehouseId=1,offers}}}},
            _=>throw new Exception(uri.AbsolutePath)
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(body)});
    }
}
