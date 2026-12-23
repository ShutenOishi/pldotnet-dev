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

-- Reuse one connection for reads, inserts and updates, including
-- MaxBatchSize(1) and a failed save between successful operations.
BEGIN;
CREATE TEMP TABLE interleaved ("Id" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                               "Amount" integer NOT NULL UNIQUE);
DO $$
    var builder = SpiDb.Configure(new DbContextOptionsBuilder<Store>());
    builder.UseNpgsql(pg => pg.MaxBatchSize(1));
    using var db = new Store(builder.Options);
    for (int i = 1; i <= 4; ++i)
    {
        var row = new Item { Amount = i };
        db.Add(row);
        if (db.SaveChanges() != 1 || row.Id <= 0 || Read(db, row.Id) != i)
            throw new Exception("read after insert");
        row.Amount = -i;
        if (db.SaveChangesAsync().GetAwaiter().GetResult() != 1 || Read(db, row.Id) != -i)
            throw new Exception("read after update");
        db.AddRange(new Item { Amount = 100 }, new Item { Amount = -i });
        try { db.SaveChanges(); throw new Exception("expected conflict"); }
        catch (DbUpdateException e) when (e.GetBaseException() is PostgresException { SqlState: "23505" }) { }
        db.ChangeTracker.Clear();
        if (Read(db, row.Id) != -i || db.Set<Item>().Count() != i)
            throw new Exception("read after failed save");
    }
    Elog.Notice("PASS interleaved compiled reads and single-command saves");

// plcsharp-members
    private static readonly Func<Store, int, int> Read = EF.CompileQuery(
        (Store db, int id) => db.Set<Item>().Where(i => i.Id == id).Select(i => i.Amount).Single());
    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Item>().ToTable("interleaved", "pg_temp");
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
    Guid readId;
    using (var read = SpiDb.RentNoTracking<Store>())
    {
        readId = read.ContextId.InstanceId;
        if (read.Set<Item>().Single().Amount != 42 + mode || read.ChangeTracker.Entries().Any() ||
            read.ChangeTracker.QueryTrackingBehavior != QueryTrackingBehavior.NoTracking)
            throw new Exception("no-tracking lease retained an entity");
    }
    using var db = SpiDb.Rent<Store>();
    if (db.ContextId.InstanceId != readId || db.ChangeTracker.Entries().Any() || !db.ChangeTracker.AutoDetectChangesEnabled ||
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

-- A timeout in the second modification batch must roll back the first,
-- even if C# catches the wrapped error and returns normally.
BEGIN;
CREATE TEMP TABLE cancel_items ("Id" integer PRIMARY KEY);
CREATE FUNCTION delay_last() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW."Id" = 18 THEN PERFORM pg_sleep(5); END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER cancel_insert BEFORE INSERT ON cancel_items
    FOR EACH ROW EXECUTE FUNCTION delay_last();

CREATE FUNCTION cancel_save(start_id int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    using var db = SpiDb.Rent<Store>();
    if (db.ChangeTracker.Entries().Any()) throw new Exception("failed save retained entries");
    db.AddRange(Enumerable.Range(start_id, 18).Select(i => new Item { Id = i }));
    if (start_id == 0)
    {
        try { db.SaveChangesAsync(new CancellationToken(true)).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return 0; }
        throw new Exception("ignored managed cancellation");
    }
    try { return db.SaveChanges(); }
    catch (DbUpdateException e) when (e.GetBaseException() is PostgresException { SqlState: "57014" })
    {
        return -1;
    }

// plcsharp-members
    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Item>().ToTable("cancel_items", "pg_temp").Property(i => i.Id).ValueGeneratedNever();
    }
    public sealed class Item { public int Id { get; set; } }
$$;
DO $test$
BEGIN
    IF cancel_save(0) IS DISTINCT FROM 0 OR EXISTS (SELECT FROM cancel_items) THEN
        RAISE EXCEPTION 'cancelled async save wrote data';
    END IF;
    IF cancel_save(101) IS DISTINCT FROM 18 THEN RAISE EXCEPTION 'warm save'; END IF;
END
$test$;
SET LOCAL statement_timeout = '500ms';
DO $test$
BEGIN
    PERFORM cancel_save(1);
    RAISE EXCEPTION 'EF swallowed statement timeout';
EXCEPTION WHEN query_canceled THEN NULL;
END
$test$;
RESET statement_timeout;
DO $test$
BEGIN
    IF (SELECT count(*) FROM cancel_items) <> 18 OR EXISTS (SELECT FROM cancel_items WHERE "Id" < 101) THEN
        RAISE EXCEPTION 'partial EF batch or earlier save rolled back';
    END IF;
    IF cancel_save(201) IS DISTINCT FROM 18 THEN RAISE EXCEPTION 'post-timeout save failed'; END IF;
    RAISE NOTICE 'PASS EF cancellation, second-batch timeout 57014 and pooled recovery';
END
$test$;
DO $test$
DECLARE
    before_count int;
    after_count int;
BEGIN
    SELECT count(*) INTO before_count FROM pg_backend_memory_contexts
        WHERE name IN ('SPI TupTable', 'SPI Proc', 'SPI Exec');
    FOR i IN 1..32 LOOP
        BEGIN
            PERFORM cancel_save(101);
            RAISE EXCEPTION 'missing repeated duplicate';
        EXCEPTION WHEN unique_violation THEN NULL;
        END;
        IF cancel_save(1000 + 20 * i) IS DISTINCT FROM 18 THEN RAISE EXCEPTION 'save failed at %', i; END IF;
    END LOOP;
    SELECT count(*) INTO after_count FROM pg_backend_memory_contexts
        WHERE name IN ('SPI TupTable', 'SPI Proc', 'SPI Exec');
    IF after_count > before_count OR (SELECT count(*) FROM cancel_items) <> 36 + 32 * 18 THEN
        RAISE EXCEPTION 'unexpected rows or SPI context growth (% to %)', before_count, after_count;
    END IF;
    RAISE NOTICE 'PASS repeated failed and successful pooled saves in one backend';
END
$test$;
ROLLBACK;
