CREATE OR REPLACE FUNCTION bench_alloc() RETURNS bigint LANGUAGE plcsharp AS $$
    return GC.GetAllocatedBytesForCurrentThread();
$$;
CREATE OR REPLACE FUNCTION bench_scalar(i int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    return i + 1;
$$;
CREATE OR REPLACE FUNCTION bench_text(t text) RETURNS text STRICT LANGUAGE plcsharp AS $$
    return t;
$$;
