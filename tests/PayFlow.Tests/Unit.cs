using PayFlow.Domain;

public class Unit
{
    [Theory, InlineData(1), InlineData(42), InlineData(2026), InlineData(991)]
    public void RandomReservations(int seed)
    {
        Random r = new(seed);
        Balance balance = new(100000000, 0, 0);
        Dictionary<int, long> reservations = [];
        for (int i = 1; i <= 10000; i++)
        {
            int id = r.Next(1, i + 1);
            if (reservations.Remove(id, out long amount))
            {
                balance = balance.Complete(amount, r.Next(2) == 0);
                Assert.False(reservations.Remove(id));
            }
            else if (balance.Available > 0)
            {
                long n = Math.Min(r.Next(1, 20000), balance.Available);
                balance = balance.Reserve(n); reservations.Add(i, n);
            }
            Assert.InRange(balance.Reserved + balance.Refunded, 0, balance.Captured);
        }
        Assert.Throws<OverflowException>(() => new Balance(long.MinValue, 1, 0).Available);
    }
    [Fact]
    public void DomainDependencies()
    {
        Assert.All(typeof(Rules).Assembly.GetReferencedAssemblies(), a => Assert.StartsWith("System", a.Name));
    }
    [Fact]
    public void Routing()
    {
        Account a = new("a", "atlas", 10, ["AED", "USD"], 100, true, null);
        Account n = new("n", "nova", 20, ["AED"], 100, true, null);
        Assert.Equal(a, Rules.Route([n, a], "AED", 100, new HashSet<string>()));
        Assert.Null(Rules.Route([n, a], "USD", 100, new HashSet<string> { "a" }));
    }
    [Theory, InlineData(Verdict.Success, "Succeeded"), InlineData(Verdict.Declined, "Failed"), InlineData(Verdict.Unknown, "Unknown"), InlineData(Verdict.NotExecuted, "Pending")]
    public void Transition(Verdict result, string next) => Assert.Equal(next, Rules.Next(result, false, 1, false));
}
