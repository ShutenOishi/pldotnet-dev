\set ON_ERROR_STOP on
BEGIN;
CREATE TEMP TABLE ef_items (
    "Id" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    "Label" text UNIQUE, "Amount" integer NOT NULL);
INSERT INTO ef_items ("Label", "Amount") VALUES ('caller', 7), (NULL, 2);

CREATE FUNCTION ef_probe(minimum int, label text) RETURNS int LANGUAGE plcsharp STRICT AS $$
    using var db = new Store(SpiDb.Options<Store>());
    var items = db.Set<Item>();
    var projection = items.Where(i => i.Amount >= minimum).Select(i => i.Label).Single();
    if (projection != "caller" || items.Count(i => i.Label == null) != 1)
        throw new Exception("filter/projection or NULL failed");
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
    items.Add(new Item { Label = label, Amount = total });
    db.SaveChanges();
    return total;

// plcsharp-members
    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Item>().ToTable("ef_items", "pg_temp");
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
    IF NOT EXISTS (SELECT FROM ef_items WHERE "Label" = tag AND "Amount" = 42) THEN
        RAISE EXCEPTION 'caller could not see EF writes';
    END IF;
    RAISE NOTICE 'PASS EF filter, projection, uncommitted rows, CRUD, identity, SUM=42 and failed-save rollback';
END
$check$;
ROLLBACK;
DO $$ BEGIN
    IF to_regclass('pg_temp.ef_items') IS NOT NULL THEN
        RAISE EXCEPTION 'outer rollback failed';
    END IF;
END $$;
