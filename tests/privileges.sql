\set ON_ERROR_STOP on
-- Run only in the disposable test cluster. Roll back the role and all grants.
BEGIN;
CREATE ROLE pl_test_reader NOLOGIN NOSUPERUSER;
CREATE SCHEMA pl_test;
CREATE FUNCTION pl_test.increment(n integer) RETURNS integer
    LANGUAGE plcsharp STRICT SECURITY INVOKER
    SET search_path = pg_catalog, pg_temp
    AS $$ return checked(n + 1); $$;
REVOKE ALL ON FUNCTION pl_test.increment(integer) FROM PUBLIC;
-- Allow schema writes so the language check is decisive.
GRANT USAGE, CREATE ON SCHEMA pl_test TO pl_test_reader;
DO $test$
BEGIN
    IF has_function_privilege('pl_test_reader', 'pldotnet.plcsharp_warmup(regprocedure[])', 'EXECUTE') THEN
        RAISE EXCEPTION 'warmup unexpectedly granted to PUBLIC';
    END IF;
END
$test$;
GRANT USAGE ON SCHEMA pldotnet TO pl_test_reader;
GRANT EXECUTE ON FUNCTION pldotnet.plcsharp_warmup(regprocedure[]) TO pl_test_reader;
SET LOCAL ROLE pl_test_reader;
DO $test$
BEGIN
    IF pldotnet.plcsharp_warmup(ARRAY['pl_test.increment(integer)'::regprocedure]) <> 0 THEN
        RAISE EXCEPTION 'warmup bypassed target execution permissions';
    END IF;
    BEGIN
        EXECUTE 'CREATE FUNCTION pl_test.denied() RETURNS int LANGUAGE plcsharp AS ''return 1;''';
        RAISE EXCEPTION 'non-superuser became an author';
    EXCEPTION WHEN insufficient_privilege THEN NULL;
    END;
    BEGIN
        PERFORM pl_test.increment(41);
        RAISE EXCEPTION 'unexpected EXECUTE privilege';
    EXCEPTION WHEN insufficient_privilege THEN NULL;
    END;
END
$test$;
RESET ROLE;
GRANT EXECUTE ON FUNCTION pl_test.increment(integer) TO pl_test_reader;
SET LOCAL ROLE pl_test_reader;
DO $test$
BEGIN
    IF pldotnet.plcsharp_warmup(ARRAY['pl_test.increment(integer)'::regprocedure]) <> 1 THEN
        RAISE EXCEPTION 'authorized pool warmup failed';
    END IF;
    IF pl_test.increment(41) IS DISTINCT FROM 42 THEN
        RAISE EXCEPTION 'granted call failed';
    END IF;
    RAISE NOTICE 'PASS restricted authorship and explicit execution grant';
END
$test$;
RESET ROLE;

ALTER FUNCTION pl_test.increment(integer) OWNER TO pl_test_reader;
DO $test$
BEGIN
    IF pldotnet.plcsharp_warmup(ARRAY['pl_test.increment(integer)'::regprocedure]) <> 0 THEN
        RAISE EXCEPTION 'warmup accepted a non-superuser owner';
    END IF;
END
$test$;

-- A path to an otherwise valid, installed entry point must be rejected.
DO $test$
BEGIN
    CREATE FUNCTION pl_test.denied_path(a boolean, b boolean) RETURNS boolean
        AS './CSharpTest.dll:TestDLLFunctions.TestClass!booleanand' LANGUAGE plcsharp;
    RAISE EXCEPTION 'DLL path should have been rejected';
EXCEPTION WHEN invalid_function_definition THEN
    RAISE NOTICE 'PASS rejected DLL path with SQLSTATE 42P13';
END
$test$;
ROLLBACK;
