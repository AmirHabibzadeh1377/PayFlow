using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.SignalR;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Dapper;
using PayFlow.Application;
using PayFlow.Infrastructure;
using PayFlow.Domain;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;

if (args.FirstOrDefault() is "probe" or "verify" or "token" or "demo") { await LabCli.Run(args); return; }
var b = WebApplication.CreateBuilder(args);
string db = b.Configuration["DB"] ?? throw new InvalidOperationException("Set DB");
if (args.Contains("migrate")) { await using var schema = new Schema(db); await schema.Upgrade(); return; }
var store = new Store(db, TimeProvider.System);
b.Register("payflow-api");
b.Services.AddSingleton(store);
b.Services.AddOpenApi(o => o.AddOperationTransformer<Examples>());
b.Services.AddRazorPages();
b.Services.AddSignalR();
b.Services.AddHostedService<Refresh>();
b.Services.AddAuthentication("Bearer").AddJwtBearer(o =>
{
    o.MapInboundClaims = false;
    o.TokenValidationParameters = new()
    {
        ValidIssuer = "payflow-lab",
        ValidAudience = "payflow",
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ClockSkew = TimeSpan.Zero,
        ValidAlgorithms = ["HS256"],
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(b.Configuration["JWT"]!))
    };
}).AddCookie("panel", o =>
{
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always; o.Cookie.SameSite = SameSiteMode.Strict;
    o.ExpireTimeSpan = TimeSpan.FromMinutes(15); o.SlidingExpiration = false;
});
b.Services.AddAuthorization();
b.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    o.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
});
b.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
b.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = b.Configuration.GetValue("BODY_LIMIT", 16384));
b.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.User.FindFirstValue("merchant") ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
        _ => new() { Window = TimeSpan.FromSeconds(1), PermitLimit = b.Configuration.GetValue("RATE", 500) }));
});
var app = b.Build();
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
        if (ctx.Response.HasStarted || ctx.Response.StatusCode < 400) return;
        throw new Fault(ctx.Response.StatusCode, ctx.Response.StatusCode switch { 401 => "unauthorized", 403 => "insufficient_scope", 404 => "not_found", 429 => "rate_limited", _ => "request_rejected" });
    }
    catch (Exception e) when (!ctx.Response.HasStarted)
    {
        Fault f = e switch
        {
            Fault x => x,
            Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException => new(400, "invalid_csrf"),
            BadHttpRequestException bad => new(bad.StatusCode, "invalid_input"),
            JsonException or FormatException => new(400, "invalid_input"),
            PostgresException { SqlState: "55P03" } => new(409, "request_in_progress"),
            NpgsqlException or HttpRequestException or TaskCanceledException => new(503, "service_unavailable"),
            _ => new(500, "internal_error")
        };
        if (f.Status >= 500) Console.Error.WriteLine(e.GetType().Name + " " + (e as PostgresException)?.SqlState);
        if (f.Message == "request_in_progress") ctx.Response.Headers.RetryAfter = "1";
        await Results.Problem(statusCode: f.Status, title: f.Message, extensions: new Dictionary<string, object?>
        {
            ["code"] = f.Message,
            ["traceId"] = ctx.TraceIdentifier,
            ["existingId"] = f.Existing,
            ["errors"] = new[] { f.Message }
        }).ExecuteAsync(ctx);
    }
});
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/telemetry") && (ctx.Request.Host.Host != "api" || ctx.Connection.LocalPort != 8081)) { ctx.Response.StatusCode = 404; return; }
    await next();
});
app.MapPrometheusScrapingEndpoint("/telemetry");
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.MapOpenApi();
app.MapGet("/panel/csrf", (HttpContext h, Microsoft.AspNetCore.Antiforgery.IAntiforgery a) => new { token = a.GetAndStoreTokens(h).RequestToken }).RequireAuthorization(p => p.AddAuthenticationSchemes("panel").RequireAuthenticatedUser());
app.MapRazorPages();
app.MapGet("/health/live", () => "ok");
app.MapGet("/health/ready", async () => { await using var c = await store.Open(); return await c.ExecuteScalarAsync<int>("select version from schema_versions where version=1"); });
app.MapPost("/webhooks/{provider}/{account}", async (string provider, string account, HttpContext ctx) =>
{
    if (provider is not ("atlas" or "nova") || (account != "shop1-" + provider && account != "shop2-" + provider)) throw new Fault(401, "unknown_account");
    using MemoryStream buffer = new();
    await ctx.Request.Body.CopyToAsync(buffer);
    byte[] body = buffer.ToArray();
    if (!Wire.Verify(Wire.Secret(account), ctx.Request.Headers["X-Timestamp"].ToString(), ctx.Request.Headers["X-Signature"].ToString(), body, DateTimeOffset.UtcNow))
        throw new Fault(401, "bad_signature");
    Notice n = JsonSerializer.Deserialize<Notice>(body, Wire.Options) ?? throw new Fault(400, "bad_event");
    await store.Receive(account, n, Providers.Get(account));
    return Results.NoContent();
});
app.MapPost("/panel/session", async (HttpContext ctx) =>
{
    if (!ctx.Request.IsHttps) throw new Fault(400, "https_required");
    await ctx.SignInAsync("panel", ctx.User, new AuthenticationProperties { ExpiresUtc = DateTimeOffset.FromUnixTimeSeconds(long.Parse(ctx.User.FindFirstValue("exp")!)) });
    return Results.NoContent();
}).RequireAuthorization();
app.MapHub<Updates>("/updates").RequireAuthorization(p => p.AddAuthenticationSchemes("Bearer", "panel").RequireAuthenticatedUser());
var api = app.MapGroup("/api/v1").RequireAuthorization(p => p.AddAuthenticationSchemes("Bearer", "panel").RequireAuthenticatedUser());
api.AddEndpointFilter(async (context, next) =>
{
    var ctx = context.HttpContext;
    string scope = ctx.GetEndpoint()!.Metadata.GetMetadata<Scope>()!.Name;
    ctx.User.Check(scope);
    if (ctx.Request.Method == "POST")
    {
        if (!ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            await ctx.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>().ValidateRequestAsync(ctx);
        if (ctx.Request.Headers["Idempotency-Key"].Count != 1) throw new Fault(400, "invalid_key");
        string key = ctx.Key();
        if (key.Length is < 16 or > 128 || !key.All(c => c is >= '!' and <= '~')) throw new Fault(400, "invalid_key");
    }
    return await next(context);
});
api.MapPost("/payments", async (PaymentRequest body, HttpContext h) =>
    h.Accepted(await store.Accept(h.Shop(), "payment", h.Key(), body, c => store.Pay(c, h.Shop(), body))))
    .WithMetadata(new Scope("payments.write")).Produces(202);
api.MapPost("/payments/{id:guid}/refunds", async (Guid id, RefundRequest body, HttpContext h) =>
    h.Accepted(await store.Accept(h.Shop(), "refund:" + id, h.Key(), body, c => store.Refund(c, h.Shop(), id, body))))
    .WithMetadata(new Scope("refunds.write")).Produces(202);
api.MapGet("/payments/{id:guid}", async (Guid id, HttpContext h) =>
{
    await using var c = await store.Open();
    return await c.QuerySingleOrDefaultAsync(Queries.Payment + " where id=@id and merchant=@m", new { id, m = h.Shop() }) ?? throw new Fault(404, "not_found");
}).WithMetadata(new Scope("payments.read"));
api.MapGet("/refunds/{id:guid}", async (Guid id, HttpContext h) =>
{
    await using var c = await store.Open();
    return await c.QuerySingleOrDefaultAsync("""
    select r.id "refundId",r.payment "paymentId",o.amount "amountMinor",r.status,o.currency,r.updated_at "updatedAt"
    from refunds r join operations o on o.id=r.id where r.id=@id and r.merchant=@m
    """, new { id, m = h.Shop() }) ?? throw new Fault(404, "not_found");
}).WithMetadata(new Scope("refunds.read"));
api.MapGet("/payments/{id:guid}/timeline", async (Guid id, HttpContext h) =>
{
    await using var c = await store.Open();
    var entries = await c.QueryAsync("select occurred_at as time,action as type,reason,trace as \"correlationId\" from audit_log where resource=@id and merchant=@m order by occurred_at", new { id, m = h.Shop() });
    return entries.Any() ? entries : throw new Fault(404, "not_found");
}).WithMetadata(new Scope("support.read"));
api.MapGet("/payments", async (HttpContext h, string? orderId, string? status, DateTimeOffset? from, DateTimeOffset? to, string? cursor, int? limit) =>
{
    int take = limit ?? 25;
    if (take is < 1 or > 100) throw new Fault(400, "invalid_limit");
    string m = h.Shop();
    string tag = Wire.Hash(Wire.Json(new { m, orderId, status, from, to }));
    Guid? before = null;
    if (cursor != null)
    {
        if (!cursor.StartsWith(tag) || !Guid.TryParse(cursor[tag.Length..], out Guid v)) throw new Fault(400, "invalid_cursor");
        before = v;
    }
    await using var c = await store.Open();
    var rows = (await c.QueryAsync(Queries.Payment + " " + """
    where merchant=@m and (@orderId::text is null or order_id=@orderId) and (@status::text is null or status=@status)
    and (@start::timestamptz is null or created_at>=@start) and (@finish::timestamptz is null or created_at<@finish)
    and (@before::uuid is null or (created_at,id)<(select created_at,id from payments where id=@before and merchant=@m))
    order by created_at desc,id desc limit @n
    """, new { m, orderId, status, start = from?.UtcDateTime, finish = to?.UtcDateTime, before, n = take + 1 })).ToList();
    return new { items = rows.Take(take), nextCursor = rows.Count > take ? tag + rows[take - 1].paymentId : null };
}).WithMetadata(new Scope("payments.read"));
app.MapMonitor(api, store);
api.BackOffice(store);
await app.RunAsync();

record Scope(string Name);
static class Queries
{
    public const string Payment = """
    select id "paymentId",order_id "orderId",status,currency,account,amount "amountMinor",captured "capturedMinor",
    reserved "reservedMinor",refunded "refundedMinor",captured-refunded-reserved "availableToRefundMinor",
    case when refunded=0 then 'None' when refunded=captured then 'Full' else 'Partial' end "refundStatus",
    updated_at "updatedAt",blocked from payments
    """;
    public static string Shop(this HttpContext h) => h.User.FindFirstValue("merchant") ?? throw new Fault(403, "no_merchant");
    public static string Key(this HttpContext h) => h.Request.Headers["Idempotency-Key"].ToString();
    public static void Check(this ClaimsPrincipal user, string scope)
    {
        if (user.FindFirstValue("scope")?.Split(' ').Contains(scope) != true) throw new Fault(403, "insufficient_scope");
    }
    public static IResult Accepted(this HttpContext h, Reply reply)
    {
        h.Response.Headers.Location = reply.Location;
        return Results.Text(reply.Body, "application/json", statusCode: 202);
    }
}
sealed class Updates : Hub
{
    public Task Join(string merchant)
    {
        Context.User!.Check("payments.read");
        if (Context.User!.FindFirstValue("merchant") != merchant) throw new HubException("Forbidden");
        return Groups.AddToGroupAsync(Context.ConnectionId, merchant);
    }
}
