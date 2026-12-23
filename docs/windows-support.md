# Building and verifying PL/C# on Windows and Linux

This branch builds the C# language from Brick Abode's PL/.NET for PostgreSQL 19 x64. Install into a **disposable UTF-8 cluster** for evaluation. The [deployment policy](deployment.md) covers superuser-only authorship, execution grants, OS permissions, resource limits and upgrade precautions.

## Version selection

All six SDK projects inherit [Directory.Build.props](../Directory.Build.props) and [central NuGet versions](../Directory.Packages.props). Managed compilation is deterministic and CI normalizes source paths. Package ZIPs still include timestamps. Build with the x64 .NET 11 SDK in the feature band selected by [global.json](../global.json), plus the .NET 10 targeting pack and runtime. CI uses SDK 11.0.101 and 10.0.x. The build requests the SDK's latest stable C# language version, enables nullable analysis and uses Roslyn's latest stable language mode for generated functions.

| Target | Npgsql | Npgsql.EntityFrameworkCore.PostgreSQL | EF Core Relational | Roslyn |
| --- | --- | --- | --- | --- |
| `net10.0` | 10.0.4 | 10.0.4 | 10.0.16 | 5.13.0 |
| `net11.0` | 11.0.0 | 11.0.0 | 11.0.1 | 5.13.0 |

Each package contains both managed targets. A server needs **one** matching x64 runtime. Set `DOTNET_ROOT` in the PostgreSQL service environment for a nonstandard installation. Check `DOTNET_ROOT_X64` for conflicts. Without `PLDOTNET_RUNTIME` the native host probes 11 then 10, checking that the engine, runtime configuration and matching framework resolve before initializing one CLR. Each configuration uses `LatestPatch` within its major and minor version. Setting `PLDOTNET_RUNTIME=10` or `11` makes the selection mandatory. Invalid or unavailable selections fail. Restart the service after changing its environment.

For a quick check in an administrative session after creating the extension, run

```sql
DO $$ Elog.Notice(Environment.Version.ToString()); $$ LANGUAGE plcsharp;
```

The SPI and EF APIs are the same on each target. Build precompiled DLLs and generated EF models separately for each target. No .NET 11-only engine feature is required. See [performance measurements](measurements.md) for which configurations were actually measured.

## Windows x64

Use PowerShell 7, CMake 3.23 or later, Visual Studio x64 C++ tools, Python 3, curl and tar. For the complete build, ZIP install and verification run, choose one runtime per invocation.

```powershell
pwsh -File ./scripts/windows-ci.ps1 -Runtime 10
pwsh -File ./scripts/windows-ci.ps1 -Runtime 11
```

