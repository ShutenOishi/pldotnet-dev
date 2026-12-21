# PL/.NET on Windows x64

This branch verifies C# on a fresh PostgreSQL 19 installation. The
[Windows PG19 workflow](https://github.com/ShutenOishi/pldotnet-dev/actions/workflows/windows.yml?query=branch%3Awindows-support)
is the source of Windows results. Check the commit, job outcome and the
`windows-pg19-logs` artifact. A Linux build alone cannot establish Windows support.

## Stack

| Component | Version used by CI |
| --- | --- |
| [EDB Windows x64 binaries](https://www.enterprisedb.com/download-postgresql-binaries) | PostgreSQL 19.0, build 1, [archive checksum](https://get.enterprisedb.com/postgresql/postgresql-19.0-1-windows-x64-binaries.zip.sha256) |
| [Microsoft .NET](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) | SDK 11.0.101, runtime 11.0.1, target `net11.0` |
| [Npgsql](https://www.nuget.org/packages/Npgsql/11.0.0) | 11.0.0 |
| [Roslyn](https://www.nuget.org/packages/Microsoft.CodeAnalysis.CSharp/5.13.0) | Microsoft.CodeAnalysis.CSharp and Common 5.13.0 |
| Native build | CMake, x64 MSVC, C17, Release on `windows-latest` |

The SDK selection in `global.json` allows patches in the 11.0.1xx feature
band. The job records the SDK, actual runtime, server and resolved packages.

## Reproduce on Windows

Use a disposable Windows x64 environment with PowerShell 7, Visual Studio
C++ tools, CMake, the .NET 11 x64 SDK, curl and tar. From the repository root run

```powershell
pwsh -File ./scripts/windows-ci.ps1
```

The script downloads the [EDB ZIP](https://get.enterprisedb.com/postgresql/postgresql-19.0-1-windows-x64-binaries.zip),
checks its pinned SHA-256 and extracts it into a new temporary directory.
Pass `-WorkDir C:\temp\pg19-test` to choose a **new** directory or
`-Port 55433` to change the port. The script leaves the directory for inspection.
It uses trust authentication on loopback for an isolated, short-lived
UTF-8 cluster. Do not use this authentication setup on a shared host.

To build and install into an already extracted, stopped test installation
without creating a database, use

```powershell
$pg = 'C:\pg19\pgsql'
$env:DOTNET_ROOT = Split-Path (Get-Command dotnet.exe).Source -Parent
cmake -S . -B build -A x64 "-DPGROOT=$pg" "-DDOTNET_ROOT=$env:DOTNET_ROOT"
cmake --build build --config Release --parallel
cmake --install build --config Release --prefix $pg
```

CMake links the server headers and `lib/postgres.lib` from the ZIP with
the SDK host pack's `nethost.lib`. It publishes the managed project and
installs these files relative to the extracted `pgsql` directory.

| Location | Contents |
| --- | --- |
| `bin` | `nethost.dll` beside `postgres.exe` |
| `lib` | Native `pldotnet.dll` |
| `lib/pldotnet-managed` | `PlDotNET.dll`, runtimeconfig, deps, templates, handlers, Npgsql, Roslyn and dependencies |
| `share/extension` | `pldotnet.control` and `pldotnet--0.9.sql` |

The PostgreSQL process needs access to the x64 runtime. Set `DOTNET_ROOT`
for that process if it is outside the default location. The verification
script runs `initdb`, starts the server with `pg_ctl`, runs
[tests/smoke.sql](../tests/smoke.sql) with `ON_ERROR_STOP` and stops the
server in a finally block. The SQL creates the extension, checks a nullable
scalar, a 64-bit timestamp, a 13-bit string, a set-returning iterator,
SPI writes from an inline C# block, reads from the same temporary table,
error recovery and a BEFORE INSERT trigger that rewrites integer and UTF-8
text fields. A wrong value raises an exception. Logs go to `logs/` on
success and failure. CI runs the build and test phases separately and
waits directly for the startup process. On Windows a server can keep an
inherited PowerShell output pipe open after `pg_ctl` exits.

## Changes from the 2024 source

- C# is the only language registered. The F# handlers, compiler, code
  generation paths, templates, option conversions and tests were removed
  together. The original files and notices remain in history at `7edb597`.
  Restoring F# would also require adapting its compiler and generated code
  to the current runtime and SPI API. The upstream installation guide,
  packaging recipes, wiki and historical test results describe the older system.
- PostgreSQL dynahash replaces GLib. Each backend checks the pg_proc tuple
  version before reusing compiled code. PG19 uses `uint8` for bitmaps.
  SRFs use public memory-context callbacks. Returned datums and trigger
  tuples stay alive across `SPI_finish`. Time and money interfaces use
  fixed-width integers because Windows `long` is 32 bits. Bit strings
  copy the number of bytes in the packed value.
- The extension exports the handlers and native conversions. It locates
  hostfxr via nethost and uses wide Windows loader APIs or Unix dlopen.
  Managed files are relative to PostgreSQL's `pkglib_path`. The P/Invoke
  resolver explicitly opens the native module in the parent directory.
  Roslyn compiles in memory. No source tree, Unix shell commands, writable
  template directories or temporary C# projects are needed by the backend.
- The published Npgsql package replaces the driver fork and its embedded
  NUnit tests. Explicit mappings connect public `NpgsqlDbType` values to
  PostgreSQL OIDs, including arrays and ranges. Specify the type explicitly
  for NULL and ambiguous CLR values. The historical generator and results
  in `tests/npgsql` depend on the old fork. Use
  [the C# SPI tests](../tests/csharp/testspi.sql) for this implementation.

## In-process SQL

Use a disconnected Npgsql command and pass it to the SPI adapter. For example,

```sql
CREATE FUNCTION plus_one(n int) RETURNS int AS $$
    using var cmd = new Npgsql.NpgsqlCommand("SELECT $1 + 1");
    cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, n);
    return (int)Spi.ExecuteScalar(cmd);
$$ LANGUAGE plcsharp STRICT;
SELECT plus_one(41);
```

`Spi.ExecuteReader(cmd)` also accepts a disconnected command. In generated
source, the unqualified names `NpgsqlMultiHostDataSource`, `NpgsqlConnection`,
`NpgsqlCommand` and `NpgsqlDataReader` alias synchronous PL/.NET adapters for
existing server-side examples. These use public Npgsql parameters and
PostgreSQL's `SPI_execute_with_args` in the caller's backend. A statement
error rolls back an internal subtransaction and surfaces its SQLSTATE as
a `PostgresException`. Fully qualified client calls still use stock Npgsql.

## Limits and follow-up

- `plcsharp` executes arbitrary managed code with the server account's
  privileges. Use trusted authors and isolated databases. Use a UTF-8
  database and call SPI only on the backend thread during the handler.
- Readers buffer results. Prefer single statements with positional
  parameters. Compatibility handling for named parameters and multi-statement
  strings is a subset of SQL syntax. There is no general driver interception,
  asynchronous SPI, pooling or full client error mapping. Transaction
  control depends on PostgreSQL allowing a non-atomic CALL.
- This is a fresh-install verification of extension version 0.9. Plan a
  versioned migration for existing installations before distribution.
  The wider C# SQL suite passed 569 checks locally on Linux with PostgreSQL
  19.0 (XML enabled), SDK 11.0.100 and runtime 11.0.0. The DLL fixture
  path in `testdll.sql` was adjusted to a server-readable copy for that
  run. Run the wider suite on Windows, check packaging and exercise
  long-running backends before proposing upstream integration.
- Linux uses PGXS. With `pg_config` and the SDK on PATH, run `make` and
  `make pldotnet-install`, setting `DOTNET_ROOT` if needed. The Linux
  target links the SDK's static nethost library and publishes the same
  managed layout. Legacy container and Debian automation are outside this test.
- PG15–18 support is unverified. Build separately against each major's
  headers and import library, retain the existing PG16 range API guard,
  and run a matrix with version-specific archive checksums and smoke
  version assertions. Never reuse the PG19 DLL on another server major.
