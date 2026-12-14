using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, 5080);
    options.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
});
builder.Services.AddHttpClient<MarketplaceImport>(client => client.Timeout = TimeSpan.FromSeconds(45))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RedactLoggedHeaders(["Authorization", "Api-Key"]);
var dataDirectory = Path.Combine(builder.Environment.ContentRootPath, "App_Data");
var workspace = new Workspace(Path.Combine(dataDirectory, "workspace.json"));
builder.Services.AddDataProtection().SetApplicationName("SellerAi")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));
builder.Services.AddAuthentication("Cookies").AddCookie(options =>
{
    options.Cookie.Name = "SellerAi.Session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddFixedWindowLimiter("auth", limiter =>
    {
        limiter.PermitLimit = 12;
        limiter.Window = TimeSpan.FromMinutes(1);
    });
});
builder.Services.AddMemoryCache();
builder.Services.AddHostedService<OllamaService>();
builder.Services.AddHttpClient<ProductAdvisor>(client =>
{
    client.BaseAddress = new Uri("http://127.0.0.1:11434");
    client.Timeout = TimeSpan.FromSeconds(90);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseProxy = false
});
var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Host.Host is not ("localhost" or "127.0.0.1"))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    await next(context);
});


var model = DemandModel.Train();
workspace.RecoverLoads();
var activeLoads = new System.Collections.Concurrent.ConcurrentDictionary<Guid, byte>();
app.UseAuthentication();
app.UseWorkspace(workspace);
app.UseRateLimiter();
app.MapWorkspace(workspace);

ObservationStore Store(HttpContext context, bool sample = false) => workspace.Observations(Workspace.Current(context).OrganizationId, sample);

app.MapGet("/api/dashboard", (bool? demo, bool? sample, HttpContext context) =>
{
    var rows = demo == true ? Observations.Demo() : Store(context, sample == true).ReadForAnalytics();
    return Results.Ok(new { sample = sample == true && demo != true, products = Observations.Analyze(rows, model), model = model.Metrics, sales = Observations.SummarizeSales(rows) });
});
app.MapGet("/api/import/example", () => Observations.Demo());
app.MapPost("/api/import", async (HttpRequest request, CancellationToken cancellation) =>
{
    if (!request.HasJsonContentType()) return Results.BadRequest(new { error = "Ожидается JSON." });
    var entry = workspace.Begin(Workspace.Current(request.HttpContext), null, "JSON");
    var status = "failed";
    var records = 0;
    var message = "Ошибка импорта.";
    try
    {
        var rows = await request.ReadFromJsonAsync<Observation[]>(cancellation);
        workspace.Update(entry with { Status = "validating" });
        Observations.Validate(rows);
        var accepted = rows!.Where(row => row.Marketplace != "Wildberries").ToArray();
        if (accepted.Length == 0)
        {
            message = "Данные Wildberries загружаются через API реального кабинета.";
            return Results.BadRequest(new { error = message });
        }
        workspace.Update(entry with { Status = "saving" });
        Store(request.HttpContext).Merge(accepted);
        records = accepted.Length;
        status = "success";
        message = "Импорт завершён.";
        return Results.Ok(new { imported = accepted.Length, skipped = rows!.Length - accepted.Length });
    }
    catch (Exception exception) when (exception is InvalidDataException or JsonException)
    {
        message = exception is InvalidDataException ? exception.Message : "JSON не соответствует формату наблюдений.";
        return Results.BadRequest(new { error = message });
    }
    finally
    {
        workspace.Update(entry with { Status = status, Records = records, Message = message, FinishedAt = DateTimeOffset.UtcNow });
    }
});
app.MapPost("/api/connections/demo", (DemoConnectionInput input) =>
{
    if (input.Marketplace == "Wildberries")
        return Results.BadRequest(new { error = "Данные Wildberries загружаются через API реального кабинета." });
    if (string.IsNullOrWhiteSpace(input.Token))
        return Results.BadRequest(new { error = "Введите тестовый токен." });

    var rows = Observations.Demo().Where(row => row.Marketplace == input.Marketplace).ToArray();
    if (rows.Length == 0)
        return Results.BadRequest(new { error = "Выберите поддерживаемую площадку." });

    return Results.Ok(new
    {
        message = $"Демо подключено · {input.Marketplace}",
        demoProducts = Observations.Analyze(rows, model),
        model = model.Metrics,
        sales = Observations.SummarizeSales(rows)
    });
});
app.MapGet("/api/connections", (HttpContext context) => workspace.Connections(Workspace.Current(context).OrganizationId));
app.MapGet("/api/loads", (HttpContext context) => workspace.History(Workspace.Current(context).OrganizationId));
app.MapDelete("/api/connections/{id:guid}", (Guid id, HttpContext context) =>
    workspace.Disconnect(Workspace.Current(context).OrganizationId, id) ? Results.Ok(new { }) : Results.NotFound());
