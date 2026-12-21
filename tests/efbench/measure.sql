\set ON_ERROR_STOP on
BEGIN;
CREATE TEMP TABLE items ("Id" integer PRIMARY KEY, "Amount" integer);
INSERT INTO items SELECT i,i FROM generate_series(1,10) i;
CREATE FUNCTION bench_ef(compiled bool) RETURNS text STRICT LANGUAGE plcsharp
AS 'EfBench.dll:Bench.Run!Measure';
SELECT bench_ef(:compiled);
ROLLBACK;
