-- One backend, one transaction and the same rows for all three implementations.
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL jit = off;
SET LOCAL max_parallel_workers_per_gather = 0;
CREATE TEMP TABLE inputs AS
    SELECT i, CASE WHEN i % 2 = 1 THEN i END AS n, repeat('x', 256) AS t
    FROM generate_series(1, 100000) i;
CREATE TEMP TABLE items ("Id" integer PRIMARY KEY, "Amount" integer);
INSERT INTO items SELECT i,i FROM generate_series(1,10) i;
ANALYZE inputs;
ANALYZE items;

CREATE FUNCTION bench_dispatch() RETURNS int LANGUAGE plcsharp AS $$ return 1; $$;
CREATE FUNCTION bench_nullable(i int) RETURNS int LANGUAGE plcsharp AS $$ return i + 1; $$;
CREATE FUNCTION bench_series(n int) RETURNS SETOF int STRICT LANGUAGE plcsharp AS $$
    for (int i = 1; i <= n; i++) yield return i;
$$;
CREATE FUNCTION bench_pairs(n int) RETURNS TABLE(a int, b int) STRICT LANGUAGE plcsharp AS $$
    for (int i = 1; i <= n; i++) yield return (i, 2 * i);
$$;
CREATE FUNCTION bench_records(n int) RETURNS SETOF record STRICT LANGUAGE plcsharp AS $$
    for (int i = 1; i <= n; i++) yield return new object[] { i, 2 * i };
$$;
CREATE FUNCTION bench_count(m int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    using var cmd = new Npgsql.NpgsqlCommand("SELECT count(*)::int FROM pg_temp.items WHERE \"Amount\" >= $1");
    cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, m);
    return (int)Spi.ExecuteScalar(cmd)!;
$$;
CREATE FUNCTION bench_reader(m int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    using var cmd = new Npgsql.NpgsqlCommand("SELECT \"Amount\" FROM pg_temp.items WHERE \"Amount\" >= $1");
    cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, m);
    using var reader = Spi.ExecuteReader(cmd);
    int total = 0;
    while (reader.Read()) total += reader.GetInt32(0);
    return total;
$$;

CREATE FUNCTION pl_dispatch() RETURNS int LANGUAGE plpgsql AS $$ BEGIN RETURN 1; END $$;
CREATE FUNCTION pl_scalar(i int) RETURNS int STRICT LANGUAGE plpgsql AS $$ BEGIN RETURN i + 1; END $$;
CREATE FUNCTION pl_text(t text) RETURNS text STRICT LANGUAGE plpgsql AS $$ BEGIN RETURN t; END $$;
CREATE FUNCTION pl_nullable(i int) RETURNS int LANGUAGE plpgsql AS $$ BEGIN RETURN i + 1; END $$;
CREATE FUNCTION pl_series(n int) RETURNS SETOF int STRICT LANGUAGE plpgsql AS $$
BEGIN
    FOR i IN 1..n LOOP RETURN NEXT i; END LOOP;
END $$;
CREATE FUNCTION pl_pairs(n int) RETURNS TABLE(a int, b int) STRICT LANGUAGE plpgsql AS $$
BEGIN
    FOR i IN 1..n LOOP
        a := i;
        b := 2 * i;
        RETURN NEXT;
    END LOOP;
END $$;
CREATE FUNCTION pl_count(m int) RETURNS int STRICT LANGUAGE plpgsql AS $$
DECLARE total int;
BEGIN
    SELECT count(*)::int INTO total FROM pg_temp.items WHERE "Amount" >= m;
    RETURN total;
END $$;
CREATE FUNCTION pl_reader(m int) RETURNS int STRICT LANGUAGE plpgsql AS $$
DECLARE amount_value int; total int := 0;
BEGIN
    FOR amount_value IN SELECT "Amount" FROM pg_temp.items WHERE "Amount" >= m LOOP
        total := total + amount_value;
    END LOOP;
    RETURN total;
END $$;

-- The SQL floor has no user function. Keep the subqueries correlated.
CREATE TEMP TABLE cases (workload text, operations int, expected bigint, query text, variants text[]);
INSERT INTO cases VALUES
('dispatch', 100000, 100000, 'SELECT sum(%s) FROM inputs',
    ARRAY['bench_dispatch()', 'pl_dispatch()', '1']),