app.MapPost("/api/connections/check", async (LiveConnectionInput input, MarketplaceImport importer,
    IDataProtectionProvider protection, HttpContext context, CancellationToken cancellation) =>
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    timeout.CancelAfter(TimeSpan.FromSeconds(60));
    var member = Workspace.Current(context);
    try
    {
        var account = await importer.CheckAccess(input, timeout.Token);
        var protector = protection.CreateProtector("marketplace-token", member.OrganizationId.ToString());
        var connection = workspace.SaveConnection(member.OrganizationId, account,
            input with { Token = protector.Protect(input.Token!) });
        return Results.Ok(new { connection.Id, sample = MarketplaceImport.IsSample(input), message = "Подключение сохранено." });
    }
    catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException
        && !cancellation.IsCancellationRequested)
    {
        return Results.Json(new { error = "Не удалось проверить доступ к API. Подключение не сохранено." }, statusCode: 502);
    }
});
app.MapPost("/api/connections/{id:guid}/load", async (Guid id, MarketplaceImport importer, IMemoryCache cache,
    IDataProtectionProvider protection, HttpContext context, CancellationToken cancellation) =>
{
    var member = Workspace.Current(context);
    var connection = workspace.GetConnection(member.OrganizationId, id);
    if (connection is null) return Results.NotFound(new { error = "Подключение не найдено." });
    if (!activeLoads.TryAdd(id, 0))
        return Results.Conflict(new { error = "Загрузка для этого подключения уже выполняется." });
    LoadEntry? entry = null;
    var status = "failed";
    var records = 0;
    var message = "Не удалось завершить загрузку.";
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    timeout.CancelAfter(TimeSpan.FromMinutes(12));
    try
    {
        entry = workspace.Begin(member, id, connection.Account);
        var protector = protection.CreateProtector("marketplace-token", member.OrganizationId.ToString());
        var input = connection.Settings with { Token = protector.Unprotect(connection.Settings.Token!) };
        var result = await importer.Load(input, timeout.Token);
        workspace.Update(entry with { Status = "validating" });
        if (result.IsPartial)
        {
            var snapshot = new WbSalesPreview(result);
            var snapshotId = Guid.NewGuid().ToString("N");
            cache.Set($"wb-preview:{member.OrganizationId}:{snapshotId}", snapshot, TimeSpan.FromMinutes(30));
            status = "preview";
            records = result.Sales.Length;
            message = "Получен предпросмотр выкупов WB.";
            return Results.Ok(new
            {
                preview = new { snapshotId, result.From, result.To, totalProducts = snapshot.Items.Length,
                    items = snapshot.Items.Take(50) },
                message = $"WB вернул первую страницу. Выкупов за выбранный период на этой странице: {result.Sales.Length}."
            });
        }
        var rows = result.ToObservations(input.LeadDays ?? (result.IsSampleReport ? 7 : null));
        if (rows.Length == 0)
        {
            status = "success";
            message = "За период нет продаж и остатков.";
            return Results.Ok(new { products = 0, message });
        }

        Observations.Validate(rows, maximum: 280000);
        cancellation.ThrowIfCancellationRequested();
        workspace.Update(entry with { Status = "saving" });
        if (!workspace.SaveObservations(connection, rows, result.IsSampleReport))
            throw new InvalidDataException("Подключение изменилось во время загрузки. Запустите загрузку заново.");
        status = "success";
        records = rows.Length;
        message = "Загрузка завершена.";
        var products = rows.Length / (result.To.DayNumber - result.From.DayNumber + 1);
        return Results.Ok(new
        {
            products, sample = result.IsSampleReport, account = result.Account, from = result.From, to = result.To,
            stockObservedAt = result.StockObservedAt, salesBasis = result.SalesBasis,
            message = $"Загружено товаров: {products}. Источник: {result.SalesBasis}."
        });
    }
    catch (InvalidDataException exception)
    {
        message = exception.Message;
        return Results.BadRequest(new { error = message });
    }
    catch (System.Security.Cryptography.CryptographicException)
    {
        message = "Ключ подключения недоступен. Проверьте и сохраните подключение заново.";
        return Results.BadRequest(new { error = message });
    }
    catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException)
    {
        message = cancellation.IsCancellationRequested ? "Загрузка прервана." : "Ошибка или тайм-аут API. Данные не сохранены.";
        return Results.Json(new { error = message }, statusCode: 502);
    }
    finally
    {
        try
        {
            if (entry is not null)
                workspace.Update(entry with { Status = status, Records = records, Message = message, FinishedAt = DateTimeOffset.UtcNow });
        }
        finally { activeLoads.TryRemove(id, out _); }
    }
});
app.MapPost("/api/advisor/question", async (ProductQuestion input, ProductAdvisor advisor, IMemoryCache cache, HttpContext http,
    CancellationToken cancellation) =>
{
    var question = input.Question?.Trim();
    if (string.IsNullOrWhiteSpace(question) || question.Length > 500)
        return Results.BadRequest(new { error = "Введите вопрос длиной от 1 до 500 символов." });

    object? context;
    if (input.Source == "wb-preview")
    {
        if (!Guid.TryParseExact(input.SnapshotId, "N", out _) ||
            !cache.TryGetValue<WbSalesPreview>($"wb-preview:{Workspace.Current(http).OrganizationId}:{input.SnapshotId}", out var preview) || preview is null)
            return Results.NotFound(new { error = "Предпросмотр уже недоступен. Загрузите выкупы WB заново." });
        context = preview.AdviceContext(input.Sku);
    }
    else if (input.Source is "demo" or "local" or "sample")
    {
        var rows = input.Source == "demo" ? Observations.Demo() : Store(http, input.Source == "sample").ReadForAnalytics();
        var selected = rows.Where(row => row.Marketplace == input.Marketplace &&
            row.Account == input.Account && row.Sku == input.Sku)
            .Select(row => row with { Account = "" }).ToArray();
        context = Observations.Analyze(selected, model).SingleOrDefault();
    }
    else
    {
        return Results.BadRequest(new { error = "Неизвестный источник данных товара." });
    }

    if (context is null)
        return Results.NotFound(new { error = "Товар не найден. Обновите список товаров." });

    try
    {
        var answer = await advisor.Ask(question, context, cancellation, salesPreview: input.Source == "wb-preview");
        var product = JsonSerializer.SerializeToElement(context, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var factKeys = input.Source == "wb-preview"
            ? new[] { "from", "to", "totalUnits", "totalProducts", "selected", "daily", "leaders" }
            : new[] { "stock", "leadDays", "demandUntilDelivery", "unitsAtRisk", "replenish",
                "sevenDayForecast", "fourteenDayForecast" };
        var facts = new Dictionary<string, JsonElement>();
        foreach (var key in factKeys)
        {
            if (product.TryGetProperty(key, out var value)) facts[key] = value;
        }
        return Results.Ok(new { answer, source = "ollama", facts });
    }
    catch (InvalidOperationException exception)
    {
        return Results.Json(new { error = exception.Message, fallback = true }, statusCode: 503);
    }
    catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException
        && !cancellation.IsCancellationRequested)
    {
        var message = exception is JsonException ? "Ollama вернула ответ в неожиданном формате."
            : "Локальная языковая модель недоступна.";
        return Results.Json(new { error = message, fallback = true }, statusCode: 503);
    }
});
app.Run();

record DemoConnectionInput(string? Marketplace, string? Token);
