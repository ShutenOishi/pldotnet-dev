-- Exercise kept and one-shot statements in the same backend.
BEGIN;
SET LOCAL pldotnet.max_spi_plans = 1;
CREATE SCHEMA plan_a;
CREATE SCHEMA plan_b;
CREATE TABLE plan_a.items (v int);
CREATE TABLE plan_b.items (v int);
INSERT INTO plan_a.items VALUES (10), (12);
INSERT INTO plan_b.items VALUES (20);
CREATE FUNCTION public.plan_sum(i int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    using var c = new NpgsqlCommand("SELECT sum(v)::int + $1 FROM items");
    c.Parameters.AddWithValue(NpgsqlDbType.Integer, i);
    return (int)c.ExecuteScalar()!;
$$;
CREATE FUNCTION public.plan_nested(i int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    using var c = new NpgsqlCommand("SELECT public.plan_sum($1)");
    c.Parameters.AddWithValue(NpgsqlDbType.Integer, i);
    return (int)c.ExecuteScalar()!;
$$;
CREATE FUNCTION public.plan_null() RETURNS int LANGUAGE plcsharp AS $$
    using var c = new NpgsqlCommand("SELECT CASE WHEN $1 = NULL THEN 1 ELSE 0 END");
    c.Parameters.AddWithValue(NpgsqlDbType.Integer, DBNull.Value);
    return (int)c.ExecuteScalar()!;
$$;
SET LOCAL search_path = plan_a, public;
DO $test$
BEGIN
    IF plan_sum(20) <> 42 OR plan_sum(10) <> 32 OR plan_nested(1) <> 23 OR plan_nested(2) <> 24 THEN
        RAISE EXCEPTION 'bind or recursive SPI failed';
    END IF;
    SET LOCAL search_path = plan_b, public;
    IF plan_sum(1) <> 21 THEN RAISE EXCEPTION 'search path'; END IF;
    DROP TABLE plan_b.items;
    CREATE TABLE plan_b.items (v bigint);
    INSERT INTO plan_b.items VALUES (30);
    IF plan_sum(1) <> 31 THEN RAISE EXCEPTION 'DDL revalidation'; END IF;
    BEGIN
        DROP TABLE plan_b.items;
        PERFORM plan_sum(1);
        RAISE EXCEPTION 'bad cached relation';
    EXCEPTION WHEN undefined_table THEN NULL;
    END;
    IF plan_sum(2) <> 32 THEN RAISE EXCEPTION 'after rollback'; END IF;
    SET LOCAL transform_null_equals = off;
    IF plan_null() <> 0 THEN RAISE EXCEPTION 'NULL before GUC change'; END IF;
    SET LOCAL transform_null_equals = on;
    IF plan_null() <> 1 THEN RAISE EXCEPTION 'parse GUC change'; END IF;
    SET LOCAL plan_cache_mode = force_generic_plan;
    IF plan_sum(3) <> 33 THEN RAISE EXCEPTION 'generic plan'; END IF;
END
$test$;

CREATE ROLE plan_reader NOLOGIN;
GRANT USAGE ON SCHEMA plan_b TO plan_reader;
GRANT SELECT ON plan_b.items TO plan_reader;
ALTER TABLE plan_b.items ENABLE ROW LEVEL SECURITY;
INSERT INTO plan_b.items VALUES (40);
CREATE POLICY plan_policy ON plan_b.items FOR SELECT TO plan_reader USING (v = 40);
DO $$ BEGIN IF plan_sum(1) <> 71 THEN RAISE EXCEPTION 'owner rows'; END IF; END $$;
SET LOCAL ROLE plan_reader;
DO $$ BEGIN IF plan_sum(1) <> 41 THEN RAISE EXCEPTION 'RLS rows'; END IF; END $$;
RESET ROLE;
DO $$ BEGIN IF plan_sum(1) <> 71 THEN RAISE EXCEPTION 'reset role'; END IF; END $$;

DO $$
    foreach (bool wide in new[] {false, true, false})
    {
        using var c = new NpgsqlCommand("SELECT pg_typeof($1)::text");
        c.Parameters.AddWithValue(wide ? NpgsqlDbType.Bigint : NpgsqlDbType.Integer,
                                  wide ? (object)1L : 1);
        if (!Equals(c.ExecuteScalar(), wide ? "bigint" : "integer")) throw new Exception("plan parameter OID");
    }
    using var n = new NpgsqlCommand("SELECT NULL::int");
    using var empty = new NpgsqlCommand("SELECT 1 WHERE false");
    if (n.ExecuteScalar() != DBNull.Value || empty.ExecuteScalar() != null) throw new Exception("null scalar");
$$ LANGUAGE plcsharp;
-- Count only our marked PG19 plan sources. This checks residency,
-- independently of execution time or the size of a plan in bytes.
SET LOCAL pldotnet.max_spi_plans = 3;
-- An unrelated marked plan must disappear on a change in each GUC storage
-- group, even if the next query itself could use the same generic plan.
CREATE FUNCTION plan_mark() RETURNS int LANGUAGE plcsharp AS $$
    using var c = new NpgsqlCommand("SELECT 42 /*plan_marker*/");
    return (int)c.ExecuteScalar()!;
$$;
DO $test$
DECLARE setting text;
BEGIN
    FOREACH setting IN ARRAY ARRAY['enable_seqscan = off', 'work_mem = 713', 'random_page_cost = 3.125',
                                    'plan_cache_mode = auto', 'search_path = plan_b, public, pg_catalog'] LOOP
        PERFORM plan_mark(), plan_mark();
        IF NOT EXISTS (SELECT FROM pg_backend_memory_contexts
                       WHERE name = 'CachedPlanSource' AND ident = 'SELECT 42 /*plan_marker*/')
        THEN RAISE EXCEPTION 'missing marked plan'; END IF;
        EXECUTE 'SET LOCAL ' || setting;
        PERFORM plan_sum(1);
        IF EXISTS (SELECT FROM pg_backend_memory_contexts
                   WHERE name = 'CachedPlanSource' AND ident = 'SELECT 42 /*plan_marker*/')
        THEN RAISE EXCEPTION 'stale plan after %', setting; END IF;
    END LOOP;
END
$test$;
DO $$
    int total = 0;
    for (var i = 0; i < 1000; ++i)
    {
        using var c = new NpgsqlCommand("SELECT $1::int + " + i + " /*plan_churn*/");
        c.Parameters.AddWithValue(NpgsqlDbType.Integer, 1);
        total += (int)c.ExecuteScalar()!;
    }
    if (total != 500500) throw new Exception("wrong evicted plan");
$$ LANGUAGE plcsharp;
DO $test$
BEGIN
    IF (SELECT count(*) FROM pg_backend_memory_contexts
        WHERE name = 'CachedPlanSource' AND ident LIKE 'SELECT $1::int + %/*plan_churn*/%') <> 3
    THEN RAISE EXCEPTION 'unexpected number of kept SPI plans'; END IF;
END
$test$;
SET LOCAL pldotnet.max_spi_plans = 0;
DO $$ BEGIN IF plan_sum(1) <> 71 THEN RAISE EXCEPTION 'one-shot'; END IF; END $$;
DO $test$
BEGIN
    IF EXISTS (SELECT FROM pg_backend_memory_contexts
               WHERE name = 'CachedPlanSource' AND ident LIKE 'SELECT $1::int + %/*plan_churn*/%')
    THEN RAISE EXCEPTION 'disabled SPI cache still held plans'; END IF;
END
$test$;
ROLLBACK;

-- Bind explicit values without a command object. Keep the same statement
-- rollback, result buffering, row cap and parameter OID rules on this path.
BEGIN;
CREATE TEMP TABLE direct_spi (id integer PRIMARY KEY);
SET LOCAL pldotnet.max_spi_rows = 2;
DO $$
    const string label = "日本語; @p ' $2";
    if (!Equals(Spi.ExecuteScalar("SELECT $1 || $2", (NpgsqlDbType.Text, label), (NpgsqlDbType.Text, "!")), label + "!")
        || Spi.ExecuteScalar("SELECT $1", (NpgsqlDbType.Integer, null)) != DBNull.Value
        || Spi.ExecuteScalar("SELECT $1", (NpgsqlDbType.Text, DBNull.Value)) != DBNull.Value
        || !Equals(Spi.ExecuteScalar("SELECT $1", (NpgsqlDbType.Bigint, -4L)), -4L)
        || Spi.ExecuteScalar("SELECT 1 WHERE false") != null)
        throw new Exception("typed positional SPI parameters");

    using var rows = Spi.ExecuteReader("SELECT i, i + $1 FROM generate_series(1,2) i", (NpgsqlDbType.Integer, 40));
    try {
        Spi.ExecuteScalar("INSERT INTO direct_spi SELECT generate_series(1,3) RETURNING id");
        throw new Exception("missing positional SPI row limit");
    } catch (PostgresException e) when (e.SqlState == "54000") { }
    if (!Equals(Spi.ExecuteScalar("SELECT count(*) FROM direct_spi"), 0L) ||
        !rows.Read() || rows.GetInt32(1) != 41 || !rows.Read() || rows.GetInt32(1) != 42 || rows.Read())
        throw new Exception("positional SPI rollback or reader lifetime");

    var args = Enumerable.Range(1,17).Select(i => (NpgsqlDbType.Integer, (object?)i)).ToArray();
    if (!Equals(Spi.ExecuteScalar("SELECT $17 - $1", args), 16)) throw new Exception("wide positional SPI");
    foreach (string sql in new[] { " ", "SELECT 1\0", "SELECT @p", "SELECT 1; SELECT 2" })
    {
        try { Spi.ExecuteScalar(sql); throw new Exception("accepted invalid positional SQL"); }
        catch (ArgumentException) { }
    }
$$ LANGUAGE plcsharp;
ROLLBACK;

-- ExecuteScalar copies one row. All database work, including errors and
-- row-limit checks after that row, must still happen before it returns.
BEGIN;
CREATE TEMP TABLE scalar_dml (id int);
DO $$
    if (!Equals(Spi.ExecuteScalar("INSERT INTO scalar_dml SELECT generate_series(1,17) RETURNING 42"), 42)
        || !Equals(Spi.ExecuteScalar("SELECT sum(id)::int FROM scalar_dml"), 153)
        || !Equals(Spi.ExecuteScalar("SELECT -i, i::text FROM generate_series(1,17) i"), -1)
        || Spi.ExecuteScalar("SELECT NULLIF(i,1) FROM generate_series(1,17) i") != DBNull.Value
        || Spi.ExecuteScalar("SELECT FROM generate_series(1,17)") != null)
        throw new Exception("first row or multi-row DML failed");
    using var empty = new Npgsql.NpgsqlCommand("SELECT FROM generate_series(1,17); SELECT 42");
    if (Spi.ExecuteScalar(empty) != null) throw new Exception("zero-column first result");
    try
    {
        Spi.ExecuteScalar("SELECT 1 / (i - 3) FROM generate_series(1,3) i");
        throw new Exception("ignored error after first row");
    }
    catch (PostgresException e) when (e.SqlState == "22012") { }
$$ LANGUAGE plcsharp;
ROLLBACK;

-- Keep a single trailing terminator, including ordinary SQL whitespace.
-- Embedded semicolons and names still need the compatibility scanner.
BEGIN;
SET LOCAL pldotnet.max_spi_plans = 4;
DO $$
    const string sql = "SELECT $1::int /*terminated*/;";
    if (!Equals(Spi.ExecuteScalar(sql, (NpgsqlDbType.Integer, 1)), 1)
        || !Equals(Spi.ExecuteScalar(sql, (NpgsqlDbType.Integer, 2)), 2))
        throw new Exception("terminated parameter binding");
    using var direct = Spi.ExecuteReader("SELECT 42; \t\r\n");
    if (!direct.Read() || direct.GetInt32(0) != 42 || direct.NextResult())
        throw new Exception("trailing SQL whitespace");
    using var multiple = new NpgsqlCommand("SELECT ';'::text; SELECT @n;");
    multiple.Parameters.AddWithValue("n", NpgsqlDbType.Integer, 42);
    using var rows = multiple.ExecuteReader();
    if (!rows.Read() || rows.GetString(0) != ";" || !rows.NextResult()
        || !rows.Read() || rows.GetInt32(0) != 42 || rows.NextResult())
        throw new Exception("quoted semicolon or named statement");
    foreach (string invalid in new[] { " ; ", "SELECT 1;;", "SELECT 1; SELECT 2;" })
    {
        try { Spi.ExecuteScalar(invalid); throw new Exception("not one statement"); }
        catch (ArgumentException) { }
    }
$$ LANGUAGE plcsharp;
DO $test$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_backend_memory_contexts
        WHERE name = 'CachedPlanSource' AND ident = 'SELECT $1::int /*terminated*/;') THEN
        RAISE EXCEPTION 'terminated query was not cached';
    END IF;
END
$test$;
ROLLBACK;

-- A newly created type earlier on an unchanged search_path does not alter
-- the old type's OID. Re-resolve the unqualified cast, including on rollback.
BEGIN;
SET LOCAL plan_cache_mode = force_generic_plan;
CREATE SCHEMA type_first;
CREATE SCHEMA type_second;
SET LOCAL search_path = type_first, type_second, public;
CREATE DOMAIN type_second.measure AS integer;
CREATE FUNCTION public.plan_type() RETURNS int LANGUAGE plcsharp AS $$
    return (int)Spi.ExecuteScalar("SELECT pg_typeof(1::measure)::oid::int")!;
$$;
DO $test$
BEGIN
    IF plan_type() IS DISTINCT FROM 'type_second.measure'::regtype::oid::int
       OR plan_type() IS DISTINCT FROM 'type_second.measure'::regtype::oid::int THEN
        RAISE EXCEPTION 'initial cast target';
    END IF;
END
$test$;
SAVEPOINT before_shadow;
CREATE DOMAIN type_first.measure AS bigint;
DO $test$
BEGIN
    IF plan_type() IS DISTINCT FROM 'type_first.measure'::regtype::oid::int THEN
        RAISE EXCEPTION 'cached cast ignored new type earlier in search_path';
    END IF;
END
$test$;
ROLLBACK TO SAVEPOINT before_shadow;
DO $test$
BEGIN
    IF plan_type() IS DISTINCT FROM 'type_second.measure'::regtype::oid::int THEN
        RAISE EXCEPTION 'cached cast retained rolled-back domain';
    END IF;
END
$test$;
ROLLBACK;

-- A new collation can shadow a name without changing the old collation.
BEGIN;
SET LOCAL plan_cache_mode = force_generic_plan;
CREATE SCHEMA cmp_first;
CREATE SCHEMA cmp_second;
SET LOCAL search_path = cmp_first, cmp_second, public;
CREATE COLLATION cmp_second.myorder FROM "C";
CREATE FUNCTION public.plan_coll() RETURNS int LANGUAGE plcsharp AS $$
    return (int)Spi.ExecuteScalar("SELECT pg_collation_for($1 COLLATE myorder)::regcollation::oid::int",
                                   (NpgsqlDbType.Text, "abc"))!;
$$;
DO $test$
BEGIN
    IF plan_coll() IS DISTINCT FROM 'cmp_second.myorder'::regcollation::oid::int
       OR plan_coll() IS DISTINCT FROM 'cmp_second.myorder'::regcollation::oid::int THEN
        RAISE EXCEPTION 'initial collation';
    END IF;
END
$test$;
SAVEPOINT before_shadow;
CREATE COLLATION cmp_first.myorder FROM "POSIX";
DO $test$
BEGIN
    IF plan_coll() IS DISTINCT FROM 'cmp_first.myorder'::regcollation::oid::int THEN
        RAISE EXCEPTION 'cached query ignored new collation earlier in search_path';
    END IF;
END
$test$;
ROLLBACK TO SAVEPOINT before_shadow;
DO $test$
BEGIN
    IF plan_coll() IS DISTINCT FROM 'cmp_second.myorder'::regcollation::oid::int THEN
        RAISE EXCEPTION 'cached query retained rolled-back collation';
    END IF;
END
$test$;
ROLLBACK;

-- A by-value scalar need not build an SPI tuple table. Wider and by-reference
-- results still need the normal receiver, even when the SQL text is unchanged.
BEGIN;
SET LOCAL plan_cache_mode = force_generic_plan;
SET LOCAL pldotnet.max_spi_plans = 4;
CREATE TEMP TABLE scalar_shape (v integer);
INSERT INTO scalar_shape VALUES (42);
DO $$
    const string query = "SELECT * FROM pg_temp.scalar_shape";
    if (!Equals(Spi.ExecuteScalar(query), 42) || !Equals(Spi.ExecuteScalar(query), 42))
        throw new Exception("initial scalar shape");
    Spi.ExecuteScalar("ALTER TABLE pg_temp.scalar_shape ALTER COLUMN v TYPE text USING v::text");
    if (!Equals(Spi.ExecuteScalar(query), "42")) throw new Exception("changed scalar shape");
    Spi.ExecuteScalar("ALTER TABLE pg_temp.scalar_shape ADD COLUMN extra int");
    if (!Equals(Spi.ExecuteScalar(query), "42")) throw new Exception("wide scalar shape");

    foreach (int count in new[] { 64, 65 })
    {
        var args = Enumerable.Range(1, count).Select(i => (NpgsqlDbType.Integer, (object?)i)).ToArray();
        args[count - 1].Item2 = null;
        string sql = $"SELECT COALESCE(${count}, ${count - 1}) - $1";
        if (!Equals(Spi.ExecuteScalar(sql, args), count - 2)) throw new Exception("scalar argument boundary");
    }
$$ LANGUAGE plcsharp;
ROLLBACK;

-- One connection, multiple commands with the same SQL. Binding also
-- depends on the ordered names. Values, OIDs and NULL flags are never cached.
DO $$
    using var conn = new SpiConnection();
    conn.Open();
    const string sql = "SELECT @a AS \"Tag\", @b AS \"tag\", '@a; @b' AS literal /* @a */";
    foreach (var order in new[] { false, false, true, true, false })
    {
        foreach (object value in new object[] { 42, "日本語", DBNull.Value })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            if (order) cmd.Parameters.AddWithValue("b", NpgsqlDbType.Integer, -42);
            cmd.Parameters.AddWithValue("a", value is int ? NpgsqlDbType.Integer : NpgsqlDbType.Text, value);
            if (!order) cmd.Parameters.AddWithValue("b", NpgsqlDbType.Integer, -42);
            using var row = cmd.ExecuteReader();
            if (!row.Read() || !Equals(row["Tag"], value) || row.GetOrdinal("TAG") != 0
                || !Equals(row["tag"], -42) || row.GetString(2) != "@a; @b" || row.Read())
                throw new Exception("stale rewrite or column metadata");
        }
    }
    using var multi = conn.CreateCommand();
    multi.CommandText = "SELECT @v; SELECT @v + 1";
    multi.Parameters.AddWithValue("v", NpgsqlDbType.Integer, 41);
    for (int i = 0; i < 2; ++i)
    {
        using var rows = multi.ExecuteReader();
        if (!rows.Read() || rows.GetInt32(0) != 41 || !rows.NextResult()
            || !rows.Read() || rows.GetInt32(0) != 42 || rows.NextResult())
            throw new Exception("lost statement boundary");
    }
