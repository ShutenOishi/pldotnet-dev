-- A returned query runs after the C# frame exits. Its parameters are
-- always the original SQL arguments, in declaration order.
\set ON_ERROR_STOP on
BEGIN;
CREATE TEMP TABLE query_work(id int);
CREATE FUNCTION query_int(n int) RETURNS int LANGUAGE plcsharp AS $$
    // plcsharp-query
    if (n == -1) return "SELECT 1 WHERE false";
    if (n == -2) return "SELECT 1 / (i - 2) FROM generate_series(1, 2) AS i";
    if (n == -3) return "SELECT 1::bigint";
    if (n == -4) return "SELECT $1, 1";
    if (n == -5) return "SELECT 1; SELECT 2";
    if (n == -6) return "SELECT 1 FROM pg_sleep(5)";
    return "SELECT $1 + i FROM generate_series(1, 2) AS i;";
$$;
CREATE FUNCTION query_text(n int, t text) RETURNS text LANGUAGE plcsharp AS $$
    // plcsharp-query
    return "SELECT repeat($2, $1)";
$$;
CREATE FUNCTION query_dml(n int) RETURNS int LANGUAGE plcsharp STRICT AS $$
    // plcsharp-query
    return "INSERT INTO pg_temp.query_work SELECT generate_series(1, $1) RETURNING id";
$$;
CREATE FUNCTION query_stable(n int) RETURNS int LANGUAGE plcsharp STABLE AS $$
    // plcsharp-query
    return "INSERT INTO pg_temp.query_work VALUES ($1) RETURNING id";
$$;
CREATE FUNCTION query_nested() RETURNS int LANGUAGE plcsharp AS $$
    try { Spi.ExecuteScalar("SELECT query_int(-2)"); }
    catch (PostgresException e) when (e.SqlState == "22012")
    {
        return (int)Spi.ExecuteScalar("SELECT query_int(41)")!;
    }
    throw new Exception("missing nested query error");
$$;
SET LOCAL pldotnet.max_spi_rows = 2;
DO $test$
DECLARE
    plans int;
    sample text := '世界 '' @a ; $1';
BEGIN
    FOREACH plans IN ARRAY ARRAY[0, 1, 32] LOOP
        PERFORM set_config('pldotnet.max_spi_plans', plans::text, true);
        IF query_int(41) IS DISTINCT FROM 42 OR query_int(9) IS DISTINCT FROM 10
           OR query_int(NULL) IS NOT NULL OR query_int(-1) IS NOT NULL
           OR query_text(800, sample) IS DISTINCT FROM repeat(sample, 800)
           OR query_text(1, NULL) IS NOT NULL OR query_nested() IS DISTINCT FROM 42 THEN
            RAISE EXCEPTION 'query results or nested recovery with % plans', plans;
        END IF;
        BEGIN
            PERFORM query_int(-2);
            RAISE EXCEPTION 'missing late error';
        EXCEPTION WHEN division_by_zero THEN NULL;
        END;
        BEGIN
            PERFORM query_int(-3);
            RAISE EXCEPTION 'wrong query OID';
        EXCEPTION WHEN datatype_mismatch THEN NULL;
        END;
        BEGIN
            PERFORM query_int(-4);
            RAISE EXCEPTION 'wrong column count';
        EXCEPTION WHEN datatype_mismatch THEN NULL;
        END;
        BEGIN
            PERFORM query_int(-5);
            RAISE EXCEPTION 'accepted multiple statements';
        EXCEPTION WHEN external_routine_exception THEN NULL;
        END;
        BEGIN
            PERFORM query_stable(1);
            RAISE EXCEPTION 'STABLE accepted DML';
        EXCEPTION WHEN feature_not_supported THEN NULL;
        END;
        BEGIN
            PERFORM query_dml(3);
            RAISE EXCEPTION 'query row cap ignored';
        EXCEPTION WHEN program_limit_exceeded THEN NULL;
        END;
        IF EXISTS (SELECT FROM query_work) OR query_dml(2) IS DISTINCT FROM 1 THEN
            RAISE EXCEPTION 'returned query write or rollback failed';
        END IF;
        IF (SELECT sum(id) FROM query_work) IS DISTINCT FROM 3 THEN
            RAISE EXCEPTION 'incomplete RETURNING';
        END IF;
        DELETE FROM query_work;
    END LOOP;

    BEGIN
        CREATE FUNCTION bad_query(n int) RETURNS SETOF int LANGUAGE plcsharp AS $body$
            // plcsharp-query
            return "SELECT $1";
        $body$;
        RAISE EXCEPTION 'accepted a set-returning query';
    EXCEPTION WHEN invalid_function_definition THEN NULL;
    END;
END
$test$;
SET LOCAL statement_timeout = '250ms';
DO $test$
BEGIN
    PERFORM query_int(-6);
    RAISE EXCEPTION 'query timeout ignored';
EXCEPTION WHEN query_canceled THEN NULL;
END
$test$;
RESET statement_timeout;
DO $test$
DECLARE
    contexts_before int;
    contexts_after int;
BEGIN
    IF query_int(41) IS DISTINCT FROM 42 THEN RAISE EXCEPTION 'post-timeout query failed'; END IF;
    SELECT count(*) INTO contexts_before FROM pg_backend_memory_contexts
        WHERE name IN ('SPI TupTable', 'SPI Proc', 'SPI Exec');
    FOR i IN 1..256 LOOP
        BEGIN
            PERFORM query_int(-2);
            RAISE EXCEPTION 'expected late error';
        EXCEPTION WHEN division_by_zero THEN NULL;
        END;
        IF query_nested() IS DISTINCT FROM 42 OR query_text(2, 'ab') IS DISTINCT FROM 'abab' THEN
            RAISE EXCEPTION 'failed to recover in iteration %', i;
        END IF;
    END LOOP;
    SELECT count(*) INTO contexts_after FROM pg_backend_memory_contexts
        WHERE name IN ('SPI TupTable', 'SPI Proc', 'SPI Exec');
    IF contexts_after > contexts_before THEN
        RAISE EXCEPTION 'SPI contexts grew from % to %', contexts_before, contexts_after;
    END IF;
    IF NOT EXISTS (SELECT FROM pg_backend_memory_contexts
                   WHERE name = 'CachedPlanSource' AND ident LIKE 'SELECT $1 + i FROM generate_series%') THEN
        RAISE EXCEPTION 'query error left plan cache disabled';
    END IF;
    RAISE NOTICE 'PASS returned scalar queries, original inputs, SQLSTATEs and rollback';
END
$test$;
ROLLBACK;
