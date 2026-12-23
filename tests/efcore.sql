\set ON_ERROR_STOP on
-- This table outlives the outer rollback. No EF-inserted row may survive.
CREATE TEMP TABLE ef_tags ("Id" uuid PRIMARY KEY, "ItemId" integer NOT NULL,
    "Active" boolean NOT NULL, "Day" date NOT NULL, "Data" bytea NOT NULL);
BEGIN;
CREATE TEMP TABLE ef_items (
    "Id" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    "Label" text UNIQUE, "Amount" integer NOT NULL);
INSERT INTO ef_items ("Label", "Amount") VALUES ('caller', 7), (NULL, 2);

CREATE FUNCTION ef_probe(minimum int, label text) RETURNS int LANGUAGE plcsharp STRICT AS $$
    var defaults = SpiDb.Options<Store>();
    using var db = new Store(defaults);
    using (var second = new Store(SpiDb.Options<Store>()))
    using (var custom = new Store(SpiDb.Configure(new DbContextOptionsBuilder<Store>())
        .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options))
    {
        second.Add(new Item { Label = "local" });
        if (!ReferenceEquals(defaults, SpiDb.Options<Store>()) ||
            ReferenceEquals(db.Database.GetDbConnection(), second.Database.GetDbConnection()) ||
            db.ChangeTracker.HasChanges() || !second.ChangeTracker.HasChanges() ||
            custom.ChangeTracker.QueryTrackingBehavior != QueryTrackingBehavior.NoTracking ||
            db.ChangeTracker.QueryTrackingBehavior != QueryTrackingBehavior.TrackAll)
            throw new Exception("shared defaults leaked state between contexts");
    }
    var items = db.Set<Item>();
    if (db.Database.GetDbConnection() is not SpiConnection || db.Database.GetConnectionString() is { Length: > 0 })
        throw new Exception("expected a connection-string-free SPI context");
    var projection = items.Where(i => i.Amount >= minimum).Select(i => i.Label).Single();
    if (projection != "caller" || items.Count(i => i.Label == null) != 1)
        throw new Exception("filter/projection or NULL failed");
    var key = Guid.Parse("defc0000-0000-0000-0000-000000000001");
    var day = new DateOnly(2024, 2, 29);
    db.Add(new Tag { Id = key, ItemId = 1, Active = true, Day = day, Data = [0, 255] });
    if (db.SaveChanges() != 1) throw new Exception("tag insert failed");
    var pair = (from t in db.Set<Tag>()
                join i in items on t.ItemId equals i.Id
                where t.Id == key && t.Day == day
                select new { i.Label, t.Id, t.Day, t.Active, t.Data }).Single();
    if (pair.Label != "caller" || pair.Id != key || pair.Day != day || !pair.Active ||
        pair.Data is not [0, 255]) throw new Exception("typed join failed");
    var row = new Item { Label = label, Amount = 10 };
    items.Add(row);
    if (db.SaveChanges() != 1 || row.Id <= 2) throw new Exception("insert/RETURNING failed");
    row.Amount = 33;
    if (db.SaveChanges() != 1 || items.Single(i => i.Label == label).Id != row.Id)
        throw new Exception("update failed");
    int total = items.Sum(i => i.Amount);
    items.Remove(row);
    if (db.SaveChanges() != 1 || items.Any(i => i.Label == label))
        throw new Exception("delete failed");

    // An error on the second command must undo the first within SaveChanges.
    items.AddRange(new Item { Label = "first" }, new Item { Label = "first" });
    try { db.SaveChanges(); throw new Exception("missing unique violation"); }
    catch (DbUpdateException e) when (e.GetBaseException() is PostgresException { SqlState: "23505" }) { }
    db.ChangeTracker.Clear();
    if (items.Count() != 2) throw new Exception("partial SaveChanges");
    items.Remove(new Item { Id = 100000 });
    try { db.SaveChanges(); throw new Exception("missing concurrency error"); }
    catch (DbUpdateConcurrencyException e) when (e.Entries.Count == 1) { }
    db.ChangeTracker.Clear();
    items.Add(new Item { Label = label, Amount = total });
    if (db.SaveChangesAsync().GetAwaiter().GetResult() != 1 ||
        items.CountAsync().GetAwaiter().GetResult() != 3 ||
        Count(db, 5) != 2 || Count(db, 40) != 1)
        throw new Exception("compiled query or synchronous async fallback failed");
    return total;

// plcsharp-members
    private static readonly Func<Store, int, int> Count =
        EF.CompileQuery((Store db, int n) => db.Set<Item>().Count(i => i.Amount >= n));

    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Item>().ToTable("ef_items", "pg_temp");
            model.Entity<Tag>().ToTable("ef_tags", "pg_temp");
        }
    }
    public sealed class Tag
    {
        public Guid Id { get; set; }
        public int ItemId { get; set; }
        public bool Active { get; set; }
        public DateOnly Day { get; set; }
        public required byte[] Data { get; set; }
    }
    public sealed class Item
    {
        public int Id { get; set; }
        public string? Label { get; set; }
        public int Amount { get; set; }
    }
$$;

DO $check$
DECLARE
    tag text := 'café '' @p0 ; 世界';
BEGIN
    IF ef_probe(5, tag) IS DISTINCT FROM 42 THEN
        RAISE EXCEPTION 'EF aggregate failed';
    END IF;
    IF NOT EXISTS (SELECT FROM ef_items WHERE "Label" = tag AND "Amount" = 42)
        OR (SELECT count(*) FROM ef_tags) <> 1 THEN
        RAISE EXCEPTION 'caller could not see EF writes';
    END IF;
    RAISE NOTICE 'PASS EF compiled query, concurrency conflict and synchronous async fallback';
    RAISE NOTICE 'PASS EF join with UUID, date, boolean and bytea';
    RAISE NOTICE 'PASS EF filter, projection, uncommitted rows, CRUD, identity, SUM=42 and failed-save rollback';
