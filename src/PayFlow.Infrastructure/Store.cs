using Dapper;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayFlow.Application;
using PayFlow.Domain;
using static PayFlow.Application.Wire;

namespace PayFlow.Infrastructure;

public sealed class Schema(string connection) : DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder b) => b.UseNpgsql(connection);
    public async Task Upgrade()
    {
        await using var tx = await Database.BeginTransactionAsync();
        await Database.ExecuteSqlRawAsync("select pg_advisory_xact_lock(52471); create table if not exists schema_versions(version int primary key)");
        if (!await Database.SqlQueryRaw<int>("select version as \"Value\" from schema_versions where version=1").AnyAsync())
        {
            using StreamReader reader = new(typeof(Schema).Assembly.GetManifestResourceStream("PayFlow.Infrastructure.001.sql")!);
            await Database.ExecuteSqlRawAsync(await reader.ReadToEndAsync());
            await Database.ExecuteSqlRawAsync("insert into schema_versions values(1)");
        }
        await Database.ExecuteSqlRawAsync("alter table jobs add column if not exists traceparent text; insert into schema_versions values(2) on conflict do nothing");
        await Database.ExecuteSqlRawAsync("""
            alter table jobs add column if not exists dispatch_lane text generated always as (
              case when operation is null then 'Route'
                   when dedup_key like 'query:%' or dedup_key like 'manual:%' then 'Query'
                   else 'Send' end) stored;
            create index if not exists ready_lane on jobs(dispatch_lane,available_at,id) where state='Ready';
            create index if not exists ready_time on jobs(available_at,id) where state='Ready';
            insert into schema_versions values(3) on conflict do nothing
            """);
        await tx.CommitAsync();
    }
}

public record Reply(string Body, string Location);
public sealed partial class Store(string connection, TimeProvider clock)
{
    static Store() => DefaultTypeMap.MatchNamesWithUnderscores = true;
    public DateTime Now => clock.GetUtcNow().UtcDateTime;
    public async Task<NpgsqlConnection> Open()
    {
        var c = new NpgsqlConnection(connection);
        await c.OpenAsync();
        return c;
    }
    // Read through the receipt before any external report download. Accept still arbitrates concurrent writers.
    public async Task<Reply?> Lookup(string merchant, string scope, string key, object input)
    {
        await using var c = await Open();
        var saved = await c.QuerySingleOrDefaultAsync("""
        select fingerprint,body,location from idempotency
        where scope=@scope and key=@key and exists(select 1 from merchants where id=@merchant and enabled)
        """, new { scope = merchant + ":" + scope, key, merchant });
        if (saved == null) return null;
        if (saved.fingerprint != Hash("v1:" + Json(input))) throw new Fault(409, "idempotency_conflict");
        Telemetry.Duplicates.Add(1);
        return new Reply(saved.body, saved.location);
    }
    public async Task<Reply> Accept(string merchant, string scope, string key, object input, Func<NpgsqlConnection, Task<Reply>> create)
    {
        await using var c = await Open();
        await using var tx = await c.BeginTransactionAsync();
        string fingerprint = Hash("v1:" + Json(input));
        var args = new { merchant, scope = merchant + ":" + scope, key, fingerprint };
        using var admission = await c.QueryMultipleAsync("""
            set local lock_timeout='3s';
            select coalesce((select enabled from merchants where id=@merchant),false);
            insert into idempotency(scope,key,fingerprint) values(@scope,@key,@fingerprint)
            on conflict do nothing returning true
            """, args);
        if (!await admission.ReadSingleAsync<bool>()) throw new Fault(403, "disabled");
        if (!await admission.ReadSingleOrDefaultAsync<bool>())
        {
            var old = await c.QuerySingleAsync("select * from idempotency where scope=@scope and key=@key", args);
            if (old.fingerprint != fingerprint) throw new Fault(409, "idempotency_conflict");
            Telemetry.Duplicates.Add(1);
            return new(old.body, old.location);
        }
        Reply reply = await create(c);
        await c.ExecuteAsync("update idempotency set body=@Body,location=@Location where scope=@scope and key=@key", new { reply.Body, reply.Location, args.scope, key });
        await tx.CommitAsync();
        return reply;
    }
    public static Task Audit(NpgsqlConnection c, string merchant, Guid resource, string action, string reason, string actor = "worker") =>
        c.ExecuteAsync("insert into audit_log(merchant,resource,actor,action,reason,trace) values(@merchant,@resource,@actor,@action,@reason,@trace)",
            new { merchant, resource, actor, action, reason, trace = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? resource.ToString() });
    public static async Task Emit(NpgsqlConnection c, string merchant, Guid id, string type, object data)
    {
        await c.ExecuteAsync("""
        insert into outbox(event_id,stream_id,stream_version,merchant,type,payload)
        values(gen_random_uuid(),@id,(select coalesce(max(stream_version),0)+1 from outbox where stream_id=@id),@merchant,@type,@payload::jsonb)
        ;
        insert into audit_log(merchant,resource,actor,action,reason,trace) values(@merchant,@id,'worker',@type,@type,@trace)
        """, new { id, merchant, type, payload = Json(data), trace = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? id.ToString() });
    }
    public static Task Queue(NpgsqlConnection c, Guid payment, Guid? operation, string key, DateTime due) =>
        c.ExecuteAsync("insert into jobs(id,payment,operation,dedup_key,available_at,traceparent) values(gen_random_uuid(),@payment,@operation,@key,@due,@trace) on conflict do nothing", new { payment, operation, key, due, trace = System.Diagnostics.Activity.Current?.Id });

