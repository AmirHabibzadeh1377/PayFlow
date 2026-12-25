namespace PayFlow.Domain;

public sealed class Fault(int status, string code, Guid? existing = null) : Exception(code)
{
    public int Status => status;
    public Guid? Existing => existing;
}
public readonly record struct Balance(long Captured, long Reserved, long Refunded)
{
    public long Available => Captured - Reserved - Refunded;
    public Balance Reserve(long amount) => amount > 0 && amount <= Available
        ? this with { Reserved = Reserved + amount } : throw new Fault(409, "refund_limit_exceeded");
    public Balance Complete(long amount, bool success) => amount > 0 && amount <= Reserved
        ? new(Captured, Reserved - amount, Refunded + (success ? amount : 0)) : throw new Fault(409, "invalid_reservation");
}
public record Account(string Id, string Provider, int Priority, string[] Currencies, long Ceiling, bool Enabled, DateTime? BlockedUntil) { private Account() : this("", "", 0, [], 0, false, null) { } }
public enum Verdict { Success, Declined, NotExecuted, Unknown }
public static class Rules
{
    public static void Validate(string id, long amount, string currency)
    {
        if (id is not { Length: >= 1 and <= 64 } || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ||
           amount is < 1 or > 100_000_000) throw new Fault(400, "invalid_order_or_amount");
        if (currency is not ("AED" or "USD")) throw new Fault(422, "unsupported_currency");
    }
    public static string Filter(Account a, string currency, long amount, ISet<string> tried) =>
        !a.Enabled ? "disabled" : !a.Currencies.Contains(currency) ? "currency" : a.Ceiling < amount ? "limit" :
        tried.Contains(a.Id) ? "already_attempted" : a.BlockedUntil != null ? "circuit_open" : "eligible";
    public static Account? Route(IEnumerable<Account> accounts, string currency, long amount, ISet<string> tried) =>
        tried.Count >= 2 ? null : accounts.Where(a => Filter(a, currency, amount, tried) == "eligible")
          .OrderBy(a => a.Priority).ThenBy(a => a.Provider, StringComparer.Ordinal).FirstOrDefault();
    public static string Next(Verdict result, bool refund, int attempt, bool exhausted) => result switch
    {
        Verdict.Success => "Succeeded",
        Verdict.Declined => "Failed",
        Verdict.NotExecuted => !refund && attempt < 2 ? "Pending" : "Failed",
        _ => exhausted ? "NeedsReview" : "Unknown"
    };
}
