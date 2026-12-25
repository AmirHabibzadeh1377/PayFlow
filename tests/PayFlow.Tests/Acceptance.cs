using Microsoft.AspNetCore.SignalR.Client;
using Dapper;
using PayFlow.Application;
using PayFlow.Domain;
using PayFlow.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using static Lab;

public sealed partial class Acceptance(Lab lab) : IClassFixture<Lab>, IAsyncLifetime
{
    public Task InitializeAsync() => lab.Reset();
    public Task DisposeAsync() => Task.CompletedTask;
    private Task<int> Effects() => lab.Count("select count(*) from ledger where effect", lab.AtlasDb);
    private Task<int> NovaCount() => lab.Count("select count(*) from ledger", lab.NovaDb);
    private Task<int> Movements() => lab.Count("select count(*) from movements");
    [Fact]
    public async Task T01_Capture()
    {
        await lab.Paid();
        Assert.Equal(1, await Effects());
        Assert.Equal(1, await Movements());
    }
    private static async Task<T[]> Race<T>(int count, Func<int, Task<T>> work)
    {
        TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<T>[] tasks = Enumerable.Range(0, count).Select(async i => { await start.Task; return await work(i); }).ToArray();
        start.SetResult(); return await Task.WhenAll(tasks);
    }
    [Fact]
    public async Task T02_ConcurrentKey()
    {
        string key = lab.Key();
        var results = await Race(50, async _ =>
        {
            var r = await lab.Post("payments", Pay(), key);
            if (r.Headers.RetryAfter != null) r = await lab.Post("payments", Pay(), key);
            Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
            return (r.Headers.Location, await r.Content.ReadAsStringAsync());
        });
        Assert.Single(results.Distinct());
        await lab.Step(); await lab.Step(); Assert.Equal(1, await Effects());
        Assert.Equal(1, await lab.Count("select count(*) from payments"));
    }
    [Fact]
    public async Task T03_Conflict()
    {
        string key = lab.Key();
        Assert.Equal(HttpStatusCode.Accepted, (await lab.Post("payments", Pay(), key)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await lab.Post("payments", Pay(amount: 10), key)).StatusCode);
        Assert.Equal(12500, await lab.Count("select amount from payments"));
    }
    [Fact]
    public async Task T04_OrderUnique()
    {
        var results = await Race(2, _ => lab.Post("payments", Pay()));
        Assert.Equal(new[] { 202, 409 }, results.Select(r => (int)r.StatusCode).Order());
        await lab.Step(); await lab.Step(); Assert.Equal(1, await Effects());
    }
    [Fact]
    public async Task T05_Isolation()
    {
        Guid id = await lab.Create();
        string token = lab.Token("shop2");
        var second = await lab.Post("payments", Pay(), token: token);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/payments/" + id);
        req.Headers.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.NotFound, (await lab.Api.SendAsync(req)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await lab.Api.GetAsync(second.Headers.Location)).StatusCode);
    }
    [Fact]
    public async Task T24_InvalidInput()
    {
        foreach (object value in new object[] { 0, -1, 1.5, 100000001, "1" })
        {
            var r = await lab.Post("payments", new { orderId = "x", amountMinor = value, currency = "AED", paymentMethodToken = "tok_demo_approved" });
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }
        Assert.Equal(422, (int)(await lab.Post("payments", Pay(currency: "EUR"))).StatusCode);
        Assert.Equal(0, await lab.Count("select count(*) from jobs"));
    }
    [Fact]
    public async Task T30_AbortBeforeCommit()
    {
        await using var c = await lab.Store.Open();
        await c.ExecuteAsync("""
        create function abort_accept() returns trigger language plpgsql as $$
        begin perform pg_terminate_backend(pg_backend_pid());return new;end $$;
        create constraint trigger inject_failure after insert on payments deferrable initially deferred for each row execute function abort_accept()
        """);
        string key = lab.Key();
        try { Assert.Equal(503, (int)(await lab.Post("payments", Pay(), key)).StatusCode); }
        finally { await c.ExecuteAsync("drop trigger inject_failure on payments;drop function abort_accept()"); }
        Assert.Equal(0, await lab.Count("select count(*) from jobs"));
        Assert.Equal(202, (int)(await lab.Post("payments", Pay(), key)).StatusCode);
        Assert.Equal(1, await lab.Count("select count(*) from payments"));
    }

    [Fact]
    public async Task T06_Decline()
    {
        Guid id = await lab.Create("declined"); await lab.Step(); await lab.Step();
        Assert.Equal("Failed", await lab.Status(id)); Assert.Equal(0, await NovaCount());
    }
    [Fact]
    public async Task T07_NotExecuted()
    {
        Guid id = await lab.Create("notexecuted"); for (int i = 0; i < 4; i++) await lab.Step();
        Assert.Equal("Succeeded", await lab.Status(id)); Assert.Equal(1, await NovaCount());
        Assert.Equal(0, await Effects()); Assert.Equal(1, await Movements());
    }
    [Fact]
    public async Task T08_Lost()
    {
        Guid id = await lab.Create("lost"); await lab.Step(); await lab.Step(); Assert.Equal("Unknown", await lab.Status(id));
        lab.Clock.Advance(6); await lab.Step();
        Assert.Equal("Succeeded", await lab.Status(id)); Assert.Equal(0, await NovaCount());
        Assert.Equal(1, await Effects()); Assert.Equal(1, await Movements());
    }
    [Fact]
    public async Task T09_Budget()
    {
        Guid id = await lab.Create("unavailable"); await lab.Step(); await lab.Step();
        foreach (int delay in new[] { 6, 16, 61, 301, 901 }) { lab.Clock.Advance(delay); await lab.Step(); }
        Assert.Equal("NeedsReview", await lab.Status(id)); Assert.Equal(0, await NovaCount());
        Assert.Equal(1, await lab.Count("select requests from ledger", lab.AtlasDb));
    }
    [Fact]
    public async Task T10_Crash()
    {
        Guid id = await lab.Create(); await lab.Step();
        await Assert.ThrowsAsync<IOException>(() => lab.Step(() => throw new IOException()));
        Assert.Equal(0, await Movements()); lab.Clock.Advance(21); await lab.Step();
        Assert.Equal("Succeeded", await lab.Status(id)); Assert.Equal(1, await Movements());
        Assert.Equal(1, await lab.Count("select requests from ledger where queries=1", lab.AtlasDb));
    }
    private async Task<Notice> Last()
    {
        await using var c = new Npgsql.NpgsqlConnection(lab.AtlasDb);
        return JsonSerializer.Deserialize<Notice>((await c.ExecuteScalarAsync<string>("select notice from ledger order by occurred desc limit 1"))!, Wire.Options)!;
    }
    private async Task<int> Hook(Notice n, string account = "shop1-atlas", int offset = 0, bool invalid = false)
    {
        string t = DateTimeOffset.UtcNow.AddSeconds(offset).ToUnixTimeSeconds().ToString();
        byte[] body = Encoding.UTF8.GetBytes(Wire.Json(n));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/atlas/" + account) { Content = new ByteArrayContent(body) };
        request.Headers.Add("X-Timestamp", t);
        request.Headers.Add("X-Signature", invalid ? "00" : Convert.ToHexString(Wire.Sign(Wire.Secret(account), t, body)));
        return (int)(await lab.Api.SendAsync(request)).StatusCode;
    }
    [Fact]
    public async Task T11_Duplicate()
    {
        await lab.Create(); await lab.Step();
        Task<int[]>? replies = null;
        await lab.Step(() => replies = Race(10, async _ => await Hook(await Last())));
        Assert.All(await replies!, s => Assert.Equal(204, s));
        Assert.Equal(1, await Movements()); Assert.Equal(1, await lab.Count("select count(*) from outbox where type='PaymentSucceeded'"));
    }
    [Fact]
    public async Task T12_Signature()
    {
        await lab.Create("lost"); await lab.Step(); await lab.Step();
        Notice n = await Last();
        Assert.Equal(401, await Hook(n, invalid: true)); Assert.Equal(401, await Hook(n, offset: -301));
        Assert.Equal(204, await Hook(n, "shop2-atlas")); Assert.Equal(0, await Movements());
    }
    [Fact]
    public async Task T13_Contradiction()
    {
        Guid id = await lab.Paid(); Notice n = await Last();
        Assert.Equal(204, await Hook(n with { Status = "pending" }));
        Assert.Equal(204, await Hook(n with { EventId = Guid.NewGuid(), Status = "declined" }));
        Assert.Equal("Succeeded", await lab.Status(id)); Assert.Equal(1, await lab.Count("select count(*) from discrepancies"));
        Assert.Equal(409, (int)(await lab.Post($"payments/{id}/refunds", Refund())).StatusCode);
    }

    private async Task<Guid> Reserve(Guid id, long amount = 2500, string label = "ret")
    {
        var r = await lab.Post($"payments/{id}/refunds", Refund(amount, label));
        Assert.Equal(202, (int)r.StatusCode); return Guid.Parse(r.Headers.Location!.ToString().Split('/')[^1]);
    }
    private async Task<long> Field(Guid id, string field) => (await lab.Get(id)).GetProperty(field).GetInt64();
    [Fact]
    public async Task T14_RaceRefund()
    {
        Guid id = await lab.Paid(amount: 10000);
        var results = await Race(2, i => lab.Post($"payments/{id}/refunds", Refund(7000, "r" + i)));
        Assert.Equal(new[] { 202, 409 }, results.Select(r => (int)r.StatusCode).Order());
        Assert.Equal(7000, await Field(id, "reservedMinor"));
    }
    [Fact]
    public async Task T15_UnknownRefund()
    {
        Guid id = await lab.Paid("refundlost"); await Reserve(id); await lab.Step();
        Assert.Equal(2500, await Field(id, "reservedMinor")); lab.Clock.Advance(6); await lab.Step();
        Assert.Equal(204, await Hook(await Last()));
        Assert.Equal(0, await Field(id, "reservedMinor")); Assert.Equal(2500, await Field(id, "refundedMinor"));
        Assert.Equal(2, await Movements());
    }
    [Fact]
    public async Task T16_DeclinedRefund()
    {
        Guid id = await lab.Paid("refunddeclined"); await Reserve(id); await lab.Step();
        Assert.Equal(12500, await Field(id, "availableToRefundMinor")); Assert.Equal(1, await Movements());
    }
    [Fact]
    public async Task T17_Full()
    {
        Guid id = await lab.Paid(); await Reserve(id); await lab.Step();
        Assert.Equal("Partial", (await lab.Get(id)).GetProperty("refundStatus").GetString());
        await Reserve(id, 10000, "other"); await lab.Step();
        Assert.Equal("Full", (await lab.Get(id)).GetProperty("refundStatus").GetString());
        Assert.Equal(0, await Field(id, "availableToRefundMinor")); Assert.Equal(3, await Effects());
    }
    [Fact]
    public async Task T26_RefundUnique()
    {
        Guid id = await lab.Paid(); await Reserve(id);
        Assert.Equal(409, (int)(await lab.Post($"payments/{id}/refunds", Refund())).StatusCode);
        Assert.Equal(2500, await Field(id, "reservedMinor"));
    }
    [Fact]
    public async Task T27_ReservationCrash()
    {
        Guid id = await lab.Paid(); await Reserve(id);
        Assert.NotNull(await lab.Store.Claim()); lab.Clock.Advance(21);
        await lab.Step(); Assert.Equal(2, await Effects()); Assert.Equal(2, await Movements());
    }
    [Fact]
    public async Task T29_Replay()
    {
        await lab.Paid();
        await using var c = await lab.Store.Open();
        Guid id = await c.ExecuteScalarAsync<Guid>("update jobs set state='Dead' where operation is not null returning id");
        Assert.Equal(202, (int)(await lab.Post($"dead-letters/{id}/replay", new { reasonCode = "recovery" })).StatusCode);
        await lab.Step();
        Assert.Equal(1, await Effects()); Assert.Equal(1, await lab.Count("select count(*) from audit_log where action='Replay'"));
    }
    [Fact]
    public async Task T18_Redelivery()
    {
        await lab.Paid();
        await Assert.ThrowsAsync<IOException>(() => lab.Store.Publish(after: () => throw new IOException()));
        await lab.Store.Publish();
        Assert.Equal(1, await lab.Count("select count(*) from projection")); Assert.Equal(2, await lab.Count("select count(*) from inbox"));
    }
    [Fact]
    public async Task T19_BrokerOutage()
    {
        await lab.Paid();
        await Assert.ThrowsAsync<IOException>(() => lab.Store.Publish((_, _) => throw new IOException()));
        Assert.Equal(2, await lab.Count("select count(*) from outbox where published_at is null"));
        List<Guid> keys = [];
        await lab.Store.Publish((id, _) => { keys.Add(id); return Task.CompletedTask; });
        Assert.Single(keys.Distinct()); Assert.Equal(0, await lab.Count("select count(*) from outbox where published_at is null"));
    }
    [Fact]
    public async Task T28_Reordered()
    {
        await lab.Paid();
        await using var c = await lab.Store.Open();
        foreach (Guid id in await c.QueryAsync<Guid>("select event_id from outbox order by stream_version desc")) await lab.Store.Project(id);
        Assert.Equal(2, await lab.Count("select version from projection where payload->>'type'='PaymentSucceeded'"));
    }
    [Fact]
    public async Task T25_NoCacheCircuit()
    {
        await using var c = await lab.Store.Open();
        await c.ExecuteAsync("update accounts set blocked_until=now()+interval '30 seconds' where provider='atlas'");
        Guid id = await lab.Create(currency: "USD"); await lab.Step(); lab.Clock.Advance(61); await lab.Step();
        Assert.Equal("Failed", await lab.Status(id)); Assert.Equal(0, await NovaCount());
        await lab.Store.Probe(); Assert.Equal(1, await lab.Count("select count(*) from accounts where provider='atlas' and blocked_until is null"));
    }
    [Fact]
    public async Task T23_Scope()
    {
        await using var hub = new HubConnectionBuilder().WithUrl(new Uri(lab.Api.BaseAddress!, "/updates"), o => o.AccessTokenProvider = () => Task.FromResult<string?>(lab.Token())).Build();
        await hub.StartAsync();
        await hub.InvokeAsync("Join", "shop1");
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(() => hub.InvokeAsync("Join", "shop2"));
        string token = lab.Token(scope: "support.read");
        Assert.Equal(403, (int)(await lab.Post("payments", Pay(), token: token)).StatusCode);
        Assert.Equal(0, await lab.Count("select count(*) from jobs"));
        using var req = new HttpRequestMessage(HttpMethod.Post, "/updates/negotiate?negotiateVersion=1");
        lab.Api.DefaultRequestHeaders.Authorization = null;
        try { Assert.Equal(401, (int)(await lab.Api.SendAsync(req)).StatusCode); }
        finally { lab.Api.DefaultRequestHeaders.Authorization = new("Bearer", lab.Token()); }
    }

    private const string Account = "shop1-atlas";
    private Task<Reply> ReportDay(DateOnly day, Report report) => lab.Store.Accept("shop1", "report", lab.Key(), report,
        c => lab.Store.Reconcile(c, "shop1", Account, day, report));
    private Task<Reply> Batch(DateOnly day) => lab.Store.Accept("shop1", "settle", lab.Key(), new { day },
        c => lab.Store.Settle(c, "shop1", Account, day, "AED"));
    [Fact]
    public async Task T20_Mismatch()
    {
        await lab.Paid(); Notice n = await Last(); DateOnly day = DateOnly.FromDateTime(n.OccurredAt);
        lab.Clock.Advance(86400);
        await ReportDay(day, new(true, [n with { Currency = "USD", AmountMinor = 5 }, n]));
        await Batch(day);
        Assert.Equal(3, await lab.Count("select count(distinct code) from discrepancies where code in ('currency','duplicate','amount')"));
        Assert.Equal(1, await lab.Count("select count(*) from settlement_batches where status='Blocked'"));
        await ReportDay(day, new(true, [n])); await Batch(day);
        Assert.Equal(12500, await lab.Count("select net from settlement_batches"));
    }
    [Fact]
    public async Task T21_SettlementRace()
    {
        Guid id = await lab.Paid(); await Reserve(id); await lab.Step();
        DateOnly day = DateOnly.FromDateTime((await Last()).OccurredAt);
        lab.Clock.Advance(86400);
        await ReportDay(day, await Providers.Get(Account).Download(day));
        var results = await Race(2, _ => Batch(day));
        Assert.Single(results.Distinct());
        Assert.Equal(10000, await lab.Count("select net from settlement_batches")); Assert.Equal(2, await lab.Count("select count(*) from settlement_items"));
    }
    [Fact]
    public async Task T22_Midnight()
    {
        Guid id = await lab.Paid(); Notice charge = await Last();
        DateOnly day = DateOnly.FromDateTime(charge.OccurredAt);
        lab.Clock.Advance(86400); await ReportDay(day, new(true, [charge])); await Batch(day);
        await Reserve(id, 12500);
        await Assert.ThrowsAsync<IOException>(() => lab.Step(() => throw new IOException()));
        Notice refund = (await Last()) with { OccurredAt = charge.OccurredAt.Date.AddDays(1) };
        Assert.Equal(204, await Hook(refund));
        lab.Clock.Advance(86400); await ReportDay(day.AddDays(1), new(true, [refund])); await Batch(day.AddDays(1));
        Assert.Equal(12500, await lab.Count("select max(net) from settlement_batches"));
        Assert.Equal(-12500, await lab.Count("select min(net) from settlement_batches"));
    }
    [Theory, InlineData("atlas", "approved"), InlineData("nova", "00")]
    public async Task ProviderContract(string name, string status)
    {
        string account = "shop1-" + name;
        var adapter = Providers.Get(account);
        Transfer t = new(Guid.NewGuid(), account, "Capture", 10, "AED", "tok_demo_approved", null);
        var first = await adapter.Send(t); Assert.Equal(status, first!.Status);
        Assert.Equal(first, await adapter.Send(t)); Assert.Equal(first, await adapter.Query(t.OperationId));
        Assert.Null(await adapter.Send(t with { AmountMinor = 11 }));
    }
}
