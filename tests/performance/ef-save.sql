-- Run after scalars.sql. Each round saves 16 groups of 16 identity rows.
\set ON_ERROR_STOP on
\if :{?interleaved}
\set variant interleaved
\set check_read true
\else
\set variant identity
\set check_read false
\endif
BEGIN;
SET LOCAL bench.check_read = :'check_read';
CREATE TEMP TABLE save_items ("Id" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                             "Amount" integer NOT NULL);
CREATE FUNCTION bench_save(check_read boolean) RETURNS int STRICT LANGUAGE plcsharp AS $$
    using var db = new Store(SpiDb.Options<Store>());
    int saved = 0;
    for (int batch = 0; batch < 16; ++batch)
    {
        var items = Enumerable.Range(1, 16).Select(i => new Item { Amount = i }).ToArray();
        db.AddRange(items);
        saved += db.SaveChanges();
        if (items.Any(i => i.Id <= 0 || (i.Id - 1) % 16 + 1 != i.Amount))
            throw new Exception("generated key mismatch");
        db.ChangeTracker.Clear();
        if (check_read && CountFrom(db, items[0].Id) != 16)
            throw new Exception("read after save mismatch");
    }
    return saved;

// plcsharp-members
    private static readonly Func<Store, int, int> CountFrom =
        EF.CompileQuery((Store db, int first) => db.Set<Item>().Count(i => i.Id >= first));

    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Item>().ToTable("save_items", "pg_temp");
    }

    public sealed class Item
    {
        public int Id { get; set; }
        public int Amount { get; set; }
    }
$$;

CREATE TEMP TABLE save_samples (round int, ms numeric, bytes bigint, checksum bigint);
DO $$
DECLARE
    started timestamptz;
    elapsed numeric;
    allocated bigint;
    actual int;
    check_read boolean := current_setting('bench.check_read')::boolean;
BEGIN
    FOR r IN 0..9 LOOP
        allocated := bench_alloc();
        started := clock_timestamp();
        actual := bench_save(check_read);
        elapsed := extract(epoch FROM clock_timestamp() - started) * 1000;
        allocated := bench_alloc() - allocated;
        IF actual IS DISTINCT FROM 256 OR
           (SELECT count(*) FROM save_items WHERE ("Id" - 1) % 16 + 1 = "Amount") <> 256 * (r + 1) THEN
            RAISE EXCEPTION 'wrong saved rows at round %', r;
        END IF;
        IF r > 0 THEN INSERT INTO save_samples VALUES (r, elapsed, allocated, actual); END IF;
        IF r = 0 THEN PERFORM pg_sleep(0.5); END IF;
    END LOOP;
END $$;
SELECT 'ef_save', :'variant', round, 256, ms, bytes, checksum FROM save_samples ORDER BY round;
ROLLBACK;
