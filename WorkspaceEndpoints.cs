using Microsoft.AspNetCore.Authentication;

static class WorkspaceEndpoints
{
    public static void MapWorkspace(this WebApplication app, Workspace workspace)
    {
        app.MapPost("/api/auth/register", async (Credentials input, HttpContext context) =>
        {
            var name = input.Organization?.Trim();
            if (name is not { Length: >= 2 and <= 120 })
                return Results.BadRequest(new { error = "Укажите название организации (2–120 символов)." });
            var member = workspace.Create(input.Login, input.Password, Workspace.Admin, Guid.NewGuid(), name);
            await Workspace.SignIn(context, member);
            return Results.Ok(workspace.Profile(member));
        }).RequireRateLimiting("auth");

        app.MapPost("/api/auth/login", async (Credentials input, HttpContext context) =>
        {
            var member = workspace.Authenticate(input);
            if (member is null) return Results.Json(new { error = "Неверный логин или пароль, либо доступ отключён." }, statusCode: 401);
            await Workspace.SignIn(context, member);
            return Results.Ok(workspace.Profile(member));
        }).RequireRateLimiting("auth");

        app.MapGet("/api/auth/me", (HttpContext context) => workspace.Profile(Workspace.Current(context)));
        app.MapPost("/api/auth/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync();
            return Results.Ok(new { });
        });

        app.MapGet("/api/team", (HttpContext context) => workspace.Members(Workspace.Current(context).OrganizationId));
        app.MapPost("/api/team", (MemberInput input, HttpContext context) =>
        {
            var actor = Workspace.Current(context);
            workspace.Create(input.Login, input.Password, input.Role ?? "", actor.OrganizationId);
            return Results.Ok(new { });
        });
        app.MapPut("/api/team/{id:guid}", (Guid id, MemberChange input, HttpContext context) =>
            workspace.Change(Workspace.Current(context), id, input) ? Results.Ok(new { }) : Results.NotFound());
    }

    public static void UseWorkspace(this WebApplication app, Workspace workspace)
    {
        app.Use(async (context, next) =>
        {
            var path = (context.Request.Path.Value ?? "").TrimEnd('/').ToLowerInvariant();
            if (!context.Request.Path.StartsWithSegments("/api"))
            {
                await next(context);
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            var read = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
            if (!read && (context.Request.Headers["Sec-Fetch-Site"] == "cross-site"
                || (context.Request.Headers.TryGetValue("Origin", out var origin)
                    && origin != $"{context.Request.Scheme}://{context.Request.Host}")))
            {
                context.Response.StatusCode = 403;
                return;
            }

            var member = Guid.TryParse(context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var id)
                ? workspace.Find(id) : null;
            var anonymous = (HttpMethods.IsPost(context.Request.Method) && path is "/api/auth/login" or "/api/auth/register")
                || (read && path == "/api/dashboard" && context.Request.Query["demo"] == "true");
            var adminOnly = path.StartsWith("/api/team", StringComparison.Ordinal)
                || path == "/api/connections/check" || HttpMethods.IsDelete(context.Request.Method);
            if (!anonymous && (member is null || (adminOnly && member.Role != Workspace.Admin)
                || (!read && member.Role == Workspace.Viewer && path != "/api/auth/logout"
                    && path != "/api/advisor/question")))
            {
                context.Response.StatusCode = member is null ? 401 : 403;
                await context.Response.WriteAsJsonAsync(new { error = member is null ? "Войдите в SellerAi." : "Недостаточно прав." });
                return;
            }

            if (member is not null) context.Items[typeof(Member)] = member;
            try { await next(context); }
            catch (InvalidDataException exception) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsJsonAsync(new { error = exception.Message });
            }
        });
    }
}
