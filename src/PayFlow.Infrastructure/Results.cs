using Dapper;
using Npgsql;
using PayFlow.Application;
using PayFlow.Domain;
namespace PayFlow.Infrastructure;

public sealed partial class Store
{
    public async Task Receive(string account, Notice n, IProvider adapter)
    {
        await using var c = await Open();
        await using var tx = await c.BeginTransactionAsync();
        string payload = Wire.Json(n);
        var args = new { account, n.EventId, n.OperationId, payload, hash = Wire.Hash(payload) };
        bool fresh = await c.ExecuteAsync("""
        insert into inbox(source,message_id,hash,payload,state) values(@account,@EventId,@hash,@payload::jsonb,'Received')
        on conflict do nothing
        """, args) > 0;
        bool known = await c.ExecuteScalarAsync<bool>("select exists(select 1 from operations where id=@OperationId and account=@account)", args);
        bool changed = !fresh && await c.ExecuteScalarAsync<bool>("select hash<>@hash from inbox where source=@account and message_id=@EventId", args);
        if (!fresh) Telemetry.Duplicates.Add(1);
        if (!known || changed || n.Account != account)
        {
            await c.ExecuteAsync("update inbox set state='Quarantined' where source=@account and message_id=@EventId", args);
            await Audit(c, account.Split('-')[0], n.OperationId, "Quarantined", changed ? "event_conflict" : "unknown_operation", "webhook");
        }
        else if (fresh)
        {
            await Apply(c, n.OperationId, n, adapter, "Webhook");
            await c.ExecuteAsync("update inbox set state='Applied' where source=@account and message_id=@EventId", args);
        }
        await tx.CommitAsync();
    }

    private async Task Apply(NpgsqlConnection c, Guid id, Notice? n, IProvider adapter, string source)
    {
        await c.ExecuteAsync("select id from payments where id=(select payment from operations where id=@id) for update", new { id });
        Op o = await c.QuerySingleAsync<Op>("select * from operations where id=@id for update", new { id });
        if (o.State == "Prepared") return;
        Verdict result = n == null ? Verdict.Unknown : adapter.Map(n.Status);
        bool mismatch = n != null && (n.Account != o.Account || n.OperationId != id || n.Kind != o.Kind || n.AmountMinor != o.Amount ||
            n.Currency != o.Currency || n.Reference != o.Account + "-" + id.ToString("N") || n.OccurredAt.Kind != DateTimeKind.Utc);
        string state = result switch { Verdict.Success => "Succeeded", Verdict.Declined => "Declined", Verdict.NotExecuted => "NotExecuted", _ => "Unknown" };
        await Audit(c, o.Merchant, o.Payment, source, mismatch ? "evidence_mismatch" : state);
        bool final = o.State is "Succeeded" or "NotExecuted" or "Declined";
        if (final && !mismatch && (state == o.State || result == Verdict.Unknown)) return;
        if (final || mismatch)
        {
            await c.ExecuteAsync("""
            insert into discrepancies(operation,code,evidence) values(@id,'conflicting_evidence',@data::jsonb);
            update payments set blocked=true where id=@Payment
            """, new { id, o.Payment, data = Wire.Json(n!) });
            await Emit(c, o.Merchant, o.Payment, "ReviewOpened", new { id });
            if (final) return;
            state = "Unknown"; result = Verdict.Unknown;
        }
        if (source == "Webhook" && result == Verdict.Unknown && !mismatch) return;
        if (source != "Webhook")
            await c.ExecuteAsync("""
            update accounts set failures=case when @bad then failures+1 else 0 end,
            blocked_until=case when @bad and failures>=2 then @until else blocked_until end where id=@Account and (@bad or failures<>0)
            """, new { bad = result == Verdict.Unknown, until = Now.AddSeconds(30), o.Account });
        Telemetry.Outcomes.Add(1, new KeyValuePair<string, object?>("result", state));
        if (result != Verdict.Unknown)
        {
            DateTime created = await c.ExecuteScalarAsync<DateTime>("select created_at from operations where id=@id", new { id });
            Telemetry.Finality.Record(Math.Max(0, (Now - created).TotalSeconds));
        }
        bool refund = o.Kind == "Refund";
        int queries = o.Queries + (source == "Query" ? 1 : 0);
        int[] delays = (Environment.GetEnvironmentVariable("DELAYS") ?? "5,15,60,300,900").Split(',').Select(int.Parse).ToArray();
        string status = Rules.Next(result, refund, o.Sequence, mismatch || queries >= delays.Length || o.State == "NeedsReview");
        if (status == "NeedsReview") state = status;
        var a = new
        {
            id,
            o.Payment,
            state,
            status,
            queries,
            reference = result == Verdict.Unknown ? null : n?.Reference,
            now = Now,
            success = result == Verdict.Success,
            release = result != Verdict.Unknown,
            amount = o.Amount
        };
        await c.ExecuteAsync("update operations set state=@state,queries=@queries,reference=@reference,updated_at=@now,version=version+1 where id=@id", a);
        if (refund)
            await c.ExecuteAsync("""
            update refunds set status=@status,version=version+1,updated_at=@now where id=@id;
            update payments set reserved=reserved-case when @release then @amount else 0 end,
            refunded=refunded+case when @success then @amount else 0 end,updated_at=@now,version=version+1 where id=@Payment
            """, a);
        else await c.ExecuteAsync("update payments set status=@status,captured=case when @success then amount else 0 end,version=version+1,updated_at=@now where id=@Payment", a);
        if (result == Verdict.Success)
        {
            // Synchronize even webhook-only confirmations with statement closure.
            await c.ExecuteAsync("select id from accounts where id=@Account for key share", new { o.Account });
            await c.ExecuteAsync("""
            insert into discrepancies(operation,code,evidence)
            select @id,'late_movement',jsonb_build_object('batch',b.id) from settlement_batches b
            where account=@Account and currency=@Currency and status='Finalized' and day=(@OccurredAt at time zone 'UTC')::date
            """, new { id, o.Account, o.Currency, n!.OccurredAt });
            await c.ExecuteAsync("insert into movements values(@id,@Kind,@Amount,@Currency,@OccurredAt)", new { id, o.Kind, o.Amount, o.Currency, n!.OccurredAt });
        }
        if (status == "Unknown")
            await Queue(c, o.Payment, id, $"query:{id}:{queries}", Now.AddSeconds(delays[queries] + Random.Shared.NextDouble() * 0.2));
        if (status == "Pending") await Queue(c, o.Payment, null, "reroute:" + id, Now);
        if (status == "NeedsReview" && !mismatch)
            await c.ExecuteAsync("insert into discrepancies(operation,code) values(@id,'query_exhausted')", a);
        if (result != Verdict.Unknown)
            await c.ExecuteAsync("update discrepancies set resolved_at=@now where operation=@id and code='query_exhausted' and resolved_at is null", a);
        string type = status switch { "Unknown" => "OperationUncertain", "NeedsReview" => "ReviewOpened", "Pending" => "RouteChanged", _ => (refund ? "Refund" : "Payment") + status };
        if (!mismatch) await Emit(c, o.Merchant, o.Payment, type, new { operationId = id, amountMinor = o.Amount, o.Currency, status });
    }
}
