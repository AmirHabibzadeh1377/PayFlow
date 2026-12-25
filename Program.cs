var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var payments = new Dictionary<Guid, Payment>();
var gate = new object();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/payments", () =>
{
    lock (gate) return payments.Values.OrderByDescending(p => p.Created).ToArray();
});

app.MapPost("/payments", (Charge charge) =>
{
    if (charge.Key == Guid.Empty || charge.Cents is < 1 or > 1000000)
        return Results.BadRequest();

    lock (gate)
    {
        if (payments.TryGetValue(charge.Key, out var existing))
            return existing.Cents == charge.Cents ? Results.Ok(existing) : Results.Conflict();

        var payment = new Payment(charge.Key, charge.Cents, DateTimeOffset.UtcNow, "Paid");
        payments.Add(charge.Key, payment);
        return Results.Created($"/payments/{charge.Key}", payment);
    }
});

app.MapGet("/payments/{key:guid}", (Guid key) =>
{
    lock (gate)
        return payments.TryGetValue(key, out var payment) ? Results.Ok(payment) : Results.NotFound();
});

app.MapPost("/payments/{key:guid}/refund", (Guid key) =>
{
    lock (gate)
    {
        if (!payments.TryGetValue(key, out var payment)) return Results.NotFound();
        payments[key] = payment with { Status = "Refunded" };
        return Results.Ok(payments[key]);
    }
});

app.Run();

record Charge(Guid Key, int Cents);
record Payment(Guid Key, int Cents, DateTimeOffset Created, string Status);
