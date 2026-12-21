using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using PlDotNET.Handler;

namespace Bench;

public sealed class Item
{
    public int Id { get; set; }
    public int Amount { get; set; }
}

public sealed class Store : DbContext
{
    public Store() { }
    public Store(DbContextOptions<Store> options) : base(options) { }

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        // Design-time model generation only.
        if (!options.IsConfigured) options.UseNpgsql();
    }

    protected override void OnModelCreating(ModelBuilder builder) =>
        builder.Entity<Item>().ToTable("items", "pg_temp");
}

public static class Run
{
    private static readonly Func<Store, int, int> Count =
        EF.CompileQuery((Store db, int min) => db.Set<Item>().Count(i => i.Amount >= min));

    public static string Measure(bool compiled)
    {
        long start = Stopwatch.GetTimestamp();
        using var db = new Store(SpiDb.Options<Store>());
        int Query(int min) => compiled ? Count(db, min) : db.Set<Item>().Count(i => i.Amount >= min);
        if (Query(1) != 10) throw new Exception("count mismatch");
        double first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        int sum = 0;
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 500; i++) sum += Query(i % 10 + 1);
        double warm = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (sum != 2750) throw new Exception("parameter mismatch");
        return FormattableString.Invariant($"model={db.Model.GetType().Name} compiled={compiled} first_ms={first:f2} warm500_ms={warm:f2} sum={sum}");
    }
}
