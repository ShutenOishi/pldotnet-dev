-- Run in a fresh backend with psql. Compare the same server and runtime
-- with default runtime settings, DOTNET_TieredPGO=0 or DOTNET_TieredCompilation=0.
\set ON_ERROR_STOP on
CREATE OR REPLACE FUNCTION bench_sum(i int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    return i + 1;
$$;
SELECT sum(bench_sum(i)) FROM generate_series(1, 100000) AS i;
SELECT pg_sleep(0.5);
\timing on
SELECT sum(bench_sum(i)) FROM generate_series(1, 500000) AS i;
\timing off
