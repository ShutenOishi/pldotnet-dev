-- Run after scalars.sql. Each SQL-to-C# call constructs and disposes a
-- context, unlike the 500-query loop in tests/efbench. Timings are report-only.
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL jit = off;
SET LOCAL max_parallel_workers_per_gather = 0;
CREATE TEMP TABLE context_items ("Id" integer PRIMARY KEY, "Amount" integer NOT NULL);
INSERT INTO context_items SELECT i,i FROM generate_series(1,10) i;
ANALYZE context_items;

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

CREATE TEMP TABLE context_samples (rebuild boolean, round int, ms numeric, bytes bigint, checksum bigint);
DO $$
DECLARE
    rebuild_options boolean;
    started timestamptz;
    elapsed numeric;
    allocated bigint;
    actual bigint;
BEGIN
    FOR r IN 0..9 LOOP
        FOREACH rebuild_options IN ARRAY ARRAY[r % 2 = 0, r % 2 = 1] LOOP
            allocated := bench_alloc();
            started := clock_timestamp();
            SELECT sum(bench_context(i % 10 + 1, rebuild_options))
                INTO actual FROM generate_series(1,500) i;
            elapsed := extract(epoch FROM clock_timestamp() - started) * 1000;
            allocated := bench_alloc() - allocated;
            IF actual IS DISTINCT FROM 2750 THEN RAISE EXCEPTION 'wrong sum %', actual; END IF;
            IF r > 0 THEN INSERT INTO context_samples VALUES (rebuild_options, r, elapsed, allocated, actual); END IF;
        END LOOP;
        IF r = 0 THEN PERFORM pg_sleep(0.5); END IF;
    END LOOP;
END $$;
SELECT 'ef_context', CASE WHEN rebuild THEN 'rebuild' ELSE 'defaults' END,
       round, 500, ms, bytes, checksum
FROM context_samples ORDER BY rebuild, round;
ROLLBACK;
