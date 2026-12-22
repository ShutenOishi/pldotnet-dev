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

    // A pool hook can explicitly build the same context model or prime the
    // same parameterized query. Each invocation constructs a fresh context.
    public static int First(int minimum)
    {
        using var db = new Store(SpiDb.Options<Store>());
        if (minimum != 0) return Count(db, minimum);
        _ = db.Model;
        return 0;
    }

    public static string Measure(bool compiled)
    {
        long start = Stopwatch.GetTimestamp();
        using var db = new Store(SpiDb.Options<Store>());
        int Query(int min) => compiled ? Count(db, min) : db.Set<Item>().Count(i => i.Amount >= min);
        if (Query(1) != 10) throw new Exception("count mismatch");
        double first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        // Exercise the parameterized shape and tiered code before timing.
        for (int i = 0; i < 50; i++)
            if (Query(i % 10 + 1) != 10 - i % 10) throw new Exception("warmup mismatch");
        int sum = 0;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 500; i++) sum += Query(i % 10 + 1);
        double warm = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        if (sum != 2750) throw new Exception("parameter mismatch");
        return FormattableString.Invariant($"model={db.Model.GetType().Name} compiled={compiled} first_ms={first:f2} warm500_ms={warm:f3} warm_bytes={allocated} sum={sum}");
    }
}
