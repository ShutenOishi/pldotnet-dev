-- Run after scalars.sql in the same disposable database. Report only.
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL jit = off;
SET LOCAL max_parallel_workers_per_gather = 0;

CREATE FUNCTION bench_first_value(m int, n int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    using var cmd = new Npgsql.NpgsqlCommand("SELECT $1 + i FROM generate_series(0, $2 - 1) i");
    cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, m);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, n);
    return (int)Spi.ExecuteScalar(cmd)!;
$$;

CREATE TEMP TABLE first_samples (rows_per_call int, round int, ms numeric, bytes bigint, checksum bigint);
DO $$
DECLARE
    n int;
    started timestamptz;
    elapsed numeric;
    allocated bigint;
    actual bigint;
BEGIN
    FOR r IN 0..9 LOOP
        FOREACH n IN ARRAY CASE WHEN r % 2 = 0 THEN ARRAY[1,128] ELSE ARRAY[128,1] END LOOP
            allocated := bench_alloc();
            started := clock_timestamp();
            SELECT sum(bench_first_value(i,n)) INTO actual FROM generate_series(1,1000) i;
            elapsed := extract(epoch FROM clock_timestamp() - started) * 1000;
            allocated := bench_alloc() - allocated;
            IF actual IS DISTINCT FROM 500500 THEN RAISE EXCEPTION 'wrong sum %', actual; END IF;
            IF r > 0 THEN INSERT INTO first_samples VALUES (n, r, elapsed, allocated, actual); END IF;
        END LOOP;
        IF r = 0 THEN PERFORM pg_sleep(0.5); END IF;
    END LOOP;
END $$;
SELECT 'spi_first', 'rows_' || rows_per_call, round, 1000, ms, bytes, checksum
FROM first_samples ORDER BY rows_per_call, round;
ROLLBACK;