$$ LANGUAGE plcsharp;

-- Named-only batches can bind a different contiguous parameter range
-- per statement. A pre-existing positional placeholder keeps its ordinal.
DO $$
    using var conn = new SpiConnection();
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.Parameters.AddWithValue("a", NpgsqlDbType.Integer, 1);
    cmd.Parameters.AddWithValue("b", NpgsqlDbType.Text, "héllo");
    cmd.Parameters.AddWithValue("c", NpgsqlDbType.Integer, DBNull.Value);
    cmd.Parameters.AddWithValue("d", NpgsqlDbType.Integer, 41);
    cmd.CommandText = "SELECT @d + @a AS \"結果\"; SELECT @d + @c; " +
                      "SELECT @b || '@d;' || @b /* @a */; SELECT @d; SELECT 1 WHERE false";
    for (int i = 0; i < 3; ++i)
    {
        cmd.Parameters[3].Value = 41 + i;
        using var r = cmd.ExecuteReader();
        var copy = new object[2];
        try { r.GetValue(0); throw new Exception("value before first row"); }
        catch (IndexOutOfRangeException) { }
        if (!r.HasRows || r.FieldCount != 1 || r.GetName(0) != "結果" || r.GetFieldType(0) != typeof(int) ||
            !r.Read() || (int)r["結果"] != 42 + i || r.GetValues(copy) != 1 || !Equals(copy[0], 42 + i) ||
            r.GetValues(Array.Empty<object>()) != 0)
            throw new Exception("single-cell metadata or copy");
        try { r.GetName(1); throw new Exception("column beyond field count"); }
        catch (IndexOutOfRangeException) { }
        if (r.Read() || !r.NextResult() || !r.Read() || !r.IsDBNull(0) || r.GetValue(0) != DBNull.Value ||
            !r.NextResult() || !r.Read() || r.GetString(0) != "héllo@d;héllo" ||
            !r.NextResult() || !r.Read() || r.GetInt32(0) != 41 + i ||
            !r.NextResult() || r.HasRows || r.FieldCount != 1 || r.Read() || r.NextResult())
            throw new Exception("statement-local binding or NULL/empty result");
    }
    cmd.CommandText = "SELECT @d - $1; SELECT $2, @a";
    using var mixed = cmd.ExecuteReader();
    if (!mixed.Read() || mixed.GetInt32(0) != 42 || !mixed.NextResult() ||
        !mixed.Read() || mixed.GetString(0) != "héllo" || mixed.GetInt32(1) != 1)
        throw new Exception("mixed positional and named bindings");
