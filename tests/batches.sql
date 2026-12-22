BEGIN;
SET LOCAL work_mem = '64kB';
CREATE FUNCTION series_batch(n int) RETURNS SETOF int STRICT LANGUAGE plcsharp AS $$
    for (int i = 1; i <= n; i++) yield return i % 3 == 0 ? null : -i;
$$;
CREATE FUNCTION series_text(n int) RETURNS SETOF text STRICT LANGUAGE plcsharp AS $$
    for (int i = 1; i <= n; i++) yield return i % 2 == 1 ? new string('界', i) : null;
$$;
CREATE FUNCTION series_fault() RETURNS SETOF int LANGUAGE plcsharp AS $$
    for (int i = 0; i < 300; ++i) yield return i;
    throw new Exception("iterator failure");
$$;
DO $test$
DECLARE n integer;
BEGIN
    FOREACH n IN ARRAY ARRAY[0,1,255,256,257,512,513,8192] LOOP
        IF ARRAY(SELECT v FROM series_batch(n) v) IS DISTINCT FROM
           ARRAY(SELECT CASE WHEN i%3<>0 THEN -i END FROM generate_series(1,n) i) THEN
            RAISE EXCEPTION 'scalar batch size %', n;
        END IF;
    END LOOP;
    IF ARRAY(SELECT t FROM series_text(513) t) IS DISTINCT FROM
        ARRAY(SELECT CASE WHEN i%2=1 THEN repeat('界',i) END FROM generate_series(1,513) i) THEN
        RAISE EXCEPTION 'by-reference batch';
    END IF;
    BEGIN
        PERFORM * FROM series_fault();
        RAISE EXCEPTION 'missing iterator error';
    EXCEPTION WHEN external_routine_exception THEN NULL;
    END;
    IF ARRAY(SELECT series_fault() LIMIT 1) IS DISTINCT FROM ARRAY[0] OR
        (SELECT count(*) FROM series_batch(512)) <> 512 THEN
        RAISE EXCEPTION 'early exit or cleanup';
    END IF;
END
$test$;
-- A three-column batch holds 85 whole rows. Exercise spilled text and
-- arrays, NULLs, a partial final batch and errors after a complete batch.
CREATE FUNCTION batch_table(n int) RETURNS TABLE(id int, label text, data int[])
STRICT LANGUAGE plcsharp AS $$
    for (int i = 1; i <= n; ++i)
        yield return (i, i % 2 == 0 ? null : new string('界', i),
                      i % 3 == 0 ? null : new int?[] { -i, null, i });
$$;
CREATE FUNCTION batch_table_fault() RETURNS TABLE(id int, label text)
LANGUAGE plcsharp AS $$
    for (int i = 1; i <= 129; ++i) yield return (i, "ok");
    throw new Exception("table iteration failed");
$$;
DO $test$
DECLARE n integer;
BEGIN
    FOREACH n IN ARRAY ARRAY[0,1,84,85,86,170,171,513] LOOP
        IF (SELECT count(*) FROM batch_table(n)) <> n OR EXISTS (
            SELECT FROM batch_table(n) WITH ORDINALITY AS t(i, s, a, pos)
            WHERE i IS DISTINCT FROM pos
               OR s IS DISTINCT FROM CASE WHEN i % 2 <> 0 THEN repeat('界',i) END
               OR a IS DISTINCT FROM CASE WHEN i % 3 <> 0 THEN ARRAY[-i,NULL,i] END
        ) THEN
            RAISE EXCEPTION 'table batch of %', n;
        END IF;
    END LOOP;
    BEGIN
        PERFORM * FROM batch_table_fault();
        RAISE EXCEPTION 'missing table iterator error';
    EXCEPTION WHEN external_routine_exception THEN
        IF SQLERRM NOT LIKE '%table iteration failed%' THEN RAISE; END IF;
    END;
    IF (SELECT (batch_table_fault()).id LIMIT 1) IS DISTINCT FROM 1 OR
       (SELECT sum(id) FROM batch_table(3)) IS DISTINCT FROM 6 THEN
        RAISE EXCEPTION 'table early termination or cleanup';
    END IF;
END
$test$;
-- Reuse a single function with different result descriptors. Reject
-- a bad row even if several complete batches precede it.
CREATE FUNCTION batch_record(n int, mode int) RETURNS SETOF record STRICT LANGUAGE plcsharp AS $$
    for (int i = 1; i <= n; ++i)
    {
        if (mode == 1) yield return new object?[] { (long)i };
        else if (mode == 2 && i == n) yield return new object?[] { i };
        else if (mode == 3 && i == n) yield return new object?[] { (long)i, null };
        else if (i % 5 == 0) yield return null;
        else yield return new object?[] { i, new NpgsqlParameter {
            NpgsqlDbType = NpgsqlDbType.Varchar, Value = i % 2 == 0 ? DBNull.Value : $"行{i}" } };
    }
$$;
DO $test$
DECLARE mode integer;
BEGIN
    IF (SELECT count(*) FROM batch_record(513,0) AS r(id int, label varchar)) <> 513 OR EXISTS (
        SELECT FROM ROWS FROM (batch_record(513,0) AS (id int, label varchar))
                    WITH ORDINALITY AS r(id, label, pos)
        WHERE id IS DISTINCT FROM CASE WHEN pos % 5 <> 0 THEN pos END
           OR label IS DISTINCT FROM CASE WHEN pos % 5 <> 0 AND pos % 2 = 1 THEN '行' || pos END
    ) THEN
        RAISE EXCEPTION 'record batches or NULLs';
    END IF;
    FOREACH mode IN ARRAY ARRAY[2,3] LOOP
        BEGIN
            PERFORM * FROM batch_record(257,mode) AS r(id int, label varchar);
            RAISE EXCEPTION 'bad record shape accepted';
        EXCEPTION WHEN external_routine_exception THEN
            IF (mode = 2 AND SQLERRM NOT LIKE '%Expected 2 record fields%') OR
               (mode = 3 AND SQLERRM NOT LIKE '%Record column 1 expects INT4OID%') THEN
                RAISE;
            END IF;
        END;
    END LOOP;
    IF (SELECT sum(id) FROM batch_record(257,1) AS r(id bigint)) IS DISTINCT FROM 33153 THEN
        RAISE EXCEPTION 'record descriptor change or cleanup';
    END IF;
END
$test$;
ROLLBACK;
