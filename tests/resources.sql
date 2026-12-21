-- Keep the entire workload in one backend. Raw samples are retained in CI.
CREATE FUNCTION backend_sample() RETURNS text LANGUAGE plcsharp AS $$
    using var p = Process.GetCurrentProcess();
    return $"pid={p.Id} rss={p.WorkingSet64} handles={p.HandleCount} " +
           $"heap={GC.GetTotalMemory(false)} allocated={GC.GetTotalAllocatedBytes()}";
$$;
CREATE FUNCTION resource_probe(i int) RETURNS int LANGUAGE plcsharp STRICT AS $$
    using var cmd = new Npgsql.NpgsqlCommand("SELECT $1::int");
    cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, i);
    return (int)Spi.ExecuteScalar(cmd)!;
$$;
SELECT resource_probe(0), backend_sample();
DO $$
BEGIN
    FOR i IN 1..10 LOOP
        IF (SELECT sum(resource_probe(j)) FROM generate_series(1,1000) AS j) IS DISTINCT FROM 500500 THEN
            RAISE EXCEPTION 'incorrect SPI result';
        END IF;
        RAISE NOTICE '% calls %', i * 1000, backend_sample();
    END LOOP;
END
$$;