('integer', 100000, 5000150000, 'SELECT sum(%s) FROM inputs',
    ARRAY['bench_scalar(i)', 'pl_scalar(i)', 'i + 1']),
('text', 100000, 25600000, 'SELECT sum(octet_length(%s)) FROM inputs',
    ARRAY['bench_text(t)', 'pl_text(t)', 't']),
('nullable', 100000, 2500000000, 'SELECT sum(coalesce(%s, -1)) FROM inputs',
    ARRAY['bench_nullable(n)', 'pl_nullable(n)', 'n + 1']),
('series', 100000, 5000050000, 'SELECT sum(i) FROM %s i',
    ARRAY['bench_series(100000)', 'pl_series(100000)', 'generate_series(1,100000)']),
('pairs', 100000, 15000150000, 'SELECT sum(a + b) FROM %s',
    ARRAY['bench_pairs(100000)', 'pl_pairs(100000)', '(SELECT i AS a, 2 * i AS b FROM generate_series(1,100000) i) t']),
('spi_scalar', 5000, 27500, 'SELECT sum(%s) FROM generate_series(1,5000) i',
    ARRAY['bench_count(i % 10 + 1)', 'pl_count(i % 10 + 1)',
          '(SELECT count(*)::int FROM pg_temp.items WHERE "Amount" >= i % 10 + 1)']),
('spi_reader', 5000, 192500, 'SELECT sum(%s) FROM generate_series(1,5000) i',
    ARRAY['bench_reader(i % 10 + 1)', 'pl_reader(i % 10 + 1)',
          '(SELECT sum("Amount")::int FROM pg_temp.items WHERE "Amount" >= i % 10 + 1)']);

-- Use the same SQL and PL/pgSQL controls as the declared pair.
INSERT INTO cases
SELECT 'records', operations, expected, query,
       ARRAY['bench_records(100000) AS t(a int, b int)', variants[2], variants[3]]
FROM cases WHERE workload = 'pairs';

-- The paired reference uses this driver with its own, older scalars.sql.
INSERT INTO cases
SELECT 'text_utf8', operations, expected, query, ARRAY['bench_text_utf8(t)', variants[2], variants[3]]
FROM cases WHERE workload = 'text' AND to_regprocedure('bench_text_utf8(text)') IS NOT NULL;

INSERT INTO cases
SELECT workload || '_positional', operations, expected, query,
       ARRAY[replace(variants[1], 'bench_', 'bench_positional_'), variants[2], variants[3]]
FROM cases WHERE workload IN ('spi_scalar','spi_reader')
    AND to_regprocedure('bench_positional_count(integer)') IS NOT NULL;

INSERT INTO cases
SELECT 'spi_scalar_query', operations, expected, query,
       ARRAY['bench_query_count(i % 10 + 1)', variants[2], variants[3]]
FROM cases WHERE workload = 'spi_scalar' AND to_regprocedure('bench_query_count(integer)') IS NOT NULL;

CREATE TEMP TABLE samples (workload text, implementation text, round int, operations int,
                           elapsed_ms numeric, bytes bigint, checksum bigint);
DO $$
DECLARE
    test cases%ROWTYPE;
    variant int;
    statement text;
    started timestamptz;
    elapsed numeric;
    allocated bigint;
    actual bigint;
BEGIN
    FOR r IN 0..9 LOOP
        FOR test IN SELECT * FROM cases ORDER BY workload LOOP
            FOR position IN 0..2 LOOP
                variant := (position + r) % 3 + 1;
                statement := format(test.query, test.variants[variant]);
                allocated := CASE WHEN variant = 1 THEN bench_alloc() END;
                started := clock_timestamp();
                EXECUTE statement INTO actual;
                elapsed := extract(epoch FROM clock_timestamp() - started) * 1000;
                IF variant = 1 THEN allocated := bench_alloc() - allocated; END IF;
                IF actual IS DISTINCT FROM test.expected THEN
                    RAISE EXCEPTION '% returned %, expected %', statement, actual, test.expected;
                END IF;
                IF r > 0 THEN
                    INSERT INTO samples VALUES (test.workload, (ARRAY['csharp','plpgsql','sql'])[variant],
                                                r, test.operations, elapsed, allocated, actual);
                END IF;
            END LOOP;
        END LOOP;
        IF r = 0 THEN PERFORM pg_sleep(0.5); END IF;
    END LOOP;
END $$;
SELECT * FROM samples ORDER BY workload, implementation, round;
ROLLBACK;
