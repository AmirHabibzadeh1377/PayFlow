using Dapper;
using PayFlow.Infrastructure;
using PayFlow.Domain;

record ReconcileRequest(string ProviderAccountId, DateOnly BusinessDate);
record SettlementRequest(string MerchantId, string ProviderAccountId, string Currency, DateOnly BusinessDate);
record Reason(string ReasonCode);
static class Office
{
    public static void BackOffice(this RouteGroupBuilder api, Store store)
    {
        api.MapPost("/reconciliation/runs", async (HttpContext h, ReconcileRequest r) =>
        {
            string scope = h.User.FindFirst("sub")!.Value + ":report";
            Reply? saved = await store.Lookup(h.Shop(), scope, h.Key(), r);
            if (saved != null) return h.Accepted(saved);
            await using var db = await store.Open();
            if (!await db.ExecuteScalarAsync<bool>("select true from accounts where id=@ProviderAccountId and merchant=@m", new { r.ProviderAccountId, m = h.Shop() })) throw new Fault(404, "not_found");
            var report = await Providers.Get(r.ProviderAccountId).Download(r.BusinessDate);
            return h.Accepted(await store.Accept(h.Shop(), scope, h.Key(), r,
                c => store.Reconcile(c, h.Shop(), r.ProviderAccountId, r.BusinessDate, report)));
        }).WithMetadata(new Scope("finance.write"));
        api.MapPost("/settlements", async (HttpContext h, SettlementRequest r) =>
        {
            if (r.MerchantId != h.Shop()) throw new Fault(404, "not_found");
            return h.Accepted(await store.Accept(h.Shop(), "settle:" + h.User.FindFirst("sub")!.Value, h.Key(), r,
                c => store.Settle(c, h.Shop(), r.ProviderAccountId, r.BusinessDate, r.Currency)));
        }).WithMetadata(new Scope("finance.write"));
        api.MapGet("/reconciliation/runs/{id:guid}", async (HttpContext h, Guid id) =>
        {
            await using var c = await store.Open();
            var args = new { id, m = h.Shop() };
            var run = await c.QuerySingleOrDefaultAsync("select r.*, (select count(*) from report_rows where run=r.id) as lines from reconciliation_runs r join accounts a on a.id=r.account where r.id=@id and a.merchant=@m", args) ?? throw new Fault(404, "not_found");
            return new { run, issues = await c.QueryAsync("select code,evidence,operation,resolved_at from discrepancies where run=@id", args) };
        }).WithMetadata(new Scope("finance.read"));
        api.MapGet("/settlements/{id:guid}", async (HttpContext h, Guid id, int? page) =>
        {
            await using var c = await store.Open();
            var args = new { id, m = h.Shop(), skip = 25L * Math.Max(0L, (long)(page ?? 1) - 1) };
            var batch = await c.QuerySingleOrDefaultAsync("select b.* from settlement_batches b join accounts a on a.id=b.account where b.id=@id and a.merchant=@m", args) ?? throw new Fault(404, "not_found");
            return new { batch, items = await c.QueryAsync("select * from settlement_items where batch=@id order by operation limit 25 offset @skip", args) };
        }).WithMetadata(new Scope("finance.read"));
        api.MapGet("/operations/health", async (HttpContext h) =>
        {
            await using var c = await store.Open();
            var args = new { m = h.Shop() };
            return new
            {
                accounts = await c.QueryAsync("select id,failures,blocked_until from accounts where merchant=@m", args),
                queue = await c.QueryAsync("select j.state,count(*),min(j.created_at) oldest from jobs j join payments p on p.id=j.payment where p.merchant=@m and j.state<>'Done' group by j.state", args),
                open = await c.ExecuteScalarAsync<int>("select count(*) from payments where merchant=@m and status in ('Unknown','NeedsReview')", args)
            };
        }).WithMetadata(new Scope("operations.read"));
        foreach (bool replay in new[] { false, true })
        {
            api.MapPost(replay ? "/dead-letters/{id:guid}/replay" : "/operations/{id:guid}/requery", async (HttpContext h, Guid id, Reason input) =>
            {
                string actor = h.User.FindFirst("sub")!.Value;
                string m = h.Shop();
                if (string.IsNullOrWhiteSpace(input.ReasonCode) || input.ReasonCode.Length > 64) throw new Fault(400, "invalid_reason");
                return h.Accepted(await store.Accept(m, $"{actor}:{replay}:{id}", h.Key(), input, async c =>
                {
                    Guid auditId = Guid.NewGuid();
                    Guid? payment = await c.ExecuteScalarAsync<Guid?>(replay ?
                      "update jobs set retries=0,state='Ready',lease_until=null,available_at=now() where id=@id and state='Dead' and payment in(select id from payments where merchant=@m) returning payment" :
                      "select payment from operations where id=@id and merchant=@m and state in ('Unknown','NeedsReview')", new { id, m });
                    if (payment == null) throw new Fault(404, "not_found");
                    if (!replay) await Store.Queue(c, payment.Value, id, "manual:" + auditId, store.Now);
                    await c.ExecuteAsync("insert into audit_log(id,merchant,resource,actor,action,reason) values(@auditId,@m,@payment,@actor,@action,@ReasonCode)", new { auditId, m, payment, actor, action = replay ? "Replay" : "Requery", input.ReasonCode });
                    return new(PayFlow.Application.Wire.Json(new { auditId }), "/api/v1/payments/" + payment + "/timeline");
                }));
            }).WithMetadata(new Scope("operations.write"));
        }
    }
}
