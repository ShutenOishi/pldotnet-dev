# Starting PL/C# in a connection pool

By default each PostgreSQL backend starts its own CLR when the native extension loads and compiles each function on demand. No disk cache, login hook or server restart is required for normal use. The validator can also compile a function at creation in the current backend. A different backend still has its own CLR, delegates, EF services and JIT code.

For an existing installation, deploy matching native and managed binaries with the server stopped, then run `ALTER EXTENSION pldotnet UPDATE TO '0.12';` in each database. Fresh installations still use `CREATE EXTENSION pldotnet;`. See [deployment and privileges](deployment.md) and the [timings and measurement boundaries](measurements.md).

## A pool hook

For a pool of long-lived connections, start by running this once on **each new physical connection**. Replace the example with an existing, schema-qualified function. Use input argument types to disambiguate overloads.

```sql
SELECT pldotnet.plcsharp_warmup(ARRAY['public.plus_one(integer)'::regprocedure]);
```

The result is the number of successfully prepared entries, including cache hits. No arguments, NULL or an empty array starts the runtime only and returns zero. The call prepares the managed handler for JIT and compiles the SQL body or loads the approved DLL and compiles its wrapper. It never calls the target function. First-use work can remain in the method, framework or iterator.

* The SQL function is security invoker with public execution revoked. Grant schema usage and execution explicitly to a pool role if needed. Each target must be a superuser-owned PL/C# routine that the current user may execute in a schema they can use.
* Pass up to 64 array elements. NULL elements count toward the limit and are skipped. A failed entry emits a warning and processing continues in a new subtransaction. Too many entries or failure to start the runtime raises a SQL error. Cancellation propagates. Invalid casts fail before the function runs. For optional names use `to_regprocedure('app.name(integer)')`.
* Prefer an allowlist that leaves room in `pldotnet.max_cached_functions`. For a pool role, grant `USAGE` on schema `pldotnet` and `EXECUTE` on `pldotnet.plcsharp_warmup(regprocedure[])`.

### Diagnose a partial warmup

To get a result per signature when some routines are optional, run this once in the pool connection. Substitute the schema, names and input types. `to_regprocedure` returns NULL for a missing routine. A malformed signature or nonexistent argument type can still fail during lookup.

```sql
WITH wanted(signature) AS (
    VALUES ('public.plus_one(integer)'), ('app.total(integer,text)')
), targets AS (
    SELECT signature, to_regprocedure(signature) AS target FROM wanted
)
SELECT signature,
       CASE WHEN target IS NULL THEN 'missing'
            WHEN pldotnet.plcsharp_warmup(ARRAY[target]) = 1 THEN 'ready'
            ELSE 'skipped' END AS status
FROM targets;
```

Use `\set VERBOSITY verbose` in psql to include SQLSTATEs. SQL and bulk warmup warnings preserve the OID, SQLSTATE, detail and hint when available. For language, compilation and cache errors they also identify the overload, for example `(app.total(integer,pg_catalog.text))`. Missing and denied targets appear only by OID.

| SQLSTATE | What to check |
| --- | --- |
| `42883` | The OID no longer identifies a routine. Resolve the signature again. |
| `42501` | Check schema `USAGE`, routine `EXECUTE` and superuser ownership. |
| `42809` | The selected overload uses another language. Check the schema and input types. |
| `42P13` | Check the definition and any compiler diagnostics in `DETAIL`. |
| `54000` | A warning means the backend cache is full. Reduce the list and reconnect. An error for more than 64 entries occurs before any preparation. Split the array into smaller groups. |

## Warm a schema or database

Version 0.12 adds an explicit bulk hook. Choose one call per backend.

```sql
-- All eligible functions in the app schema
SELECT pldotnet.plcsharp_warmup_all('app');

-- All eligible functions in this database
SELECT pldotnet.plcsharp_warmup_all();
```

The hook scans PL/C# functions in OID order, including overloads. It excludes procedures, non-superuser owners, inaccessible schemas and functions the caller cannot execute. A NULL schema selects the whole database. A nonexistent schema name fails during conversion to `regnamespace`. No target function is invoked. As with an explicit list, preparing a wrapper may load a DLL. Use only reviewed code.

The return value counts successful preparations, including cache hits. Empty selections return zero. The hook sends groups of at most 64 entries through the existing warmup API. A bad definition or full backend cache generates a warning per skipped target. Check the warnings and cache limit when the count is smaller than expected. A compilation warning includes the diagnostic in its PostgreSQL `DETAIL` field. In psql use `\set VERBOSITY default` to see details. Login preload still uses an explicit list.

Both hooks run as the caller and have public execution revoked. To allow a pool role to use bulk warmup, grant access to both.

```sql
GRANT USAGE ON SCHEMA pldotnet TO app_reader;
GRANT EXECUTE ON FUNCTION pldotnet.plcsharp_warmup(regprocedure[]),
    pldotnet.plcsharp_warmup_all(regnamespace) TO app_reader;
```

Compilation spends CPU and memory even when the client never runs the function. A transaction pool needs a hook on the server connection. A statement on a random client connection warms only its assigned backend.

## Automatic login

As an administrator, scope session preload to a role and database. Preserve other existing preload entries. Reconnect after changing these settings.

```sql
ALTER ROLE app_reader IN DATABASE appdb SET session_preload_libraries = 'pldotnet';
ALTER ROLE app_reader IN DATABASE appdb SET pldotnet.warmup =
    'public.plus_one(integer);app.total(integer,text)';
```

Loading the library at session startup requests the CLR even if `pldotnet.warmup` is empty (the default). This superuser setting accepts up to 64 nonempty signatures separated by semicolons. Empty entries and surrounding whitespace are ignored. Use qualified names. Double quotes protect semicolons in SQL identifiers, as in `'"warm;up".total(integer);app.count_items()'`. The usual C# naming rules still apply to the routine name.

