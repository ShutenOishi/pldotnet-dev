-- Fresh backend, normal cache size. Exercise two batches and a bad body
-- between good targets without running any user function.
BEGIN;
SET LOCAL check_function_bodies = off;
CREATE SCHEMA warm_group;
CREATE SCHEMA warm_private;
CREATE ROLE warm_reader NOLOGIN NOSUPERUSER;
DO $test$
BEGIN
    FOR i IN 1..65 LOOP
        EXECUTE format('CREATE FUNCTION warm_group.f%s() RETURNS integer LANGUAGE plcsharp
                        AS %L', i, 'throw new Exception("never execute during warmup");');
    END LOOP;
END
$test$;
CREATE FUNCTION warm_group.bad() RETURNS integer LANGUAGE plcsharp AS 'invalid C#';
CREATE FUNCTION warm_group.f1(a int) RETURNS integer LANGUAGE plcsharp AS 'return a;';
CREATE FUNCTION warm_group.denied() RETURNS integer LANGUAGE plcsharp AS 'return 42;';
CREATE FUNCTION warm_private.hidden() RETURNS integer LANGUAGE plcsharp AS 'return 42;';
CREATE FUNCTION warm_group.other_language() RETURNS integer LANGUAGE sql AS 'SELECT 42';
REVOKE ALL ON FUNCTION warm_group.denied() FROM PUBLIC;
GRANT USAGE ON SCHEMA pldotnet, warm_group TO warm_reader;
DO $test$
BEGIN
    IF has_function_privilege('warm_reader', 'pldotnet.plcsharp_warmup_all(regnamespace)', 'EXECUTE') THEN
        RAISE EXCEPTION 'database warmup unexpectedly granted to PUBLIC';
    END IF;
END
$test$;
GRANT EXECUTE ON FUNCTION pldotnet.plcsharp_warmup_all(regnamespace),
    pldotnet.plcsharp_warmup(regprocedure[]) TO warm_reader;
SET LOCAL ROLE warm_reader;
DO $test$
DECLARE before_count integer;
BEGIN
    IF pldotnet.plcsharp_warmup_all('warm_group') IS DISTINCT FROM 66 OR
       pldotnet.plcsharp_warmup_all('warm_private') IS DISTINCT FROM 0 THEN
        RAISE EXCEPTION 'warmup batches, error isolation or schema filter failed';
    END IF;
    before_count := pldotnet.plcsharp_warmup_all();
    IF before_count < 66 THEN RAISE EXCEPTION 'database-wide warmup missed eligible functions'; END IF;
    PERFORM set_config('warm_test.before_count', before_count::text, true);
END
$test$;
RESET ROLE;
GRANT USAGE ON SCHEMA warm_private TO warm_reader;
GRANT EXECUTE ON FUNCTION warm_group.denied() TO warm_reader;
SET LOCAL ROLE warm_reader;
DO $test$
BEGIN
    IF pldotnet.plcsharp_warmup_all() IS DISTINCT FROM current_setting('warm_test.before_count')::int + 2 THEN
        RAISE EXCEPTION 'database warmup ignored grants';
    END IF;
    RAISE NOTICE 'PASS database and schema warmup, permissions, overloads and multiple batches';
END
$test$;
ROLLBACK;
