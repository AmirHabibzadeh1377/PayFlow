using Dapper;
using Npgsql;
using PayFlow.Application;
using PayFlow.Domain;
namespace PayFlow.Infrastructure;

public enum Lane { Route, Send, Query }
public record Job(Guid Id, Guid Payment, Guid? Operation, Guid Owner, long Generation, string? Traceparent);
public sealed class Op
{
    public Guid Id, Payment;
    public string Merchant = "", Account = "", Kind = "", Currency = "", State = "", Reference = "";
    public long Amount;
    public int Sequence, Queries;
}
public sealed partial class Store
{
    public async Task<Job?> Claim() => (await ClaimBatch(null, 1)).SingleOrDefault();

    // Claim only work for immediately available slots. Orphaned send jobs still
    // use the persisted operation state to decide whether to query.
    public async Task<IReadOnlyList<Job>> ClaimBatch(Lane? lane, int capacity)
    {
        if (capacity is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(capacity));
        await using var c = await Open();
        var rows = await c.QueryAsync<Job>("""
            with due as materialized (
              select id from jobs
              where state='Ready' and available_at<=@now and (lease_until is null or lease_until<=@now)
                and (@lane::text is null or dispatch_lane=@lane)
              order by available_at,id limit @capacity for update skip locked
            )
            update jobs j set owner=gen_random_uuid(),generation=generation+1,lease_until=@now+interval '20 seconds'
            from due where j.id=due.id
            returning j.id,j.payment,j.operation,j.owner,j.generation,j.traceparent
            """, new { now = Now, lane = lane?.ToString(), capacity });
        return rows.AsList();
    }
    private async Task<bool> Own(NpgsqlConnection c, Job j) => await c.ExecuteScalarAsync<bool>(
        "select true from jobs where id=@Id and owner=@Owner and generation=@Generation and lease_until>@now and state='Ready' for update",
        new { j.Id, j.Owner, j.Generation, now = Now });
    private static Task Done(NpgsqlConnection c, Job j) => c.ExecuteAsync("update jobs set state='Done' where id=@Id", j);
    public async Task Fail(Job j, Exception error)
    {
        await using var c = await Open();
        await c.ExecuteAsync("""
        update jobs set retries=retries+1,last_error=@error,lease_until=null,
        available_at=@now+make_interval(secs=>power(2,retries)),state=case when retries>=4 then 'Dead' else 'Ready' end
        where id=@Id and owner=@Owner and generation=@Generation and state='Ready' and lease_until>@now
        """, new { j.Id, j.Owner, j.Generation, now = Now, error = error.GetType().Name });
    }
    public async Task Process(Job j, Func<string, IProvider> factory, Action? afterIO = null)
    {
        using var span = Telemetry.Source.StartActivity("dispatch", System.Diagnostics.ActivityKind.Consumer, j.Traceparent);
        Transfer t;
        bool query;
        await using (var c = await Open())
        {
            await using var tx = await c.BeginTransactionAsync();
            if (!await Own(c, j)) return;
            var p = await c.QuerySingleAsync("select * from payments where id=@Payment for update", j);
            if (j.Operation == null)
            {
                if (p.status == "Pending" && !p.blocked) await Route(c, j, (string)p.merchant, (string)p.currency, (long)p.amount, (DateTime)p.created_at);
                else await Done(c, j);
                await tx.CommitAsync();
                return;
            }
            Op o = await c.QuerySingleAsync<Op>("select * from operations where id=@Operation for update", j);
            if (o.State is "Succeeded" or "Declined" or "NotExecuted" || (p.blocked && o.State == "Prepared"))
            {
                await Done(c, j);
                await tx.CommitAsync();
                return;
            }
            query = o.State != "Prepared";
            if (!query)
            {
                await c.ExecuteAsync("update operations set state='InFlight',version=version+1,updated_at=@now where id=@Operation; update refunds set status='Processing',version=version+1,updated_at=@now where id=@Operation", new { j.Operation, now = Now });
            }
            else if (o.State == "InFlight")
                await c.ExecuteAsync("update operations set state='Unknown' where id=@Operation", j);
            string? reference = o.Kind == "Refund" ? await c.ExecuteScalarAsync<string>("select reference from attempts where payment=@Payment and state='Succeeded'", j) : null;
            t = new(o.Id, o.Account, o.Kind, o.Amount, o.Currency, p.token, reference);
            await Audit(c, o.Merchant, o.Payment, query ? "Query" : "Dispatch", o.Id.ToString());
            await tx.CommitAsync();
        }
        IProvider adapter = factory(t.Account);
        Notice? n;
        try { n = query ? await adapter.Query(t.OperationId) : await adapter.Send(t); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or IOException) { n = null; }
        afterIO?.Invoke();
        await using var db = await Open();
        await using var transaction = await db.BeginTransactionAsync();
        if (await Own(db, j))
        {
            await Apply(db, t.OperationId, n, adapter, query ? "Query" : "HTTP");
            await Done(db, j);
        }
        else await db.ExecuteAsync("insert into discrepancies(operation,code,evidence) values(@id,'stale_lease',@data::jsonb)", new { id = t.OperationId, data = Wire.Json(new { notice = n }) });
        await transaction.CommitAsync();
    }

