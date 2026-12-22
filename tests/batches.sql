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
ROLLBACK;
