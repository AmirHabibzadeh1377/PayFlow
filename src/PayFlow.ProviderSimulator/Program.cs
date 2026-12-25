using Dapper;
using Npgsql;
using PayFlow.Application;
using System.Text;
using System.Text.Json;
using static PayFlow.Application.Wire;

var b = WebApplication.CreateBuilder(args);
var app = b.Build();
string provider = b.Configuration["PROVIDER"]!;
string db = b.Configuration["DB"]!;
bool lab = app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Test");
bool incomplete = false;
bool atlas = provider == "atlas";
string approved = atlas ? "approved" : "00";
await using (var c = new NpgsqlConnection(db))
{
    await c.ExecuteAsync("""
    create sequence if not exists story_days start 2;
    create table if not exists ledger(id uuid primary key,account text not null,fingerprint text not null,
    notice text not null,mode text not null,effect boolean not null,requests int default 1,queries int default 0,
    delivered boolean default false,occurred timestamptz not null);
    create index if not exists relay_pending on ledger(occurred) where not delivered;
    create index if not exists ledger_reference on ledger((notice::jsonb->>'reference'))
    """);
}
app.Use(async (ctx, next) =>
{
    string account = ctx.Request.Headers["X-Account"].ToString();
    if (!ctx.Request.Path.StartsWithSegments("/health") &&
        ((account != "shop1-" + provider && account != "shop2-" + provider) || ctx.Request.Headers["X-Key"] != Secret(account)))
    { ctx.Response.StatusCode = 401; return; }
    await next(ctx);
});
app.MapGet("/health/live", () => "ok");
app.MapGet("/health/ready", async () => { await using var c = new NpgsqlConnection(db); return await c.ExecuteScalarAsync<int>("select 1"); });
async Task<IResult> Post(Transfer t, HttpContext ctx)
{
    if (t.Account != ctx.Request.Headers["X-Account"] || t.Kind != (ctx.Request.Path == "/charges" ? "Capture" : "Refund")) return Results.BadRequest();
    string mode = t.Token.Replace("tok_demo_", "");
    if (!lab && mode is not ("approved" or "declined")) return Results.BadRequest();
    bool story = mode == "story";
    if (story) mode = "lost";
    if (t.Kind == "Refund") mode = mode switch { "refundlost" => "lost", "refunddeclined" => "declined", _ => "approved" };
    if (!atlas && mode == "notexecuted") mode = "approved";
    if (mode == "stop") { ctx.Abort(); return Results.Empty; }
    string status = mode switch { "declined" => atlas ? "declined" : "05", "notexecuted" => atlas ? "not_executed" : "91-final", _ => approved };
    await using var c = new NpgsqlConnection(db);
    if (t.Kind == "Refund" && !await c.ExecuteScalarAsync<bool>("select exists(select 1 from ledger where account=@Account and effect and notice::jsonb->>'reference'=@ChargeReference and notice::jsonb->>'kind'='Capture')", t))
        return Results.BadRequest();
    DateTime now = TimeProvider.System.GetUtcNow().UtcDateTime;
    if (lab && story)
    {
        if (t.Kind == "Capture") now = await c.ExecuteScalarAsync<DateTime>("select timestamptz '2025-01-01 12:00:00+00'-nextval('story_days')*interval '1 day'");
        else now = await c.ExecuteScalarAsync<DateTime>("select occurred+interval '1 second' from ledger where account=@Account and notice::jsonb->>'reference'=@ChargeReference", t);
    }
    Notice n = new(Guid.NewGuid(), t.OperationId, t.Account, t.Kind, t.Account + "-" + t.OperationId.ToString("N"), status, t.AmountMinor, t.Currency, now);
    string? saved = await c.ExecuteScalarAsync<string>("""
      insert into ledger(id,account,fingerprint,notice,mode,effect,occurred) values(@OperationId,@Account,@fp,@notice,@mode,@effect,@now)
      on conflict(id) do update set requests=ledger.requests+1 where ledger.fingerprint=excluded.fingerprint returning notice
      """, new { t.OperationId, t.Account, fp = Hash(Json(t)), notice = Json(n), mode, effect = status == approved, now });
    if (saved == null) return Results.Conflict();
    if (mode is "lost" or "unavailable") { ctx.Abort(); return Results.Empty; }
    if (mode == "late") await Task.Delay(5000);
    if (mode == "wrong") return Results.Ok(n with { AmountMinor = n.AmountMinor + 1 });
    return Results.Text(saved, "application/json");
}
app.MapPost("/charges", Post);
app.MapPost("/refunds", Post);
app.MapGet("/operations/{id:guid}", async (Guid id, HttpContext ctx) =>
{
    await using var c = new NpgsqlConnection(db);
    string? s = await c.ExecuteScalarAsync<string>("update ledger set queries=queries+1 where id=@id and account=@account and mode<>'unavailable' returning notice", new { id, account = ctx.Request.Headers["X-Account"].ToString() });
    return s == null ? Results.NotFound() : Results.Text(s, "application/json");
});
app.MapGet("/reports/{day}", async (DateOnly day, string account, HttpContext ctx) =>
{
    if (ctx.Request.Headers["X-Account"] != account) return Results.Forbid();
    await using var c = new NpgsqlConnection(db);
    DateTime start = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
    var rows = await c.QueryAsync<string>("select notice from ledger where account=@account and effect and occurred>=@start and occurred<@endTime order by id", new { account, start, endTime = start.AddDays(1) });
    return Results.Ok(new Report(!incomplete, rows.Select(s => JsonSerializer.Deserialize<Notice>(s, Options)!).ToArray()));
});
if (lab) app.MapPost("/fixture/{value:bool}", (bool value) => { incomplete = value; return Results.NoContent(); });
using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(3) };
async Task Notify(Notice n)
{
    byte[] body = Encoding.UTF8.GetBytes(Json(n));
    string stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
    using var req = new HttpRequestMessage(HttpMethod.Post, b.Configuration["CALLBACK"] + "/webhooks/" + provider + "/" + n.Account) { Content = new ByteArrayContent(body) };
    req.Headers.Add("X-Timestamp", stamp);
    req.Headers.Add("X-Signature", Convert.ToHexString(Sign(Secret(n.Account), stamp, body)));
    using var response = await client.SendAsync(req);
    response.EnsureSuccessStatusCode();
}
async Task Relay()
{
    using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(400));
    while (await timer.WaitForNextTickAsync())
    {
        try
        {
            await using var c = new NpgsqlConnection(db);
            var rows = await c.QueryAsync("select * from ledger where not delivered and mode not in ('unavailable','wrong') and (mode not in ('lost','late') or queries>0) order by occurred limit 120");
            await Parallel.ForEachAsync(rows, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (row, ct) =>
            {
                Notice n = JsonSerializer.Deserialize<Notice>((string)row.notice, Options)!;
                await Notify(n);
                if (row.mode == "duplicate" || row.mode == "lost") await Notify(n);
                if (row.mode == "reverse") await Notify(n with { EventId = Guid.NewGuid(), Status = "pending" });
                await using var ack = new NpgsqlConnection(db);
                await ack.ExecuteAsync("update ledger set delivered=true where id=@OperationId", new { n.OperationId });
            });
        }
        catch (Exception e) { Console.Error.WriteLine(e.GetType().Name); }
    }
}
if (!string.IsNullOrEmpty(b.Configuration["CALLBACK"])) _ = Relay();
await app.RunAsync();
