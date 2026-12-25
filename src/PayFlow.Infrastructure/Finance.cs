using Dapper;
using Npgsql;
using PayFlow.Application;
using PayFlow.Domain;

namespace PayFlow.Infrastructure;

public sealed partial class Store
{
    private static async Task LockAccount(NpgsqlConnection c, string merchant, string account)
    {
        if (!await c.ExecuteScalarAsync<bool>("select true from accounts where id=@account and merchant=@merchant for update", new { merchant, account }))
            throw new Fault(404, "account_not_found");
    }
    public async Task<Reply> Reconcile(NpgsqlConnection c, string merchant, string account, DateOnly day, Report report)
    {
        await LockAccount(c, merchant, account);
        string digest = Wire.Hash(Wire.Json(report));
        DateTime start = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        Guid run = Guid.NewGuid();
        var args = new { run, account, day = start.Date, digest, report.Complete, start, finish = start.AddDays(1) };
        Guid? previous = await c.ExecuteScalarAsync<Guid?>("select id from reconciliation_runs where account=@account and day=@day and digest=@digest", args);
        Reply Response(Guid runId) => new(Wire.Json(new { runId }), "/api/v1/reconciliation/runs/" + runId);
        if (previous.HasValue) return Response(previous.Value);
        await c.ExecuteAsync("""
        update discrepancies set resolved_at=now() where run in(select id from reconciliation_runs where account=@account and day=@day) and resolved_at is null and code<>'late_adjustment';
        insert into reconciliation_runs(id,account,day,digest,complete) values(@run,@account,@day,@digest,@Complete)
        """, args);
        var local = (await c.QueryAsync<Op>("""
        select o.* from operations o join movements m on m.operation=o.id where account=@account and occurred_at>=@start and occurred_at<@finish
        """, args)).ToDictionary(o => o.Id);
        Task Issue(Guid? id, string code, object evidence) => c.ExecuteAsync(
            "insert into discrepancies(run,operation,code,evidence) values(@run,@id,@code,@data::jsonb)", new { run, id, code, data = Wire.Json(evidence) });
        HashSet<Guid> seen = [];
        int line = 0;
        foreach (Notice row in report.Rows)
        {
            await c.ExecuteAsync("insert into report_rows values(@run,@line,@data::jsonb)", new { run, line = ++line, data = Wire.Json(row) });
            if (!seen.Add(row.OperationId)) { await Issue(null, "duplicate", row); continue; }
            if (!local.TryGetValue(row.OperationId, out Op? o)) { await Issue(null, "missing_internal", row); continue; }
            if (row.OccurredAt.Kind != DateTimeKind.Utc || row.OccurredAt < start || row.OccurredAt >= start.AddDays(1)) await Issue(o.Id, "business_date", row);
            if (row.Account != account || row.Reference != o.Reference || row.Kind != o.Kind) await Issue(o.Id, "unknown_reference", row);
            if (row.AmountMinor != o.Amount) await Issue(o.Id, "amount", row);
            if (row.Currency != o.Currency) await Issue(o.Id, "currency", row);
            if (row.Status != (account.EndsWith("-atlas") ? "approved" : "00")) await Issue(o.Id, "status", row);
        }
        foreach (Guid id in local.Keys.Except(seen)) await Issue(id, "missing_provider", new { id });
        if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from settlement_batches where account=@account and day=@day and status='Finalized')", args))
            await Issue(null, "late_adjustment", new { digest });
        await Audit(c, merchant, run, "Reconciled", digest, "finance");
        return Response(run);
    }

    public async Task<Reply> Settle(NpgsqlConnection c, string merchant, string account, DateOnly day, string currency)
    {
        Rules.Validate("batch", 1, currency);
        await LockAccount(c, merchant, account);
        DateTime start = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var key = new { account, day = start, currency };
        await c.ExecuteAsync("insert into settlement_batches(id,account,day,currency) values(gen_random_uuid(),@account,@day,@currency) on conflict do nothing", key);
        var batch = await c.QuerySingleAsync("select * from settlement_batches where account=@account and day=@day and currency=@currency for update", key);
        Guid batchId = batch.id;
        Reply reply = new(Wire.Json(new { batchId }), "/api/v1/settlements/" + batchId);
        if (batch.status == "Finalized" || start.AddDays(1) > Now) return reply;
        var args = new { account, day = start, currency, finish = start.AddDays(1), batchId };
        if (!await c.ExecuteScalarAsync<bool>("""
        select coalesce((select complete from reconciliation_runs where account=@account and day=@day order by created_at desc limit 1),false)
        and not exists(select 1 from discrepancies d left join operations o on o.id=d.operation left join reconciliation_runs r on r.id=d.run
        where d.resolved_at is null and ((r.account=@account and r.day=@day) or (r.id is null and o.account=@account)))
        and not exists(select 1 from operations where account=@account and currency=@currency and state in ('Prepared','InFlight','Unknown','NeedsReview') and created_at<@finish)
        and not exists(select 1 from movements m join operations o on o.id=m.operation where o.account=@account and m.currency=@currency
         and occurred_at>=@day and occurred_at<@finish and not exists(select 1 from report_rows rr where rr.run=(select id from reconciliation_runs where account=@account and day=@day order by created_at desc limit 1)
         and rr.data->>'operationId'=m.operation::text))
        """, args)) return reply;
        await c.ExecuteAsync("""
        insert into settlement_items select @batchId,operation,case when m.kind='Capture' then m.amount else -m.amount end
        from movements m join operations o on o.id=m.operation where o.account=@account and m.currency=@currency and occurred_at>=@day and occurred_at<@finish;
        update settlement_batches set status='Finalized',finalized_at=now(),
        net=(select coalesce(sum(signed_minor),0) from settlement_items where batch=@batchId),
        captures=(select coalesce(sum(signed_minor),0) from settlement_items where batch=@batchId and signed_minor>0),
        refunds=(select coalesce(-sum(signed_minor),0) from settlement_items where batch=@batchId and signed_minor<0)
        where id=@batchId
        """, args);
        await c.ExecuteAsync("""
        insert into audit_log(merchant,resource,actor,action,reason,trace)
        select distinct @merchant,o.payment,'finance','SettlementFinalized',@batchId::text,@batchId::text
        from settlement_items i join operations o on o.id=i.operation where i.batch=@batchId
        """, new { merchant, batchId });
        await Emit(c, merchant, batchId, "SettlementFinalized", new { currency, day });
        return reply;
    }
}
