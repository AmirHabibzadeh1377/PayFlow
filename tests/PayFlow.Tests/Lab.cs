using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Testcontainers.PostgreSql;
using PayFlow.Application;
using PayFlow.Infrastructure;
using Dapper;

public sealed class VirtualClock : TimeProvider
{
    public DateTimeOffset Value = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Value;
    public void Advance(int seconds) => Value = Value.AddSeconds(seconds);
}
public sealed class Lab : IAsyncLifetime
{
    private readonly PostgreSqlContainer pg = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
    private readonly List<Process> children = [];
    public readonly VirtualClock Clock = new();
    public string Db = "", AtlasDb = "", NovaDb = "";
    public Store Store = null!;
    public HttpClient Api = null!;
    public string Key() => Guid.NewGuid().ToString("N");
    private readonly string jwt = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public string Token(string merchant = "shop1", string scope = "payments.read payments.write refunds.read refunds.write support.read operations.write finance.read finance.write operations.read") =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("payflow-lab", "payflow",
        [new Claim("merchant", merchant), new Claim("scope", scope), new Claim("sub", "lab")], expires: DateTime.UtcNow.AddMinutes(15),
        signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt)), "HS256")));

    private async Task<HttpClient> Start(string project, string db, string provider = "")
    {
        using TcpListener port = new(IPAddress.Loopback, 0);
        port.Start();
        string url = "http://127.0.0.1:" + ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        DirectoryInfo bin = new(AppContext.BaseDirectory);
        string root = bin.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        string folder = Path.Combine(root, "src", "PayFlow." + project);
        ProcessStartInfo psi = new("dotnet") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder };
        psi.ArgumentList.Add(Path.Combine(folder, "bin", bin.Parent.Name, "net10.0", "PayFlow." + project + ".dll"));
        psi.Environment["ASPNETCORE_URLS"] = url;
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Test";
        psi.Environment["DB"] = db;
        psi.Environment["JWT"] = jwt;
        psi.Environment["CALLBACK"] = "";
        psi.Environment["PROVIDER"] = provider;
        psi.Environment["Logging__LogLevel__Default"] = "Warning";
        Process p = Process.Start(psi)!;
        children.Add(p);
        HttpClient client = new() { BaseAddress = new(url) };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!p.HasExited)
        {
            try { if ((await client.GetAsync("/health/ready", limit.Token)).IsSuccessStatusCode) return client; }
            catch (HttpRequestException) { }
            await Task.Delay(100, limit.Token);
        }
        throw new Exception(project + " failed to start");
    }
    public async Task InitializeAsync()
    {
        await pg.StartAsync();
        Db = pg.GetConnectionString();
        Store = new(Db, Clock);
        await using var c = await Store.Open();
        await c.ExecuteAsync("create database atlas");
        await c.ExecuteAsync("create database nova");
        AtlasDb = new NpgsqlConnectionStringBuilder(Db) { Database = "atlas" }.ConnectionString;
        NovaDb = new NpgsqlConnectionStringBuilder(Db) { Database = "nova" }.ConnectionString;
        foreach (string account in new[] { "SHOP1_ATLAS", "SHOP2_ATLAS", "SHOP1_NOVA", "SHOP2_NOVA" })
            Environment.SetEnvironmentVariable("HOOK_" + account, Key());
        foreach (var pair in new[] { ("atlas", AtlasDb), ("nova", NovaDb) })
        {
            var sim = await Start("ProviderSimulator", pair.Item2, pair.Item1);
            Environment.SetEnvironmentVariable(pair.Item1.ToUpperInvariant(), sim.BaseAddress!.ToString());
        }
        await using (var schema = new Schema(Db)) { await schema.Upgrade(); await schema.Upgrade(); }
        Api = await Start("Api", Db);
        Api.DefaultRequestHeaders.Authorization = new("Bearer", Token());
    }
    public async Task DisposeAsync()
    {
        foreach (Process p in children) { if (!p.HasExited) p.Kill(true); p.Dispose(); }
        await pg.DisposeAsync();
    }
    public async Task Reset()
    {
        Clock.Value = DateTimeOffset.UtcNow.AddSeconds(5);
        await using var c = await Store.Open();
        await c.ExecuteAsync("truncate payments,operations,refunds,audit_log,routing_decisions,movements,idempotency,jobs,outbox,inbox,projection,discrepancies,settlement_items,settlement_batches,report_rows,reconciliation_runs;update accounts set failures=0,blocked_until=null,enabled=true");
        foreach (string db in new[] { AtlasDb, NovaDb })
        {
            await using var sim = new NpgsqlConnection(db);
            await sim.ExecuteAsync("truncate ledger");
        }
    }
    public async Task<int> Count(string sql, string? db = null)
    {
        await using var c = new NpgsqlConnection(db ?? Db);
        return await c.ExecuteScalarAsync<int>(sql);
    }
    public async Task Step(Action? after = null)
    {
        Job j = await Store.Claim() ?? throw new Exception("No job ready");
        await Store.Process(j, Providers.Get, after);
    }
    public async Task<HttpResponseMessage> Post(string path, object body, string? key = null, string? token = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/" + path) { Content = JsonContent.Create(body) };
        req.Headers.Add("Idempotency-Key", key ?? Key());
        if (token != null) req.Headers.Authorization = new("Bearer", token);
        return await Api.SendAsync(req);
    }
    public static PaymentRequest Pay(string mode = "approved", long amount = 12500, string order = "ORD-1001", string currency = "AED") => new(order, amount, currency, "tok_demo_" + mode);
    public static RefundRequest Refund(long amount = 2500, string id = "ret") => new(id, amount, "customer_request");
    public async Task<Guid> Create(string mode = "approved", long amount = 12500, string currency = "AED")
    {
        var r = await Post("payments", Pay(mode, amount, currency: currency));
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        return Guid.Parse(r.Headers.Location!.ToString().Split('/')[^1]);
    }
    public async Task<JsonElement> Get(Guid id) => await Api.GetFromJsonAsync<JsonElement>("/api/v1/payments/" + id);
    public async Task<string> Status(Guid id) => (await Get(id)).GetProperty("status").GetString()!;
    public async Task<Guid> Paid(string mode = "approved", long amount = 12500)
    {
        Guid id = await Create(mode, amount); await Step(); await Step(); Assert.Equal("Succeeded", await Status(id)); return id;
    }
}
