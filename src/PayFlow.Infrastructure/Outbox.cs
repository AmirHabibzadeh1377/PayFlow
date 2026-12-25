using Dapper;
using PayFlow.Application;
namespace PayFlow.Infrastructure;

public sealed partial class Store
{
    public async Task<bool> Publish(Func<Guid, string, Task>? send = null, Action? after = null)
    {
        await using var c = await Open();
        if (send == null && after == null)
        {
            // Local delivery, inbox and checkpoint advance atomically. The broker path remains at least once.
            return await c.ExecuteScalarAsync<int>("""
              with batch as materialized (
                select event_id,stream_id,payload from outbox where published_at is null
                order by occurred_at,stream_version limit 256 for update skip locked
              ), consumed as (
                insert into inbox(source,message_id,hash,payload,state)
                select 'projection',event_id,md5(payload::text),payload,'Applied' from batch on conflict do nothing
              ), latest as (
                select distinct stream_id from batch
              ), checkpoint as (
                insert into projection(stream_id,version,payload)
                select l.stream_id,o.stream_version,jsonb_build_object('type',o.type,'data',o.payload)
                from latest l cross join lateral (select * from outbox where stream_id=l.stream_id order by stream_version desc limit 1) o
                order by l.stream_id
                on conflict(stream_id) do update set version=excluded.version,payload=excluded.payload
                where projection.version<excluded.version
              ), published as (
                update outbox set published_at=now() from batch where outbox.event_id=batch.event_id
                returning outbox.merchant
              )
              select count(*) from (select pg_notify('payflow',merchant) from
                (select distinct merchant from published) changed) notices
              """) > 0;
        }
        var rows = await c.QueryAsync("""
        select event_id,stream_id,jsonb_build_object('eventId',event_id,'streamId',stream_id,'streamVersion',stream_version,
        'schemaVersion',1,'type',type,'merchantId',merchant,'occurredAt',occurred_at,'correlationId',stream_id,'data',payload)::text as envelope
        from outbox where published_at is null order by occurred_at,stream_version limit 32
        """);
        foreach (var row in rows)
        {
            Guid eventId = row.event_id;
            if (send == null) await Project(eventId); else await send((Guid)row.stream_id, (string)row.envelope);
            after?.Invoke();
            await c.ExecuteAsync("update outbox set published_at=now() where event_id=@eventId; select pg_notify('payflow',merchant) from outbox where event_id=@eventId", new { eventId });
        }
        return rows.Any();
    }
    public async Task Project(Guid eventId)
    {
        await using var c = await Open();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("""
        insert into inbox(source,message_id,hash,payload,state) select 'projection',event_id,md5(payload::text),payload,'Applied'
        from outbox where event_id=@eventId on conflict do nothing;
        insert into projection(stream_id,version,payload)
        select stream_id,stream_version,jsonb_build_object('type',type,'data',payload) from outbox
        where stream_id=(select stream_id from outbox where event_id=@eventId) order by stream_version desc limit 1
        on conflict(stream_id) do update set version=excluded.version,payload=excluded.payload
        where projection.version<excluded.version
        """, new { eventId });
        await tx.CommitAsync();
    }
    public async Task Probe()
    {
        await using var c = await Open();
        string? id = await c.ExecuteScalarAsync<string>("update accounts set blocked_until=@until where id=(select id from accounts where blocked_until<=@now limit 1 for update skip locked) returning id", new { now = Now, until = Now.AddSeconds(30) });
        if (id != null && await Providers.Get(id).Probe()) await c.ExecuteAsync("update accounts set failures=0,blocked_until=null where id=@id", new { id });
    }
}
