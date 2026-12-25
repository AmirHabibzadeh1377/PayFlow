using PayFlow.Domain;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PayFlow.Application;

public record PaymentRequest(string OrderId, long AmountMinor, string Currency, string PaymentMethodToken);
public record RefundRequest(string MerchantRefundId, long AmountMinor, string ReasonCode);
public record Transfer(Guid OperationId, string Account, string Kind, long AmountMinor, string Currency, string Token, string? ChargeReference);
public record Notice(Guid EventId, Guid OperationId, string Account, string Kind, string Reference, string Status, long AmountMinor, string Currency, DateTime OccurredAt);
public record Report(bool Complete, Notice[] Rows);
public interface IProvider
{
    Task<Notice?> Send(Transfer transfer);
    Task<Notice?> Query(Guid operation);
    Task<bool> Probe();
    Verdict Map(string status);
}
public interface IReports { Task<Report> Download(DateOnly day); }
public static class Wire
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static string Json(object value) => JsonSerializer.Serialize(value, Options);
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string Secret(string account) => Environment.GetEnvironmentVariable("HOOK_" + account.Replace('-', '_').ToUpperInvariant()) ?? throw new InvalidOperationException("Missing account key");
    public static byte[] Sign(string secret, string timestamp, byte[] body)
    {
        using IncrementalHash mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        mac.AppendData(Encoding.ASCII.GetBytes(timestamp + "."));
        mac.AppendData(body);
        return mac.GetHashAndReset();
    }
    public static bool Verify(string key, string timestamp, string signature, byte[] body, DateTimeOffset now)
    {
        long seconds = now.ToUnixTimeSeconds();
        if (!long.TryParse(timestamp, out long t) || t < seconds - 300 || t > seconds + 300 || signature.Length != 64) return false;
        try { return CryptographicOperations.FixedTimeEquals(Sign(key, timestamp, body), Convert.FromHexString(signature)); }
        catch (FormatException) { return false; }
    }
}
