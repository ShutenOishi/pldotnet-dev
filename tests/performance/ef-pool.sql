-- Included by ef-context.sql with -v pool=1. Both paths execute the
-- same compiled query and dispose the context before returning to SQL.
CREATE FUNCTION bench_context(m int, pooled boolean) RETURNS int STRICT LANGUAGE plcsharp AS $$
    using var db = pooled ? SpiDb.Rent<Store>() : new Store(SpiDb.Options<Store>());
    return Count(db, m);

// plcsharp-members
    private static readonly Func<Store, int, int> Count =
        EF.CompileQuery((Store db, int n) => db.Set<Item>().Count(i => i.Amount >= n));

    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Item>().ToTable("context_items", "pg_temp");
    }

    public sealed class Item
    {
        public int Id { get; set; }
        public int Amount { get; set; }
    }
$$;
