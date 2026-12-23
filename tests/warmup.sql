-- This session starts with a two-entry cache. Prove both good functions
-- were compiled during login, even with missing and malformed entries.
DO $test$
BEGIN
    IF current_setting('pldotnet.max_cached_functions') <> '2' THEN
        RAISE EXCEPTION 'session preload failed';
    END IF;
    BEGIN
        PERFORM smoke_versions();
        RAISE EXCEPTION 'session warmup did not populate both cache slots';
    EXCEPTION WHEN program_limit_exceeded THEN NULL;
    END;
    IF smoke_add(12,30) IS DISTINCT FROM 42 OR
       pldotnet.plcsharp_warmup() <> 0 OR pldotnet.plcsharp_warmup(NULL) <> 0 OR
       pldotnet.plcsharp_warmup(ARRAY[to_regprocedure('public.optional_missing()')]) <> 0 OR
       pldotnet.plcsharp_warmup(ARRAY['smoke_add(int,int)'::regprocedure,
                                   NULL, 0::regprocedure, 'pg_catalog.now()', 'smoke_versions()',
                                   '"warm;up".warm_throw()']) <> 2 THEN
        RAISE EXCEPTION 'SQL warmup or cache hit failed';
    END IF;
    BEGIN
        PERFORM pldotnet.plcsharp_warmup(array_fill('smoke_add(int,int)'::regprocedure, ARRAY[65]));
        RAISE EXCEPTION 'unbounded warmup';
    EXCEPTION WHEN program_limit_exceeded THEN NULL;
    END;
END
$test$;
BEGIN;
CREATE OR REPLACE FUNCTION "warm;up".warm_throw() RETURNS integer LANGUAGE plcsharp AS 'return 23;';
SELECT "warm;up".warm_throw();
ROLLBACK;
DO $test$
BEGIN
    BEGIN
        PERFORM "warm;up".warm_throw();
        RAISE EXCEPTION 'warmup reused a rolled-back definition';
    EXCEPTION WHEN external_routine_exception THEN NULL;
    END;
    RAISE NOTICE 'PASS session and SQL warmup, isolation and rollback';
END
$test$;
DROP FUNCTION "warm;up".warm_throw(), warm_invalid();
DROP SCHEMA "warm;up";
