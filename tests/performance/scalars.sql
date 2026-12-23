CREATE OR REPLACE FUNCTION bench_alloc() RETURNS bigint LANGUAGE plcsharp AS $$
    return GC.GetAllocatedBytesForCurrentThread();
$$;
CREATE OR REPLACE FUNCTION bench_scalar(i int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    return i + 1;
$$;
CREATE OR REPLACE FUNCTION bench_text(t text) RETURNS text STRICT LANGUAGE plcsharp AS $$
    return t;
$$;
CREATE OR REPLACE FUNCTION bench_text_utf8(t text) RETURNS text STRICT LANGUAGE plcsharp AS $$
    // plcsharp-utf8
    return t;
$$;
CREATE OR REPLACE FUNCTION bench_positional_count(m int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    return (int)Spi.ExecuteScalar("SELECT count(*)::int FROM pg_temp.items WHERE \"Amount\" >= $1",
        (NpgsqlDbType.Integer, m))!;
$$;
CREATE OR REPLACE FUNCTION bench_positional_reader(m int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    using var reader = Spi.ExecuteReader("SELECT \"Amount\" FROM pg_temp.items WHERE \"Amount\" >= $1",
        (NpgsqlDbType.Integer, m));
    int total = 0;
    while (reader.Read()) total += reader.GetInt32(0);
    return total;
$$;
CREATE OR REPLACE FUNCTION bench_query_count(m int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    // plcsharp-query
    return "SELECT count(*)::int FROM pg_temp.items WHERE \"Amount\" >= $1";
$$;
