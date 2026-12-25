using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using PayFlow.Application;
using Dapper;
using Npgsql;

static class LabCli
{
    static string Token(string merchant, string role)
    {
        string scope = role switch
        {
            "merchant" => "payments.read payments.write refunds.read refunds.write",
            "support" => "payments.read support.read",
            "finance" => "finance.read finance.write",
            "operator" => "operations.read operations.write",
            "demo" => "payments.read payments.write refunds.read refunds.write support.read finance.read finance.write operations.read operations.write",
            _ => throw new ArgumentException("Unknown role")
        };
        if (merchant is not ("shop1" or "shop2")) throw new ArgumentException("Unknown merchant");
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("payflow-lab", "payflow",
            [new Claim("sub", role), new Claim("merchant", merchant), new Claim("scope", scope)], expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Environment.GetEnvironmentVariable("JWT")!)), "HS256")));
    }
    public static async Task Run(string[] args)
    {
        using HttpClient client = new() { BaseAddress = new(Environment.GetEnvironmentVariable("DEMO_API") ?? "http://127.0.0.1:8080") };
        if (args[0] == "probe") { (await client.GetAsync("/health/ready")).EnsureSuccessStatusCode(); return; }
        if (args[0] == "token") { Console.WriteLine(Token(args.ElementAtOrDefault(1) ?? "shop1", args.ElementAtOrDefault(2) ?? "merchant")); return; }
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("shop1", "demo"));
        await using var db = new NpgsqlConnection(Environment.GetEnvironmentVariable("DB"));
        await db.OpenAsync();
        if (args[0] == "verify")
        {
            (await client.GetAsync("/health/ready")).EnsureSuccessStatusCode();
            if (await db.ExecuteScalarAsync<bool>("""
            select exists(select 1 from payments p where p.captured<>coalesce((select sum(m.amount) from movements m join operations o on o.id=m.operation where o.payment=p.id and m.kind='Capture'),0)
            or p.refunded<>coalesce((select sum(m.amount) from movements m join operations o on o.id=m.operation where o.payment=p.id and m.kind='Refund'),0))
            or exists(select 1 from jobs where state='Dead')
            """)) throw new Exception("Verification failed");
            Console.WriteLine("Ready. Movement balances agree. No dead letters."); return;
        }
        async Task<JsonElement> Get(string path) => await client.GetFromJsonAsync<JsonElement>("/api/v1/" + path);
        async Task<JsonElement> Post(string path, object body, string? key = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/" + path) { Content = JsonContent.Create(body) };
            request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
            using var r = await client.SendAsync(request);
            if (!r.IsSuccessStatusCode) throw new Exception(await r.Content.ReadAsStringAsync());
            return await r.Content.ReadFromJsonAsync<JsonElement>();
        }
        async Task Wait(string path, string status)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (true)
            {
                var data = await Get(path);
                if (data.GetProperty("status").GetString() == status) { Console.WriteLine(data); return; }
                await Task.Delay(150, timeout.Token);
            }
        }
        string key = Guid.NewGuid().ToString("N");
        var input = new PaymentRequest("ORD-" + key, 12500, "AED", "tok_demo_story");
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Post("payments", input, key)));
        Guid id = results.Select(r => r.GetProperty("paymentId").GetGuid()).Distinct().Single();
        string path = "payments/" + id;
        Console.WriteLine($"Five requests, one payment: {id}");
        await Wait(path, "Unknown"); await Wait(path, "Succeeded");
        var refund = await Post(path + "/refunds", new RefundRequest("RET-" + key, 2500, "customer_request"));
        await Wait("refunds/" + refund.GetProperty("refundId").GetGuid(), "Succeeded");
        var payment = await Get(path);
        if (payment.GetProperty("availableToRefundMinor").GetInt64() != 10000) throw new Exception("Wrong balance");
        Console.WriteLine(payment);
        var capture = await db.QuerySingleAsync("select operation,occurred_at from movements m join operations o on o.id=m.operation where o.payment=@id and m.kind='Capture'", new { id });
        Guid operation = capture.operation;
        DateOnly day = DateOnly.FromDateTime((DateTime)capture.occurred_at);
        var cs = new NpgsqlConnectionStringBuilder(db.ConnectionString) { Database = "atlas", Password = Environment.GetEnvironmentVariable("POSTGRES_PASSWORD") };
        await using var atlas = new NpgsqlConnection(cs.ConnectionString);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!await atlas.ExecuteScalarAsync<bool>("select delivered from ledger where id=@operation and effect and requests=1", new { operation })) await Task.Delay(200, limit.Token);
        Console.WriteLine("One Atlas capture, callbacks delivered.");
        Console.WriteLine(await Get(path + "/timeline"));
        if (day >= DateOnly.FromDateTime(DateTime.UtcNow)) throw new Exception("Demo requires a closed sandbox day");
        using var sim = new HttpClient() { BaseAddress = new(Environment.GetEnvironmentVariable("ATLAS")!) };
        sim.DefaultRequestHeaders.Add("X-Account", "shop1-atlas"); sim.DefaultRequestHeaders.Add("X-Key", Wire.Secret("shop1-atlas"));
        var report = new { providerAccountId = "shop1-atlas", businessDate = day };
        async Task Batch(string expected)
        {
            await Post("reconciliation/runs", report);
            var result = await Post("settlements", new { merchantId = "shop1", report.providerAccountId, report.businessDate, currency = "AED" });
            var batch = (await Get("settlements/" + result.GetProperty("batchId").GetGuid())).GetProperty("batch");
            Console.WriteLine(batch);
            if (batch.GetProperty("status").GetString() != expected || (expected == "Finalized" && batch.GetProperty("net").GetDecimal() != 10000))
                throw new Exception("Use a fresh demo day or isolated volume for settlement");
        }
        try { (await sim.PostAsync("fixture/true", null)).EnsureSuccessStatusCode(); await Batch("Blocked"); }
        finally { (await sim.PostAsync("fixture/false", null)).EnsureSuccessStatusCode(); }
        await Batch("Finalized");
    }
}
