using System.Net.Http.Json;
using PayFlow.Domain;
using PayFlow.Application;
namespace PayFlow.Infrastructure;

public abstract class Adapter(HttpClient http, string account) : IProvider, IReports
{
    public abstract Verdict Map(string status);
    public Task<Notice?> Send(Transfer t) => Call(new(HttpMethod.Post, t.Kind == "Capture" ? "charges" : "refunds") { Content = JsonContent.Create(t) });
    public Task<Notice?> Query(Guid id) => Call(new(HttpMethod.Get, "operations/" + id));
    private async Task<Notice?> Call(HttpRequestMessage request)
    {
        using var r = await http.SendAsync(request);
        return r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<Notice>() : null;
    }
    public async Task<bool> Probe() => (await http.GetAsync("health/ready")).IsSuccessStatusCode;
    public async Task<Report> Download(DateOnly day) =>
        await http.GetFromJsonAsync<Report>($"reports/{day:yyyy-MM-dd}?account={account}") ?? throw new InvalidDataException();
}
public sealed class Atlas(HttpClient h, string account) : Adapter(h, account)
{
    public override Verdict Map(string s) => s switch { "approved" => Verdict.Success, "declined" => Verdict.Declined, "not_executed" => Verdict.NotExecuted, _ => Verdict.Unknown };
}
public sealed class Nova(HttpClient h, string account) : Adapter(h, account)
{
    public override Verdict Map(string s) => s switch { "00" => Verdict.Success, "05" => Verdict.Declined, "91-final" => Verdict.NotExecuted, _ => Verdict.Unknown };
}
public static class Providers
{
    private static readonly SocketsHttpHandler Handler = new() { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) };
    public static Adapter Get(string account)
    {
        string provider = account.Split('-')[1];
        var http = new HttpClient(Handler, false)
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable(provider.ToUpperInvariant())!),
            Timeout = TimeSpan.FromSeconds(int.Parse(Environment.GetEnvironmentVariable("TIMEOUT") ?? "3"))
        };
        http.DefaultRequestHeaders.Add("X-Account", account);
        http.DefaultRequestHeaders.Add("X-Key", Wire.Secret(account));
        return provider == "atlas" ? new Atlas(http, account) : new Nova(http, account);
    }
}