The script downloads [EDB PostgreSQL 19.0 build 1](https://get.enterprisedb.com/postgresql/postgresql-19.0-1-windows-x64-binaries.zip), verifies its pinned SHA-256 and extracts it in a fresh temporary directory. Supply `-WorkDir` to choose a new directory or `-Port` to change port 55432. Use an isolated machine. The temporary server uses trust authentication on loopback and stops on completion. The work directory remains for inspection.

To stage an installation for an already extracted PG19 distribution without starting the server, run from the repository root

```powershell
$pg = 'C:\pg19\pgsql'
$env:DOTNET_ROOT = Split-Path (Get-Command dotnet.exe).Source -Parent
cmake -S . -B build -A x64 "-DPGROOT=$pg" "-DDOTNET_ROOT=$env:DOTNET_ROOT"
cmake --build build --config Release --parallel
cmake --install build --config Release --prefix "$PWD\stage"
Compress-Archive -Path "$PWD\stage\*" -DestinationPath pldotnet-win-x64.zip
python scripts/check-package.py pldotnet-win-x64.zip windows
```

CMake uses the server headers and `lib/postgres.lib` with the SDK's `nethost.lib`. For IL-only managed files, configure with `-DREADY_TO_RUN=OFF`.

## Linux x64

The [Linux CI script](../scripts/linux-ci.sh) verifies the PG19.0 source checksum and builds a private, XML-enabled server. Use an unprivileged account with build tools, bison, flex, libxml2, ICU and zlib development packages, Python 3, curl, bzip2, zip and unzip. It uses a private Unix socket. The temporary directories and logs can be removed after inspection.

```sh
PLDOTNET_RUNTIME=10 ./scripts/linux-ci.sh
PLDOTNET_RUNTIME=11 ./scripts/linux-ci.sh
```

With the desired PG19 `pg_config` first on `PATH`, use a clean build tree and a fresh staging directory. The ZIP checker accepts the layout without optional LLVM bitcode. For a server built with LLVM, pass `with_llvm=no` to both steps when staging a ZIP for this checker.

```sh
export DOTNET_ROOT="$(dirname "$(realpath "$(command -v dotnet)")")"
make -j2 with_llvm=no
make pldotnet-install with_llvm=no DESTDIR="$PWD/stage"
```

Add `READY_TO_RUN=false` to the install command for IL only. PGXS links the SDK's static nethost. Package paths relative to the same PostgreSQL prefix as on the destination. The Linux CI archive assumes a single source-build prefix. Distribution packages can split `pg_config --pkglibdir`, `--sharedir` and documentation across different roots. Check those locations before staging. For a custom Linux layout, use the absolute path of the same `pg_config` that built the extension. This example packages a fresh staging tree relative to the common parent of its library, shared and documentation directories.

```sh
pg_config_path="$(command -v pg_config)"
prefix=$(python3 -c 'import os,sys; print(os.path.commonpath(sys.argv[1:]))' \
    "$("$pg_config_path" --pkglibdir)" "$("$pg_config_path" --sharedir)" "$("$pg_config_path" --docdir)")
package="$PWD/pldotnet-linux-x64.zip"
(cd "$PWD/stage$prefix" && zip -qr "$package" .)
python3 scripts/check-package.py "$package" linux --pg-config "$pg_config_path"
```

Use a new ZIP filename. Updating an existing archive can leave obsolete files. For a PGDG installation the common parent can be `/usr`. Match each destination to the server's own `pg_config` before installing.

## PostgreSQL 15–18 readiness

**PG19 x64 is the primary target and the only major in CI.** The four jobs use Windows and Linux with .NET 10 and 11. CI ZIPs are evaluation builds for PG19.

PG15–18 have experimental build support. Earlier local tests on Ubuntu 24.04 x64 with PGDG 15.20, 16.16, 17.12 and 18.7 used separate native modules and disposable UTF-8 clusters with JIT disabled. Both runtimes passed 569 SQL assertions and the additional warmup, plan, EF, cancellation and resource tests. A later local .NET 11 run also passed 436 xUnit tests and the cache checks on each major. These tests predate the final diagnostics changes.

At `cde6567`, local Linux PGXS builds with Clang and LLVM 23 staged the native module, five bitcode objects, their index, scripts and notices for all five majors. This was a build and staging check. The ZIP checker still rejects bitcode files. PG15–18 still need CI coverage of installation, runtime behavior and packages, including Windows import libraries. The [performance results](measurements.md) cover PG19 only.

The version guards account for PG15's shared GUC array and older ACL functions, PG15–16 row descriptor comparisons, the compatibility setting group rename and PG19's new GUC layout and callback type. PG15–16 may use value-per-call for more composite sets. SPI connection metadata and EF's SQL dialect use the server header major. Regenerate version-sensitive precompiled EF models for the target server. The offline default remains PG19.

For an experimental build, use a fresh checkout or clean build tree per major, select its `pg_config`, and stage both managed images beside the corresponding native module. Use the target's own compiler and visibility flags. For example, forcing PG19's hidden visibility onto PG15 hid the module magic block in a local probe. In a disposable test installation, set the connection environment and run `python3 scripts/verify.py "$(pg_config --pkglibdir)/pldotnet-managed" 11 --postgres-major 17` for a PG17 server using .NET 11. Keep each test installation separate because the driver writes a fixture DLL.

## Files and upgrade

| Component | Destination |
| --- | --- |
| Windows host | `bin/nethost.dll` alongside `postgres.exe` |
| Native module | `lib/pldotnet.dll` on Windows or `$(pg_config --pkglibdir)/pldotnet.so` on Linux |
| Engine, templates, config and dependencies | `pldotnet-managed/net10.0/` and `pldotnet-managed/net11.0/` beside the native module |
| Optional approved function DLLs | `assemblies/` below the matching target directory |
| Extension files | `extension/` in PostgreSQL's share directory, including 0.9, 0.10 and 0.11 base scripts and all three upgrades through 0.12 |
| License, attribution and `check-install.sql` | `share/doc/pldotnet` on Windows or the PGXS documentation directory under `pldotnet` on Linux |

Use the inner `pldotnet-win-x64.zip` or `pldotnet-linux-x64.zip` inside a CI artifact. Its root corresponds to the PostgreSQL installation prefix. The outer artifact includes logs and test reports. From the matching checkout, run `python scripts/check-package.py path/to/pldotnet-win-x64.zip windows` or `python3 scripts/check-package.py path/to/pldotnet-linux-x64.zip linux`. The checker verifies ZIP integrity, compares templates, installation checks, extension scripts and notices with the checkout, and checks the runtime targets and declared runtime dependencies. Verify provenance separately.

Stage files as an administrator. Stop the server before replacing the native module and managed directories. Preserve and review any approved function DLLs. Keep the ZIP's directory structure and protect it from writes by the server identity. Start the server and run `CREATE EXTENSION pldotnet;` in a new database. For an existing C#-only 0.9, 0.10 or 0.11 catalog, back up and rehearse `ALTER EXTENSION pldotnet UPDATE TO '0.12';` before deploying. The upgrade preserves the SQL handlers and adds [optional warmup functions](warmup.md). It cannot update binary files or migrate historical F# functions. Old DLL declarations containing paths need to be rewritten as described in the [deployment policy](deployment.md).

### Installation check

After installation, use a fresh administrator connection to the target database. The [installation check](../check-install.sql) ships beside `LICENSE` and `NOTICE` and can also run from this checkout.

```sh
psql -X -d appdb -f check-install.sql
```

The script uses PL/pgSQL to check the catalog version, both warmup hooks, UTF-8 encoding and the untrusted language's call handler, inline handler and validator. It starts the runtime through the empty warmup hook, reports the server and cache limits, and runs a bound SPI query. Expect a notice with the selected .NET, Npgsql and EF Core assembly versions and `SPI 42`. The check calls no application functions and leaves no database objects.

Run `psql -X -v VERBOSITY=verbose -d appdb -f check-install.sql` to include SQLSTATEs.

| SQLSTATE | Next step |
| --- | --- |
| `42704` | Confirm the database name and that you ran `CREATE EXTENSION pldotnet` there. |
| `55000` | Read the hint. For a catalog mismatch, check the extension version and scripts. For a hostfxr or binding failure, check the service account's .NET installation and verify that the native module and both managed directories came from the same build. |
| `22023` at runtime selection | Correct `PLDOTNET_RUNTIME` and restart the service. |
| `0A000` at the encoding check | Use a UTF-8 database. |

## Naming inline functions and parameters

Use C# identifiers for SQL function and argument names. PostgreSQL folds unquoted names to lowercase. Quote mixed-case names to preserve their spelling. Inside C#, prefix a keyword with `@`, as in `CREATE FUNCTION "double"("event" int) RETURNS int STRICT LANGUAGE plcsharp AS $$ return @event * 2; $$;`. This also works for `OUT` and `INOUT` parameters. Unnamed parameters use `arg1`, `arg2`, etc., by declaration position. SQL quoting alone cannot make whitespace or punctuation valid in C#. Keep names unique after C# escaping and default naming. For example, `x` and `"@x"` collide, as do an unnamed first argument and another named `arg1`. These definitions fail with `42P13`. For variable-length input, declare an ordinary array parameter and pass an array. PL/C# does not support `VARIADIC`.

## In-process SQL

For a single statement in the caller's session, bind positional values directly. Each pair supplies the PostgreSQL type and value for one placeholder in order. Bind data separately, including text containing SQL punctuation. Never interpolate user values into the SQL string.

```sql
CREATE FUNCTION add_numbers(a int, b int) RETURNS int AS $$
    return (int)Spi.ExecuteScalar("SELECT $1 + $2",
        (NpgsqlDbType.Integer, a), (NpgsqlDbType.Integer, b))!;
$$ LANGUAGE plcsharp STRICT;
SELECT add_numbers(40, 2);
```

Use `using var rows = Spi.ExecuteReader("SELECT $1 AS label", (NpgsqlDbType.Text, label));` for a buffered reader. Supply `null` or `DBNull.Value` for a typed SQL NULL. A scalar returns `null` for no rows or no columns and `DBNull.Value` for a SQL NULL. Only the first returned row is copied for a positional scalar. The complete statement runs, including all writes in a multi-row `RETURNING` query. These overloads accept one statement with an optional trailing semicolon. Use a command for SQL containing `@` or an embedded semicolon, even inside quotes. Parameter values can contain either character. The statement still has the usual row cap and rollback behavior.

For named parameters or multiple statements, pass a disconnected Npgsql command to the adapter.

```sql
CREATE FUNCTION plus_one(n int) RETURNS int AS $$
    using var cmd = new Npgsql.NpgsqlCommand("SELECT $1 + 1");
    cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, n);
    return (int)Spi.ExecuteScalar(cmd)!;
$$ LANGUAGE plcsharp STRICT;
SELECT plus_one(41);
```

`Spi.ExecuteReader(cmd)` also accepts a disconnected command. Generated C# aliases `NpgsqlMultiHostDataSource`, `NpgsqlConnection`, `NpgsqlCommand` and `NpgsqlDataReader` to the synchronous adapters. Use explicit parameter types for nulls and ambiguous values. A failed statement rolls back an internal subtransaction and exposes a `PostgresException`. Fully qualified client Npgsql calls retain normal network behavior. Use single statements and positional parameters where possible to benefit from [bounded SPI plan reuse](deployment.md#spi-plan-reuse). Compatibility handling for named parameters and multi-statement strings implements a subset of PostgreSQL syntax. See [EF Core over SPI](efcore-spi.md) for LINQ, saves and limits.

## Returning a scalar query

If the last step is a scalar SQL query, put `// plcsharp-query` on the first nonblank line. C# chooses a single positional SQL statement. PostgreSQL binds the **original SQL arguments** as `$1`, `$2`, etc., including their types and NULL flags. Assigning to a C# parameter does not change the bound value. Choose from trusted SQL strings. Never return SQL from a caller or concatenate input into the statement.

```sql
CREATE FUNCTION count_at_least(minimum integer) RETURNS integer STRICT
LANGUAGE plcsharp AS $$
    // plcsharp-query
    return "SELECT count(*)::int FROM pg_catalog.pg_class WHERE relpages >= $1";
$$;
SELECT count_at_least(1);
```

Return exactly one column matching the SQL result type. For example, cast `count(*)` to `int` or declare `RETURNS bigint`. A mismatch raises `42804`. No rows or a NULL first value returns SQL NULL. Later rows still execute, including errors, `RETURNING` writes and the [row limit](deployment.md#resource-limits-and-errors). The same syntax restrictions as positional `Spi.ExecuteScalar` apply. This marker is for inline scalar functions without OUT arguments.

The query runs **after C# returns**. Errors propagate directly to the SQL caller. Use `Spi.ExecuteScalar` instead when C# must catch the error, bind computed values or process the result. The returned query uses ordinary SPI execution for a default VOLATILE function. STABLE and IMMUTABLE functions use SPI read-only mode and the caller's snapshot. Choose volatility according to the function's actual behavior. See [query tests](../tests/queries.sql) and [timings](measurements.md#returning-a-scalar-query).

## Returning rows

For a one-column table, yield the scalar itself. For multiple columns, yield a tuple in declaration order. Nullable elements represent SQL NULLs.

```sql
CREATE FUNCTION odd_numbers(n int) RETURNS TABLE(v int) STRICT LANGUAGE plcsharp AS $$
    for (int i = 1; i <= n; i += 2) yield return i;
$$;
SELECT * FROM odd_numbers(5);
```

Use `RETURNS SETOF record` for a caller-supplied column list. Each row is an `object?[]` with the matching number and types of fields. A string maps to `text`. Supply an explicit `NpgsqlParameter` for `varchar` or other ambiguous types. See [the row examples](../tests/batches.sql) and [the batch measurements](measurements.md#table-functions).

## What CI checks

The [PG19 workflow](https://github.com/ShutenOishi/pldotnet-dev/actions/workflows/windows.yml?query=branch%3Amodernize-efcore) installs each ZIP in a clean prefix and runs [verify.py](../scripts/verify.py). It checks the 0.9 → 0.10 → 0.11 → 0.12 upgrade and fresh installation, login and SQL warmup, plan invalidation, runtime and driver versions, functions, sets, triggers, SPI, EF, cancellation, privileges and 10,000 calls in one backend. It requires at least 569 SQL assertions with no false or null results. The additional `--xunit` step runs the client suite against another disposable database. Only the external test client uses a database connection string. The SQL driver sets the session time zone to UTC for the timestamp assertions. Each job also checks [concurrent cache writes and tampering](../scripts/test-cache.py), runs the [benchmark suite](measurements.md) and uploads the ZIP, logs, raw JSON, Markdown summary and resource samples. Repeated local runs reuse `logs/`, so save artifacts of interest before the next run.

The archived wiki, original installation instructions, historical driver results, Debian packaging and Docker recipes describe earlier releases. This workflow targets only the PG19 x64 builds above. Do not reuse the module across PostgreSQL majors.
