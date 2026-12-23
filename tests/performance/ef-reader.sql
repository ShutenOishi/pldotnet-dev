-- Run after scalars.sql. Project 256 integers per compiled EF query.
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL jit = off;
SET LOCAL max_parallel_workers_per_gather = 0;
CREATE TEMP TABLE reader_items ("Id" integer PRIMARY KEY, "Amount" integer NOT NULL);
INSERT INTO reader_items SELECT i, i FROM generate_series(1,257) i;
ANALYZE reader_items;
CREATE FUNCTION bench_projection() RETURNS int LANGUAGE plcsharp AS $$
    using var db = new Store(SpiDb.NoTrackingOptions<Store>());
    int sum = 0;
    for (int i = 0; i < 100; ++i)
        foreach (int amount in Amounts(db, i % 2 + 1))
            sum += amount;
    return sum;

// plcsharp-members
    private static readonly Func<Store, int, IEnumerable<int>> Amounts =
        EF.CompileQuery((Store db, int start) => db.Set<Item>()
            .Where(item => item.Id >= start && item.Id < start + 256)
            .Select(item => item.Amount));

    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Item>().ToTable("reader_items", "pg_temp");
    }

    public sealed class Item
    {
        public int Id { get; set; }
        public int Amount { get; set; }
    }
$$;

CREATE TEMP TABLE projection_samples (round int, ms numeric, bytes bigint, checksum int);
DO $$
DECLARE
    started timestamptz;
    elapsed numeric;
    allocated bigint;
    actual int;
BEGIN
    FOR r IN 0..9 LOOP
        allocated := bench_alloc();
        started := clock_timestamp();
        actual := bench_projection();
        elapsed := extract(epoch FROM clock_timestamp() - started) * 1000;
        allocated := bench_alloc() - allocated;
        IF actual IS DISTINCT FROM 3302400 THEN RAISE EXCEPTION 'wrong projection sum %', actual; END IF;
        IF r > 0 THEN INSERT INTO projection_samples VALUES (r, elapsed, allocated, actual); END IF;
        IF r = 0 THEN PERFORM pg_sleep(0.5); END IF;
    END LOOP;
END $$;
SELECT 'ef_reader', 'compiled', round, 100, ms, bytes, checksum FROM projection_samples ORDER BY round;
ROLLBACK;
