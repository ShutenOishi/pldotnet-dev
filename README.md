![PL/.NET logo](./PL-NET_LOGO.png)

# PL/C# based on PL/.NET

PL/C# is the working name for this C#-only derivative of **PL/.NET by Brick Abode**. This development branch targets PostgreSQL 19 on Windows x64 and Linux x64. A single installation includes separate engines for .NET 10 and .NET 11. The extension is still named `pldotnet` and the SQL language is `plcsharp`.

**Only allow trusted administrators to author functions.** PL/C# runs arbitrary code with the PostgreSQL service account's OS privileges. Review [permissions, grants and resource limits](docs/deployment.md) before installation.

## First query

Follow the [build and verification guide](docs/windows-support.md) to install into a disposable UTF-8 database. As a superuser, try a scalar function.

```sql
CREATE EXTENSION pldotnet;

CREATE FUNCTION plus_one(i integer) RETURNS integer
    LANGUAGE plcsharp STRICT
    AS $$ return checked(i + 1); $$;

SELECT plus_one(41);
```

The expected result is `42`. To check the installed catalog, runtime versions and SPI from a fresh connection, run [check-install.sql](check-install.sql) with psql as an administrator. See [the SQL tests](tests/csharp) for nullable inputs, records, sets, array and range handling, anonymous blocks, procedures and triggers. The [type mappings](dotnet_src/TypeHandlers/Handler.cs) and [SPI examples](tests/csharp/testspi.sql) show which types and operations are implemented.

For byte-oriented text functions, [opt into UTF-8 spans](docs/deployment.md#utf-8-text-spans) to avoid decoding the input into a managed string.

## Faster first calls

For a pool, run `SELECT pldotnet.plcsharp_warmup(ARRAY['public.plus_one(integer)'::regprocedure]);` on each new physical connection. [Session preload and authenticated assembly caching](docs/warmup.md) are optional. With the [0.12 catalog update](docs/windows-support.md#files-and-upgrade), `SELECT pldotnet.plcsharp_warmup_all();` prepares all eligible PL/C# functions in the database. Pass a schema name to narrow the selection.

## Query the current session

Use [EF Core over SPI](docs/efcore-spi.md) to run LINQ and `SaveChanges` against the caller's transaction without a connection string. For a mapped context named `Store` the function body can be as small as

```csharp
using var db = new Store(SpiDb.Options<Store>());
return db.Set<Item>().Where(i => i.Amount >= minimum).Sum(i => i.Amount);
```

Start with the [complete temporary-table example](docs/efcore-spi.md#try-it-in-one-psql-session) or the [executable CRUD test](tests/efcore.sql). For direct SQL, use [positional values or a disconnected Npgsql command](docs/windows-support.md#in-process-sql). For a final scalar statement that can use the original function arguments, [return a bound query](docs/windows-support.md#returning-a-scalar-query). Its SQL errors propagate directly to the caller. All three paths run on the PostgreSQL backend thread.

## Project status

- [PG19 CI matrix](https://github.com/ShutenOishi/pldotnet-dev/actions/workflows/windows.yml?query=branch%3Amodernize-efcore) covers both operating systems and runtime majors.
- [Measurements](docs/measurements.md) compare PL/C#, PL/pgSQL and SQL on Windows and Linux, including separate allocation, cold startup and EF results.
- [Roadmap](docs/plcsharp-roadmap.md) records naming options, upgrade boundaries and remaining release work.

The original installation guides, wiki, packaging recipes and earlier benchmarks are historical. See the [PostgreSQL License](LICENSE), [NOTICE](NOTICE) and original file-level credits.
