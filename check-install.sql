-- Run as an administrator in a fresh psql session after installing PL/C#.
-- No application functions are invoked and no database objects are created.
\set ON_ERROR_STOP on
DO $check$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_catalog.pg_extension WHERE extname = 'pldotnet') THEN
        RAISE EXCEPTION USING ERRCODE = '42704', MESSAGE = 'pldotnet is absent from this database',
            HINT = 'Install the matching binaries and run CREATE EXTENSION pldotnet here.';
    END IF;
    IF (SELECT extversion FROM pg_catalog.pg_extension WHERE extname = 'pldotnet') <> '0.12'
       OR pg_catalog.to_regprocedure('pldotnet.plcsharp_warmup(regprocedure[])') IS NULL
       OR pg_catalog.to_regprocedure('pldotnet.plcsharp_warmup_all(regnamespace)') IS NULL THEN
        RAISE EXCEPTION USING ERRCODE = '55000', MESSAGE = 'Expected pldotnet 0.12 and both warmup hooks',
            HINT = 'Check the installed extension scripts and the catalog upgrade in this database.';
    END IF;
    IF NOT EXISTS (SELECT FROM pg_catalog.pg_language
                   WHERE lanname = 'plcsharp' AND NOT lanpltrusted AND
                         lanplcallfoid = pg_catalog.to_regprocedure('pldotnet.plcsharp_call_handler()') AND
                         laninline = pg_catalog.to_regprocedure('pldotnet.plcsharp_inline_handler(pg_catalog.internal)') AND
                         lanvalidator = pg_catalog.to_regprocedure('pldotnet.plcsharp_validator(pg_catalog.oid)')) THEN
        RAISE EXCEPTION USING ERRCODE = '55000', MESSAGE = 'Expected untrusted plcsharp with its call handler, inline handler and validator',
            HINT = 'Check the installed pldotnet scripts and catalog version in this database.';
    END IF;
    IF pg_catalog.current_setting('server_encoding') <> 'UTF8' THEN
        RAISE EXCEPTION USING ERRCODE = '0A000', MESSAGE = 'PL/C# requires a UTF-8 database';
    END IF;
    PERFORM pldotnet.plcsharp_warmup();
END
$check$;

SELECT pg_catalog.current_database() AS database, pg_catalog.version() AS server,
       pg_catalog.current_setting('pldotnet.max_cached_functions') AS function_limit,
       pg_catalog.current_setting('pldotnet.max_spi_plans') AS plan_limit,
       pg_catalog.current_setting('pldotnet.assembly_cache') AS assembly_cache;

DO $csharp$
    using var rows = Spi.ExecuteReader("SELECT $1::int + 1", (NpgsqlDbType.Integer, 41));
    if (!rows.Read() || rows.GetInt32(0) != 42 || rows.Read())
        throw new Exception("Expected one SPI row containing 42");
    Elog.Notice($"PASS PL/C# 0.12, .NET {Environment.Version}, " +
        $"Npgsql {typeof(NpgsqlParameter).Assembly.GetName().Version}, " +
        $"EF Core {typeof(DbContext).Assembly.GetName().Version}, SPI 42");
$csharp$ LANGUAGE plcsharp;
