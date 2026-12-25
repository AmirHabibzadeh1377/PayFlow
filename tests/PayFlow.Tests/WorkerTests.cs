using Dapper;
using PayFlow.Infrastructure;
using static Lab;

public sealed partial class Acceptance
{
    [Fact]
    public async Task ConcurrentClaimsRespectCapacityAndFenceExpiredOwners()
    {
        for (int i = 0; i < 12; i++)
            Assert.Equal(202, (int)(await lab.Post("payments", Pay(order: $"B-{i}"))).StatusCode);

        var batches = await Race(3, _ => lab.Store.ClaimBatch(Lane.Route, 4));
        Assert.All(batches, jobs => Assert.Equal(4, jobs.Count));
        Job[] leased = batches.SelectMany(x => x).ToArray();
        Assert.Equal(12, leased.Select(j => j.Id).Distinct().Count());
        Assert.Empty(await lab.Store.ClaimBatch(Lane.Route, 8));

        lab.Clock.Advance(21);
        var replacement = await lab.Store.ClaimBatch(Lane.Route, 12);
        Assert.Equal(12, replacement.Count);
        foreach (Job job in leased)
        {
            Job current = replacement.Single(x => x.Id == job.Id);
            Assert.NotEqual(job.Owner, current.Owner);
            Assert.Equal(job.Generation + 1, current.Generation);
            await lab.Store.Process(job, Providers.Get);
        }
        Assert.Equal(0, await lab.Count("select count(*) from operations"));
        await Task.WhenAll(replacement.Select(job => lab.Store.Process(job, Providers.Get)));
        Assert.Equal(12, await lab.Count("select count(*) from operations"));
        Assert.Empty(await lab.Store.ClaimBatch(Lane.Route, 8));
        Assert.Equal(8, (await lab.Store.ClaimBatch(Lane.Send, 8)).Count);
        Assert.Equal(4, (await lab.Store.ClaimBatch(Lane.Send, 8)).Count);
    }

    [Fact]
    public async Task InquiryCanRunWhileOlderRoutesAndSendsWait()
    {
        Guid lost = await lab.Create("lost");
        await lab.Step();
        await lab.Step();
        Assert.Equal("Unknown", await lab.Status(lost));
        Assert.Empty(await lab.Store.ClaimBatch(Lane.Query, 1));
        await lab.Post("payments", Pay(order: "next"));
        await lab.Step();
        await lab.Post("payments", Pay(order: "waiting"));
        lab.Clock.Advance(6);
        Job inquiry = Assert.Single(await lab.Store.ClaimBatch(Lane.Query, 8));
        Assert.Equal(lost, inquiry.Payment);
        await lab.Store.Process(inquiry, Providers.Get);
        Assert.Equal("Succeeded", await lab.Status(lost));
        Assert.Single(await lab.Store.ClaimBatch(Lane.Send, 8));
        Assert.Single(await lab.Store.ClaimBatch(Lane.Route, 8));
        Assert.Equal(1, await lab.Count("select requests from ledger where queries=1", lab.AtlasDb));
    }

    [Fact]
    public async Task OpenCircuitDefersRoutingUntilProbeWithinDeadline()
    {
        await using var db = await lab.Store.Open();
        await db.ExecuteAsync("update accounts set blocked_until=@probe where provider='atlas'",
            new { probe = lab.Store.Now.AddSeconds(30) });
        await lab.Create(currency: "USD");
        await lab.Step();
        lab.Clock.Advance(29);
        Assert.Null(await lab.Store.Claim());
        Assert.Equal(1, await lab.Count("select count(*) from routing_decisions"));
        lab.Clock.Advance(4);
        await lab.Step();
        Assert.Equal(0, await NovaCount());
        Assert.Equal(0, await lab.Count("select count(*) from operations"));
    }

    [Fact]
    public async Task SettlementExcludesConcurrentMovementCommit()
    {
        Guid payment = await lab.Create();
        await lab.Step();
        Job job = Assert.Single(await lab.Store.ClaimBatch(Lane.Send, 1));
        await using var db = await lab.Store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await db.ExecuteAsync("select id from accounts where id='shop1-atlas' for update");
        TaskCompletionSource sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task dispatch = lab.Store.Process(job, Providers.Get, () => sent.SetResult());
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await db.ExecuteScalarAsync<bool>("select exists(select 1 from pg_stat_activity where pg_backend_pid()=any(pg_blocking_pids(pid)))"))
            await Task.Delay(20, timeout.Token);
        Assert.Equal(0, await Movements());
        await tx.CommitAsync();
        await dispatch;
        Assert.Equal("Succeeded", await lab.Status(payment));
        Assert.Equal(1, await Movements());
    }
}