END
$check$;
ROLLBACK;
DO $$ BEGIN
    IF to_regclass('pg_temp.ef_items') IS NOT NULL OR EXISTS (SELECT FROM ef_tags) THEN
        RAISE EXCEPTION 'outer rollback failed';
    END IF;
    RAISE NOTICE 'PASS caller rollback removed EF writes';
END $$;
DROP TABLE pg_temp.ef_tags;

-- Cross the modification batch boundary. Inspect identities, updates and
-- deletes separately, including a zero-row operation after a successful one.
BEGIN;
CREATE TEMP TABLE batch_items ("Id" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                              "Amount" integer NOT NULL UNIQUE);
DO $$
    using var db = new Store(SpiDb.Options<Store>());
    using var query = new Store(SpiDb.NoTrackingOptions<Store>());
    var items = Enumerable.Range(1, 35).Select(i => new Item { Amount = i }).ToArray();
    db.AddRange(items);
    if (db.SaveChanges() != items.Length || items.Any(i => i.Id != i.Amount))
        throw new Exception("batched identity propagation");
    foreach (var item in items) item.Amount += 100;
    if (db.SaveChangesAsync().GetAwaiter().GetResult() != 35 ||
        query.Set<Item>().ToList().Any(i => i.Amount != i.Id + 100) ||
        query.ChangeTracker.Entries().Any() ||
        !ReferenceEquals(SpiDb.NoTrackingOptions<Store>(), SpiDb.NoTrackingOptions<Store>()))
        throw new Exception("batched update or no-tracking query");

    db.RemoveRange(items.Take(17));
    var missing = new Item { Id = 9000 };
    db.Remove(missing);
    try { db.SaveChanges(); throw new Exception("missing batched concurrency error"); }
    catch (DbUpdateConcurrencyException e) when (e.Entries.Count == 1 && ReferenceEquals(e.Entries[0].Entity, missing)) { }
    db.ChangeTracker.Clear();
    if (query.Set<Item>().Count() != 35) throw new Exception("earlier batch survived failed save");
    db.RemoveRange(items);
    if (db.SaveChanges() != 35 || query.Set<Item>().Any()) throw new Exception("batched delete");

    var duplicates = Enumerable.Range(1, 20).Select(i => new Item { Amount = i % 19 }).ToArray();
    db.AddRange(duplicates);
    try { db.SaveChanges(); throw new Exception("missing duplicate"); }
    catch (DbUpdateException e) when (e.GetBaseException() is PostgresException { SqlState: "23505" }) { }
    if (query.Set<Item>().Any()) throw new Exception("partial insert after failed second batch");
    Elog.Notice("PASS EF multi-batch identities, concurrency, rollback and no-tracking queries");

// plcsharp-members
    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Item>().ToTable("batch_items", "pg_temp");
    }
    public sealed class Item
    {
        public int Id { get; set; }
        public int Amount { get; set; }
    }
$$ LANGUAGE plcsharp;
ROLLBACK;

-- Rent a stateless context across SQL invocations. EF resets its tracker
-- after disposal, including after a failed save. Active leases cannot alias.
BEGIN;
CREATE TEMP TABLE lease_items ("Id" int PRIMARY KEY, "Amount" int NOT NULL UNIQUE);
INSERT INTO lease_items VALUES (1, 42);
CREATE FUNCTION lease_probe(mode int) RETURNS uuid LANGUAGE plcsharp STRICT AS $$
    using var db = SpiDb.Rent<Store>();
    if (db.ChangeTracker.Entries().Any() || !db.ChangeTracker.AutoDetectChangesEnabled ||
        db.ChangeTracker.QueryTrackingBehavior != QueryTrackingBehavior.TrackAll ||
        db.Database.GetDbConnection().State != ConnectionState.Closed)
        throw new Exception("pooled state leaked");
    if (db.Set<Item>().Single().Amount != 42 + mode) throw new Exception("stale tracked entity");
    if (mode == 0)
    {
        db.Add(new Item { Id = 2, Amount = 42 });
        try { db.SaveChanges(); throw new Exception("expected conflict"); }
        catch (DbUpdateException e) when (e.GetBaseException() is PostgresException { SqlState: "23505" }) { }
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        db.Database.OpenConnection();
    }
    else
    {
        using var other = SpiDb.Rent<Store>();
        if (ReferenceEquals(other, db) || other.ChangeTracker.Entries().Any() ||
            ReferenceEquals(db.Database.GetDbConnection(), other.Database.GetDbConnection()))
            throw new Exception("concurrent leases alias");
        using var ordinary = new Store(SpiDb.Options<Store>());
        if (ordinary.Set<Item>().Count() != 1) throw new Exception("ordinary context after rent");
    }
    return db.ContextId.InstanceId;

// plcsharp-members
    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Item>().ToTable("lease_items", "pg_temp");
    }
    public sealed class Item
    {
        public int Id { get; set; }
        public int Amount { get; set; }
    }
$$;
DO $test$
DECLARE
    first_id uuid := lease_probe(0);
BEGIN
    UPDATE lease_items SET "Amount" = 43;
    IF first_id IS DISTINCT FROM lease_probe(1) THEN RAISE EXCEPTION 'no context reuse'; END IF;
    RAISE NOTICE 'PASS EF pooled lease reset, independent active contexts and failed-save recovery';
END
$test$;
ROLLBACK;
