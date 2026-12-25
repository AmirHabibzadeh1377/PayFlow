using Dapper;
using PayFlow.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

sealed class Refresh(Store store, IHubContext<Updates> hub) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var c = await store.Open();
                ConcurrentQueue<string> queue = new();
                c.Notification += (_, e) => queue.Enqueue(e.Payload);
                await c.ExecuteAsync("listen payflow");
                while (!stoppingToken.IsCancellationRequested)
                {
                    await c.WaitAsync(stoppingToken);
                    while (queue.TryDequeue(out string? merchant))
                        await hub.Clients.Group(merchant).SendAsync("change", stoppingToken);
                }
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested) { await Task.Delay(1500, stoppingToken); }
        }
    }
}
static class MonitorApi
{
    public static void MapMonitor(this WebApplication app, RouteGroupBuilder api, Store store)
    {
        api.MapGet("/overview", async (HttpContext h, DateTimeOffset? from, DateTimeOffset? to, string? currency, string? account) =>
        {
            await using var c = await store.Open();
            var args = new { m = h.Shop(), start = from?.UtcDateTime ?? DateTime.UtcNow.AddDays(-7), endTime = to?.UtcDateTime ?? DateTime.UtcNow, currency, account };
            return await c.QueryAsync("""
            select currency,count(*) as payments,sum(captured)::text as captured,sum(refunded)::text as refunded,
            count(*) filter(where status='Unknown') as unknown,count(*) filter(where status='Pending') as pending,
            count(*) filter(where status in ('Processing','NeedsReview')) as other_open,
            round(100.0*count(*) filter(where status='Succeeded')/nullif(count(*) filter(where status in ('Succeeded','Failed')),0),2) as success
            from payments where merchant=@m and created_at>=@start and created_at<@endTime
            and (@currency::text is null or currency=@currency) and (@account::text is null or account=@account) group by currency
            """, args);
        }).WithMetadata(new Scope("payments.read"));
        api.MapGet("/finance", async (HttpContext h) =>
        {
            await using var c = await store.Open();
            var args = new { m = h.Shop() };
            return new
            {
                batches = await c.QueryAsync("select b.* from settlement_batches b join accounts a on a.id=b.account where a.merchant=@m order by day desc limit 25", args),
                exceptions = await c.QueryAsync("select d.code,d.evidence,d.resolved_at,d.operation from discrepancies d join reconciliation_runs r on d.run=r.id join accounts a on a.id=r.account where a.merchant=@m order by d.created_at desc limit 25", args)
            };
        }).WithMetadata(new Scope("finance.read"));
        app.MapGet("/metrics", async (HttpContext h) =>
        {
            if (h.Connection.LocalPort != 8081) return Results.Unauthorized();
            await using var c = await store.Open();
            var values = await c.QuerySingleAsync("""
            select (select count(*) from jobs where state='Ready') queue_depth,
            (select count(*) from jobs where state='Dead') dead_letters,
            (select coalesce(extract(epoch from now()-min(occurred_at)),0)::bigint from outbox where published_at is null) outbox_age_seconds,
            (select count(*) from discrepancies where resolved_at is null) discrepancies,
            (select count(*) from payments where status='Unknown' and updated_at<now()-interval '30 min') stale_unknown
            """);
            return Results.Text(string.Join("\n", ((IDictionary<string, object>)values).Select(x => $"payflow_{x.Key} {x.Value}")) + "\n");
        });
    }
}