$$ LANGUAGE plcsharp;

BEGIN;
SET LOCAL pldotnet.max_spi_plans = 4;
DO $$
    using var conn = new SpiConnection();
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.Parameters.AddWithValue("x", NpgsqlDbType.Integer, 1);
    cmd.Parameters.AddWithValue("y", NpgsqlDbType.Integer, 42);
    cmd.CommandText = "SELECT @x /*batch_range*/;SELECT @y /*batch_range*/";
    using var r = cmd.ExecuteReader();
    if (!r.Read() || r.GetInt32(0) != 1 || !r.NextResult() || !r.Read() || r.GetInt32(0) != 42)
        throw new Exception("shared plan reused a parameter value");
$$ LANGUAGE plcsharp;
DO $test$
BEGIN
    IF (SELECT count(*) FROM pg_backend_memory_contexts
        WHERE name = 'CachedPlanSource' AND ident LIKE 'SELECT $% /*batch_range*/') <> 1 THEN
        RAISE EXCEPTION 'equivalent statements did not share a plan';
    END IF;
END
$test$;
ROLLBACK;

-- Replacing a cast can leave both types and both implementation
-- functions untouched. A generic plan must redo cast selection.
BEGIN;
SET LOCAL plan_cache_mode = force_generic_plan;
CREATE TYPE plan_color AS ENUM ('red', 'blue');
CREATE FUNCTION red_42(plan_color) RETURNS int LANGUAGE sql IMMUTABLE AS 'SELECT 42';
CREATE FUNCTION red_99(plan_color) RETURNS int LANGUAGE sql IMMUTABLE AS 'SELECT 99';
CREATE CAST (plan_color AS int) WITH FUNCTION red_42(plan_color);
CREATE FUNCTION plan_cast() RETURNS int LANGUAGE plcsharp AS $$
    return (int)Spi.ExecuteScalar("SELECT enum_first(NULL::plan_color)::int")!;
$$;
DO $test$
BEGIN
    IF plan_cast() IS DISTINCT FROM 42 OR plan_cast() IS DISTINCT FROM 42 THEN
        RAISE EXCEPTION 'initial cast';
    END IF;
END
$test$;
SAVEPOINT first_cast;
DROP CAST (plan_color AS int);
DO $test$
BEGIN
    PERFORM plan_cast();
    RAISE EXCEPTION 'kept plan reused a dropped cast';
EXCEPTION WHEN cannot_coerce THEN NULL;
END
$test$;
CREATE CAST (plan_color AS int) WITH FUNCTION red_99(plan_color);
DO $test$
BEGIN
    IF plan_cast() IS DISTINCT FROM 99 OR plan_cast() IS DISTINCT FROM 99 THEN
        RAISE EXCEPTION 'kept plan ignored a replacement cast';
    END IF;
END
$test$;
ROLLBACK TO SAVEPOINT first_cast;
DO $test$
BEGIN
    IF plan_cast() IS DISTINCT FROM 42 THEN RAISE EXCEPTION 'kept plan retained rolled-back cast'; END IF;
END
$test$;
ROLLBACK;
