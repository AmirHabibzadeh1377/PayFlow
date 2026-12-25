using PayFlow.Infrastructure;
using Confluent.Kafka;
using System.Text.Json;

var b = WebApplication.CreateBuilder(args);
b.Register("payflow-worker");
var app = b.Build();
app.MapPrometheusScrapingEndpoint("/telemetry");
Store store = new(b.Configuration["DB"]!, TimeProvider.System);
app.MapGet("/health/live", () => "ok");
app.MapGet("/health/ready", async () => { await using var c = await store.Open(); return "ok"; });
CancellationToken stop = app.Lifetime.ApplicationStopping;
async Task Loop(Func<Task<bool>> work, int delay)
{
    while (!stop.IsCancellationRequested)
    {
        try { if (await work()) continue; }
        catch (Exception e) { Console.Error.WriteLine(e.GetType().Name); }
        await Task.Delay(delay, stop);
    }
}
async Task RunJob(Job job)
{
    try { await store.Process(job, Providers.Get); }
    catch (Exception e)
    {
        Console.Error.WriteLine(e.GetType().Name);
        try { await store.Fail(job, e); }
        catch (Exception failure) { Console.Error.WriteLine(failure.GetType().Name); }
    }
}

async Task Dispatch(Lane lane, int capacity)
{
    List<Task> running = new(capacity);
    try
    {
        await Loop(async () =>
        {
            if (running.Count == capacity) await Task.WhenAny(running);
            running.RemoveAll(t => t.IsCompleted);
            var jobs = await store.ClaimBatch(lane, capacity - running.Count);
            foreach (Job job in jobs) running.Add(RunJob(job));
            return running.Count == capacity;
        }, 25);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    finally { await Task.WhenAll(running); }
}
string? broker = b.Configuration["BROKER"];
const string topic = "payflow-events";
if (args.Contains("consumer"))
{
    using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig { BootstrapServers = broker, GroupId = "reports", EnableAutoCommit = false, AutoOffsetReset = AutoOffsetReset.Earliest }).Build();
    consumer.Subscribe(topic);
    await Loop(async () =>
    {
        var item = consumer.Consume(stop);
        using var doc = JsonDocument.Parse(item.Message.Value);
        try
        {
            using var span = Telemetry.Source.StartActivity("projection", System.Diagnostics.ActivityKind.Consumer);
            await store.Project(doc.RootElement.GetProperty("eventId").GetGuid());
            consumer.Commit(item);
        }
        catch
        {
            consumer.Seek(item.TopicPartitionOffset);
            throw;
        }
        return true;
    }, 1000);
    return;
}
using var producer = string.IsNullOrEmpty(broker) ? null : new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = broker, EnableIdempotence = true, MessageTimeoutMs = 5000 }).Build();
var dispatchers = Enum.GetValues<Lane>().Select(lane =>
    Dispatch(lane, Math.Clamp(b.Configuration.GetValue("Workers:" + lane, 8), 1, 32))).ToArray();
_ = Loop(async () => { await store.Probe(); return false; }, 1000);
_ = Loop(() => store.Publish(producer == null ? null : async (key, value) =>
{
    await producer.ProduceAsync(topic, new() { Key = key.ToString(), Value = value }, stop);
}), 500);
await app.RunAsync();
await Task.WhenAll(dispatchers);
