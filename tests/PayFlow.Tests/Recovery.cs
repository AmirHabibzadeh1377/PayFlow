using Dapper;
using PayFlow.Application;
using PayFlow.Infrastructure;
using System.Net;
using static Lab;

public sealed partial class Acceptance
{
    [Fact]
    public async Task OriginalReceiptSurvivesCompletion()
    {
        string key = lab.Key();
        var original = await lab.Post("payments", Pay(), key);
        await lab.Step(); await lab.Step();
        var reordered = await lab.Post("payments", new { currency = "AED", paymentMethodToken = "tok_demo_approved", amountMinor = 12500, orderId = "ORD-1001" }, key);
        Assert.Equal(HttpStatusCode.Accepted, reordered.StatusCode);
        Assert.Equal(original.Headers.Location, reordered.Headers.Location);
        Assert.Equal(await original.Content.ReadAsStringAsync(), await reordered.Content.ReadAsStringAsync());
        Assert.Null(await lab.Store.Claim());
    }
    [Fact]
    public async Task LeaseFencesLateResponse()
    {
        Guid payment = await lab.Create();
        await lab.Step();
        await lab.Step(() => lab.Clock.Advance(21));
        Assert.Equal(0, await Movements());
        await lab.Step();
        Assert.Equal("Succeeded", await lab.Status(payment));
        Assert.Equal(1, await Effects());
        Assert.Equal(1, await lab.Count("select count(*) from discrepancies where code='stale_lease'"));
    }
    [Fact]
    public async Task InvalidResponseCannotSettle()
    {
        Guid id = await lab.Create("wrong");
        await lab.Step(); await lab.Step();
        Assert.Equal("NeedsReview", await lab.Status(id));
        Assert.Equal(0, await Movements());
        Assert.Equal(0, await NovaCount());
    }
    [Fact]
    public async Task LocalProjectionUsesLatestHeadAndDeduplicates()
    {
        await lab.Paid();
        Assert.True(await lab.Store.Publish());
        Assert.False(await lab.Store.Publish());
        await using var db = await lab.Store.Open();
        await db.ExecuteAsync("update outbox set published_at=null");
        Assert.True(await lab.Store.Publish());
        Assert.Equal(2, await lab.Count("select count(*) from inbox"));
        Assert.Equal(2, await lab.Count("select version from projection"));
    }
    [Fact]
    public async Task MalformedPayloadCreatesNothing()
    {
        var request = new { orderId = "ok", currency = "AED", amountMinor = 1, merchantId = "shop2", paymentMethodToken = "tok_demo_approved" };
        Assert.Equal(HttpStatusCode.BadRequest, (await lab.Post("payments", request)).StatusCode);
        Assert.Equal(0, await lab.Count("select count(*) from payments"));
    }
    [Fact]
    public async Task ChangingWebhookContentIsQuarantined()
    {
        await lab.Paid();
        Notice n = await Last();
        Assert.Equal(204, await Hook(n));
        Assert.Equal(204, await Hook(n with { AmountMinor = 1 }));
        Assert.Equal(1, await lab.Count("select count(*) from inbox where state='Quarantined'"));
        Assert.Equal(1, await Movements());
    }
    [Fact]
    public async Task FiveFailuresDeadLetter()
    {
        await lab.Create();
        for (int i = 0; i < 5; i++)
        {
            Job job = (await lab.Store.Claim())!;
            await lab.Store.Fail(job, new IOException());
            lab.Clock.Advance(40);
        }
        Assert.Null(await lab.Store.Claim());
        Assert.Equal(1, await lab.Count("select count(*) from jobs where state='Dead' and retries=5"));
        Assert.Equal(0, await Effects());
    }
    [Fact]
    public async Task PaginationBindsFilter()
    {
        await lab.Create();
        await lab.Post("payments", Pay(order: "second"));
        string raw = await lab.Api.GetStringAsync("/api/v1/payments?limit=1");
        using var first = System.Text.Json.JsonDocument.Parse(raw);
        string? cursor = first.RootElement.GetProperty("nextCursor").GetString();
        Assert.NotNull(cursor);
        Assert.Equal(HttpStatusCode.BadRequest, (await lab.Api.GetAsync("/api/v1/payments?status=Failed&cursor=" + cursor)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await lab.Api.GetAsync("/api/v1/payments?cursor=" + cursor)).StatusCode);
    }

    [Fact]
    public async Task OriginalFinanceReceiptIsStable()
    {
        Guid id = await lab.Paid();
        DateOnly day = DateOnly.FromDateTime((await Last()).OccurredAt);
        var body = new { providerAccountId = "shop1-atlas", businessDate = day };
        string key = lab.Key();
        var original = await lab.Post("reconciliation/runs", body, key);
        Assert.Equal(HttpStatusCode.Accepted, original.StatusCode);
        Reply saved = Assert.IsType<Reply>(await lab.Store.Lookup("shop1", "lab:report", key, body));
        Assert.Equal(original.Headers.Location!.ToString(), saved.Location);
        Assert.Equal(await original.Content.ReadAsStringAsync(), saved.Body);
        Assert.Equal("Succeeded", await lab.Status(id));
    }
    [Fact]
    public async Task FinalizedStatementSurvivesLateEvidence()
    {
        Guid id = await lab.Paid();
        Notice charge = await Last();
        DateOnly date = DateOnly.FromDateTime(charge.OccurredAt);
        lab.Clock.Advance(86400);
        await ReportDay(date, new(true, [charge]));
        await Batch(date);
        await Reserve(id);
        await lab.Step();
        Assert.Equal(12500, await lab.Count("select net from settlement_batches"));
        Assert.Equal(1, await lab.Count("select count(*) from discrepancies where code='late_movement'"));
        Assert.Equal(1, await lab.Count("select count(*) from settlement_items"));
    }
    [Fact]
    public async Task OpenApiDescribesReplayAndFailure()
    {
        string document = await lab.Api.GetStringAsync("/openapi/v1.json");
        using var json = System.Text.Json.JsonDocument.Parse(document);
        var post = json.RootElement.GetProperty("paths").GetProperty("/api/v1/payments").GetProperty("post");
        Assert.Contains("Idempotency-Key", post.GetProperty("parameters").ToString());
        Assert.Contains("paymentId", post.GetProperty("responses").GetProperty("202").ToString());
        Assert.Contains("application/problem+json", post.GetProperty("responses").GetProperty("409").ToString());
    }
}