    public async Task<Reply> Pay(NpgsqlConnection c, string merchant, PaymentRequest p)
    {
        Rules.Validate(p.OrderId, p.AmountMinor, p.Currency);
        string[] tokens = ["story", "approved", "declined", "lost", "stop", "unavailable", "late", "wrong", "duplicate", "reverse", "notexecuted", "refundlost", "refunddeclined"];
        if (!tokens.Any(x => "tok_demo_" + x == p.PaymentMethodToken) ||
           (Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") is not ("Development" or "Test") && p.PaymentMethodToken is not ("tok_demo_approved" or "tok_demo_declined")))
            throw new Fault(400, "invalid_token");
        Guid paymentId = Guid.NewGuid();
        var args = new
        {
            merchant, paymentId, p.OrderId, p.AmountMinor, p.Currency, p.PaymentMethodToken,
            now = Now, trace = System.Diagnostics.Activity.Current?.Id, jobKey = "route:" + paymentId
        };
        // One statement creates every effect of a new payment. An existing order
        // produces an empty inserted set, including for all dependent writes.
        bool created = await c.ExecuteScalarAsync<bool>("""
            with inserted as (
                insert into payments(id,merchant,order_id,amount,currency,token,created_at,updated_at)
                values(@paymentId,@merchant,@OrderId,@AmountMinor,@Currency,@PaymentMethodToken,@now,@now)
                on conflict do nothing returning id,merchant,amount,currency
            ), queued as (
                insert into jobs(id,payment,dedup_key,available_at,traceparent)
                select gen_random_uuid(),id,@jobKey,@now,@trace from inserted
            ), emitted as (
                insert into outbox(event_id,stream_id,stream_version,merchant,type,payload)
                select gen_random_uuid(),id,1,merchant,'PaymentRequested',
                    jsonb_build_object('amountMinor',amount,'currency',currency) from inserted
            ), audited as (
                insert into audit_log(merchant,resource,actor,action,reason,trace)
                select merchant,id,'merchant','PaymentRequested','PaymentRequested',coalesce(@trace,id::text) from inserted
            )
            select exists(select from inserted)
            """, args);
        if (!created) throw new Fault(409, "order_already_exists", await c.ExecuteScalarAsync<Guid>(
            "select id from payments where merchant=@merchant and order_id=@OrderId", args));
        return new(Json(new { paymentId, status = "Pending", p.OrderId }), "/api/v1/payments/" + paymentId);
    }
    public async Task<Reply> Refund(NpgsqlConnection c, string merchant, Guid payment, RefundRequest r)
    {
        Rules.Validate(r.MerchantRefundId, r.AmountMinor, "AED");
        if (r.ReasonCode is not ("customer_request" or "duplicate" or "other")) throw new Fault(400, "invalid_reason");
        Guid refundId = Guid.NewGuid();
        var args = new { merchant, payment, refundId, r.AmountMinor, r.MerchantRefundId, r.ReasonCode };
        var p = await c.QuerySingleOrDefaultAsync("select * from payments where merchant=@merchant and id=@payment for update", args) ?? throw new Fault(404, "not_found");
        if (p.status != "Succeeded" || p.blocked) throw new Fault(409, "not_refundable");
        new Balance(p.captured, p.reserved, p.refunded).Reserve(r.AmountMinor);
        await c.ExecuteAsync("""
        insert into operations(id,merchant,payment,account,kind,amount,currency)
        select @refundId,merchant,id,account,'Refund',@AmountMinor,currency from payments where id=@payment
        """, args);
        if (await c.ExecuteAsync("""
        insert into refunds(id,merchant,payment,merchant_refund_id,reason)
        values(@refundId,@merchant,@payment,@MerchantRefundId,@ReasonCode) on conflict do nothing
        """, args) == 0) throw new Fault(409, "refund_already_exists");
        await c.ExecuteAsync("update payments set reserved=reserved+@AmountMinor,updated_at=now(),version=version+1 where id=@payment", args);
        await Queue(c, payment, refundId, "refund:" + refundId, Now);
        await Emit(c, merchant, payment, "RefundReserved", new { refundId, r.AmountMinor });
        return new(Json(new { refundId, paymentId = payment, status = "Pending" }), "/api/v1/refunds/" + refundId);
    }
}
