-- Run after scalars.sql. Each SQL-to-C# call acquires and disposes a
-- context, unlike the 500-query loop in tests/efbench. Timings are report-only.
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL jit = off;
SET LOCAL max_parallel_workers_per_gather = 0;
CREATE TEMP TABLE context_items ("Id" integer PRIMARY KEY, "Amount" integer NOT NULL);
INSERT INTO context_items SELECT i,i FROM generate_series(1,10) i;
ANALYZE context_items;

\if :{?pool}
\set workload ef_pool
\set variant pooled
\ir ef-pool.sql
\else
\set workload ef_context
\set variant rebuild
CREATE FUNCTION bench_context(m int, rebuild boolean) RETURNS int STRICT LANGUAGE plcsharp AS $$
    var options = rebuild ? SpiDb.Configure(new DbContextOptionsBuilder<Store>()).Options
                          : SpiDb.Options<Store>();
    using var db = new Store(options);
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
\endif

CREATE TEMP TABLE context_samples (alternative boolean, round int, ms numeric, bytes bigint, checksum bigint);
DO $$
DECLARE
    use_alternative boolean;
    started timestamptz;
    elapsed numeric;
    allocated bigint;
    actual bigint;
BEGIN
    FOR r IN 0..9 LOOP
        FOREACH use_alternative IN ARRAY ARRAY[r % 2 = 0, r % 2 = 1] LOOP
            allocated := bench_alloc();
            started := clock_timestamp();
            SELECT sum(bench_context(i % 10 + 1, use_alternative))
                INTO actual FROM generate_series(1,500) i;
            elapsed := extract(epoch FROM clock_timestamp() - started) * 1000;
            allocated := bench_alloc() - allocated;
            IF actual IS DISTINCT FROM 2750 THEN RAISE EXCEPTION 'wrong sum %', actual; END IF;
            IF r > 0 THEN INSERT INTO context_samples VALUES (use_alternative, r, elapsed, allocated, actual); END IF;
        END LOOP;
        IF r = 0 THEN PERFORM pg_sleep(0.5); END IF;
    END LOOP;
END $$;
SELECT :'workload', CASE WHEN alternative THEN :'variant' ELSE 'defaults' END,
       round, 500, ms, bytes, checksum
FROM context_samples ORDER BY alternative, round;
ROLLBACK;