    private async Task Route(NpgsqlConnection c, Job j, string merchant, string currency, long amount, DateTime created)
    {
        using var sets = await c.QueryMultipleAsync("""
            select id,provider,priority,currencies,ceiling,enabled,blocked_until from accounts where merchant=@merchant;
            select account from attempts where payment=@Payment
            """, new { merchant, j.Payment });
        var accounts = (await sets.ReadAsync<Account>()).AsList();
        var tried = (await sets.ReadAsync<string>()).ToHashSet();
        Account? a = Rules.Route(accounts, currency, amount, tried);
        string reason = a == null ? "no_route" : "priority";
        string candidates = Wire.Json(accounts.Select(x => new { x.Id, reason = Rules.Filter(x, currency, amount, tried) }));
        await c.ExecuteAsync("insert into routing_decisions(payment,candidates,chosen,reason) values(@Payment,@candidates::jsonb,@chosen,@reason)", new { j.Payment, candidates, chosen = a?.Id, reason });
        await Audit(c, merchant, j.Payment, "Route", a?.Id ?? reason);
        if (a == null && tried.Count == 0 && Now < created.AddSeconds(60))
        {
            // Do not re-evaluate thousands of orders while no probe can succeed.
            DateTime now = Now;
            DateTime deadline = created.AddSeconds(60);
            DateTime probe = accounts.Where(x => Rules.Filter(x, currency, amount, tried) == "circuit_open")
                .Select(x => x.BlockedUntil!.Value).DefaultIfEmpty(deadline).Min();
            DateTime due = (probe > now ? probe : now).AddMilliseconds(Random.Shared.Next(250, 2251));
            if (due > deadline) due = deadline;
            await c.ExecuteAsync("update jobs set available_at=@due,lease_until=null where id=@Id", new { j.Id, due });
            return;
        }
        await Done(c, j);
        await c.ExecuteAsync("update payments set status=@status,account=@account,version=version+1,updated_at=@now where id=@Payment",
            new { status = a == null ? "Failed" : "Processing", account = a?.Id, j.Payment, now = Now });
        if (a == null) { await Emit(c, merchant, j.Payment, "PaymentFailed", new { reason }); return; }
        Guid op = Guid.NewGuid();
        await c.ExecuteAsync("""
        insert into operations(id,merchant,payment,account,kind,amount,currency,sequence)
        values(@op,@merchant,@Payment,@Id,'Capture',@amount,@currency,@seq)
        """, new { op, merchant, j.Payment, a.Id, amount, currency, seq = tried.Count + 1 });
        await Queue(c, j.Payment, op, "send:" + op, Now);
    }
}
