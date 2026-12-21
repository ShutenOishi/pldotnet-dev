-- Compare Release builds in fresh backends on the same host and runtime.
\set ON_ERROR_STOP on
CREATE OR REPLACE FUNCTION bench_alloc() RETURNS bigint LANGUAGE plcsharp AS $$
    return GC.GetAllocatedBytesForCurrentThread();
$$;
CREATE OR REPLACE FUNCTION bench_scalar(i int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    return i + 1;
$$;
CREATE OR REPLACE FUNCTION bench_text(t text) RETURNS text STRICT LANGUAGE plcsharp AS $$
    return t;
$$;
SELECT sum(bench_scalar(i)), sum(length(bench_text(repeat('x', 256))))
FROM generate_series(1, 5000) i;
SELECT bench_alloc() AS start_bytes \gset
SELECT sum(bench_scalar(i)) FROM generate_series(1, 20000) i;
SELECT (bench_alloc() - :start_bytes) / 20000.0 AS scalar_bytes_per_call;
SELECT bench_alloc() AS start_bytes \gset
SELECT sum(length(bench_text(repeat('x', 256)))) FROM generate_series(1, 20000) i;
SELECT (bench_alloc() - :start_bytes) / 20000.0 AS text_bytes_per_call;