Startup handles each target separately. Warnings name the failing signature or runtime and carry the original SQLSTATE. Excess entries generate a warning and are skipped. A missing native library or dependency can still prevent login under PostgreSQL's preload rules. A fatal CLR or native crash cannot be isolated by a SQL subtransaction. Keep a separate administrative login.

Preloading moves latency to connection setup. The [PG19 measurements](measurements.md#startup-and-ef-core) record setup and the next statement separately. To undo the example, reset the two role settings and reconnect. If the role had its own preload list before the change, restore that list in place of the second reset.

```sql
ALTER ROLE app_reader IN DATABASE appdb RESET pldotnet.warmup;
ALTER ROLE app_reader IN DATABASE appdb RESET session_preload_libraries;
```

A plain `LOAD 'pldotnet'` starts the CLR in a normal session. Use the SQL API to prepare functions after login. Changing `pldotnet.warmup` mid-session does not rerun the hook.

* `shared_preload_libraries` registers native settings only. Use session preload **instead of combining both** for automatic compilation. PostgreSQL can skip initializing an already loaded module a second time. The SQL hook works with shared preload.
* `local_preload_libraries` is restricted to `$libdir/plugins`. The packages deliberately install no plugin there. A protected Linux symlink to the same installed module was tested. Exposing it lets ordinary users request a CLR on login. Avoid duplicate module copies and prefer the administrator-controlled session setting. See [PostgreSQL library preloading](https://www.postgresql.org/docs/19/runtime-config-client.html#RUNTIME-CONFIG-CLIENT-PRELOAD).

## Reuse compiled assemblies across backends

This option is independent of SQL and login warmup. A fresh process can load authenticated IL without repeating Roslyn compilation. It still starts CoreCLR. Enable it in three steps.

1. Provision a **random 32-byte secret** as 64 hex characters in the protected PostgreSQL service environment variable `PLDOTNET_CACHE_KEY`. For example, generate it with `openssl rand -hex 32` or PowerShell 7 `[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))`. Keep it outside the cache and SQL settings. Use a separate key per cluster. Protect the service environment and dumps. Restart the service to inherit or rotate the key.
2. Keep `PGDATA` private to the service account and administrators. The server creates `PGDATA/pldotnet_cache` on demand with Unix mode 0700 and files with mode 0600. Windows inherits the data directory ACL, so verify effective permissions before enabling it. Directory links and reparse points are rejected. On Unix the reader checks the size before opening a slot, uses a nonblocking open without following links and accepts only regular files owned by the service account with mode 0600. A leftover FIFO or over-permissive image is a miss. The next successful publication replaces it. Never install engine or application DLLs in this writable area.
3. As a superuser, set `pldotnet.assembly_cache = on` for the desired sessions. Its default is off. A session can populate the cache ahead of other backends.

```sql
SET pldotnet.assembly_cache = on;
SELECT pldotnet.plcsharp_warmup(ARRAY['public.plus_one(integer)'::regprocedure]);
-- For future connections in a selected application database
ALTER ROLE app_reader IN DATABASE appdb SET pldotnet.assembly_cache = on;
```

The first miss compiles normally. In a fresh session, `SET client_min_messages = debug1;` before a call shows an authenticated hit. The cache covers named functions, including generated DLL wrappers. Anonymous `DO` blocks bypass it. Every new backend still checks the installed DLL and loads that DLL from the approved directory. Recycle existing backends after changing installed files.

The cache uses 1,024 hash slots, each holding at most 1 MiB of IL plus a 32-byte tag. Larger images bypass storage. The digest covers the function OID, generated handler and function source (including signature and templates), approved DLL contents where applicable, runtime version and platform, engine, compiler and metadata reference module IDs. These inputs derive a per-entry HMAC-SHA256 key from the service secret. The engine verifies the tag in constant time and loads the same bytes from memory. A miss, collision, changed input, key rotation, corruption or invalid tag leads to recompilation. Writers publish complete same-directory temporary files by atomic rename. An unavailable key or filesystem falls back to Roslyn with a warning once per backend. Disable the GUC to bypass disk reuse. With the server stopped, the entire cache directory, including temporary files left by interrupted writes, can be removed safely.

Cache files can contain code and literals from uncommitted or dropped definitions. Protect backups and remove old files according to site policy. Authentication covers cache tampering while the service secret and installed dependencies remain trusted. Administrator-authored C# has access to the service environment. Neither the MAC nor an AssemblyLoadContext confines it.

## EF Core and JIT

Generic warmup cannot infer which context, model, arguments or query are safe. In a reviewed read-only entry point, provide an explicit branch to construct the context and access `db.Model`, or execute the same parameterized compiled query once with safe data. Call that branch from the pool hook **in the same function and backend**. See [First in the benchmark DLL](../tests/efbench/Bench.cs). Each call creates and disposes its own context. The test uses a temporary table for isolation. Account for SQL permissions, RLS, side effects, model keys and tenant state. Avoid priming writes or keeping a DbContext or connection in a static field. If the target uses [opt-in context pooling](efcore-spi.md#opt-in-context-pooling), rent and dispose the same way in its warmup branch. Use only stateless contexts because application fields can survive across SQL callers.

Keep the installed engine's ReadyToRun default. User assemblies are collectible, and the runtime [ignores their ReadyToRun code](https://learn.microsoft.com/en-us/dotnet/standard/assembly/unloadability#limitations). Neither backend JIT state nor EF model instances transfer from another process. A background worker would pay its own startup and could only seed disk entries, which an ordinary pool or deployment session can already do.
