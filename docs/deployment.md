# PL/C# deployment and ownership contract

PL/C# is an untrusted PostgreSQL language. Treat the code and every installed dependency as part of the server. This is a development build based on PL/.NET by Brick Abode. Use an isolated UTF-8 PostgreSQL 19 instance for evaluation.

## Roles and grants

- Keep the extension superuser-installed. Only a PostgreSQL superuser can create or replace functions in an untrusted language. Never mark `plcsharp` trusted. See [CREATE LANGUAGE](https://www.postgresql.org/docs/19/sql-createlanguage.html) and [function security](https://www.postgresql.org/docs/19/perm-functions.html).
- Restrict authorship to reviewed, administrator-deployed code. A function executes arbitrary managed code with the OS privileges of the PostgreSQL service account, including file, environment, process, network, reflection and native interop access. SQL executed through SPI runs in the current SQL security context. SQL privileges do not confine the CLR. [AssemblyLoadContext provides no security isolation](https://learn.microsoft.com/en-us/dotnet/api/system.runtime.loader.assemblyloadcontext).
- Use `SECURITY INVOKER` by default. Schema-qualify objects, control schema creation privileges and use a safe `search_path`. Review triggers and callers as well as function bodies. Protect logs and avoid sensitive values in notices and exceptions.
- PostgreSQL normally grants `EXECUTE` to `PUBLIC` on new routines. Revoke it in the same transaction in which you create each function, then grant only to the application role. Audit existing grants separately. The example assumes `app_reader` already exists and the `app` schema is administrator-owned. See [CREATE FUNCTION](https://www.postgresql.org/docs/19/sql-createfunction.html) and [default privileges](https://www.postgresql.org/docs/19/sql-alterdefaultprivileges.html).

```sql
BEGIN;
CREATE FUNCTION app.increment(n integer) RETURNS integer
    LANGUAGE plcsharp STRICT SECURITY INVOKER
    SET search_path = pg_catalog, pg_temp
    AS $$ return checked(n + 1); $$;
REVOKE ALL ON FUNCTION app.increment(integer) FROM PUBLIC;
GRANT USAGE ON SCHEMA app TO app_reader;
GRANT EXECUTE ON FUNCTION app.increment(integer) TO app_reader;
COMMIT;
```

For a dedicated deployment role, run `ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC` as that role before deploying new functions. Do not allow untrusted C# authors in the backend. Supporting them would require a separate, isolated execution service and a different database access design.

## Files and service identity

Use the [package layout and upgrade checklist](windows-support.md#files-and-upgrade). The CI artifacts contain PG19 x64 evaluation ZIPs for Windows and Linux. Stage the inner extension ZIP for the matching OS and server major. [PG15–18](windows-support.md#postgresql-1518-readiness) have experimental build support and local Linux checks only. Each major requires its own native build.

1. Run PostgreSQL as a dedicated, non-administrator account. Grant read/execute access to binaries, managed files, templates and runtime files. Grant write access only where server operation requires it, such as data, approved temporary files and log directories. Restrict outbound network access according to site policy.
2. Stop affected servers for binary upgrades. Review the archive, verify provenance and extract into administrator-controlled staging. Compare any shared `nethost.dll` with the existing file before replacing it. On Windows protect the PostgreSQL root, `bin`, `lib`, `share/extension`, the .NET installation and all parent paths against writes by the service account and ordinary users. Check inherited and effective permissions with `icacls` or the Advanced Security UI. Keep modification rights with administrators and the deployment identity. Protect the service configuration and search path too. See [Windows DLL loading guidance](https://learn.microsoft.com/en-us/windows/win32/dlls/dynamic-link-library-security).
3. On Linux use administrator-owned directories, typically mode 0755, and non-writable binaries, runtime configs, dependency manifests and templates. Keep the runtime root, startup environment, library paths and any links under equivalent control. Never deploy into a writable data or working directory.
4. Pin the service's `DOTNET_ROOT` and architecture-specific overrides when required. Remove unintended hosting, profiling and startup hook overrides. `PLDOTNET_RUNTIME` can select `10` or `11`. The backend selects once and retains the runtime for its lifetime. Recycle backends after changing assemblies, templates, runtime policy or settings.
5. Prebuilt entry points use `Name.dll:Namespace.Class!Method`. Only simple ASCII DLL filenames in `pldotnet-managed/net<major>.0/assemblies/` are accepted. The administrator controls the allowlist by installing individual reviewed DLLs. Absolute paths, directory components, alternate streams and file links are rejected. Do not allow links or writable directories in the approved path. Deploy matching binaries per framework. The engine shares its own framework and package dependencies. Arbitrary private dependency probing is unsupported. This check applies to the declarative DLL entry point only. Full-privilege inline C# can still load other code.

After installation or a catalog update, run `psql -X -v VERBOSITY=verbose -d appdb -f check-install.sql` as an administrator with the [packaged check](../check-install.sql). Confirm the untrusted language passes all three handler checks, then check the server, active .NET and provider versions and the `SPI 42` result before enabling login preload. See [installation diagnostics](windows-support.md#installation-check). This verifies a fresh backend. Recycle the existing pool separately.

If startup fails, test `LOAD 'pldotnet';` from an administrative connection without session preload. In psql, use `\errverbose` after an error. For `22023` on `PLDOTNET_RUNTIME`, select an installed major or remove the override. For `55000` while locating .NET, verify the architecture and `DOTNET_ROOT` seen by the service, then check for both `PlDotNET.dll` and `PlDotNET.runtimeconfig.json` under the selected managed runtime directory. Restart the service after changing its environment.

## Resource limits and errors

| Control | Default | Scope |
| --- | --- | --- |
| `pldotnet.max_spi_rows` | 100,000 | Per statement, 1 to 10,000,000. SPI requests one extra row to detect overflow. A result exceeding the limit raises `54000` and rolls back the statement, including DML with `RETURNING`. |
| `pldotnet.max_cached_functions` | 1,024 | Per backend, 1 to 100,000 distinct non-inline OIDs. New entries beyond the limit raise `54000`. Existing active iterators are never evicted to make space. |
| `pldotnet.max_spi_plans` | 32 | Per backend, 0 to 128. Zero disables plan reuse. Changes take effect on the next outer SPI statement. |
| `pldotnet.warmup` | Empty | At session or local preload, prepare up to 64 semicolon-separated routine signatures. See [login settings](warmup.md#automatic-login). |
| `pldotnet.assembly_cache` | Off | [Authenticated assembly cache](warmup.md#reuse-compiled-assemblies-across-backends) with a separate service secret. |
| `statement_timeout` | Server policy | Set before invoking PL/C#. Use managed polling in long loops. |

The extension parameters are superuser settings registered when the module loads. Set them in the service configuration or in an administrative session. A row cap does not bound individual fields, joins, temporary files or multiple statements. A function count does not limit the cost of compiling any one function. Use PostgreSQL resource settings, OS limits, backend recycling and monitoring. There is no per-function CLR heap quota, forced termination of noncooperative managed loops, or guarantee that collectible assemblies are reclaimed immediately. Dropped function OIDs can remain until backend exit. EF metadata and static delegates can extend retention.

Managed code can call `Elog.Debug`, `Log`, `Info`, `Notice` and `Warning` on the backend thread. `Elog.Error` throws. SPI errors copy SQLSTATE, message, detail, hint, positions, context, object names and source fields into `PostgresException`. Uncaught SPI errors return the primary message and SQLSTATE to PostgreSQL, including wrapped EF errors. Other unhandled execution exceptions use `38000`. Function compilation failures use `42P13`. Read the PostgreSQL `DETAIL` field for Roslyn error codes and source positions, unsupported PostgreSQL types or invalid signature details. For PL/pgSQL, use `GET STACKED DIAGNOSTICS detail = PG_EXCEPTION_DETAIL;` inside an exception handler. See [the error checks](../tests/robustness.sql). Managed execution messages and compiler details are clipped to 1,023 bytes on a character boundary. The historical trigger wrapper still warns and skips the row on ordinary managed trigger exceptions. PostgreSQL failures and cancellation propagate. Test this behavior before relying on trigger enforcement.

## SPI plan reuse

The backend keeps up to `pldotnet.max_spi_plans` recently used plans with [SPI_keepplan](https://www.postgresql.org/docs/19/spi-spi-keepplan.html). Exact SQL and ordered parameter OIDs identify a statement. A hit supplies new values and NULLs in the current transaction and security context. Every command executed inside C# retains its error-recovery subtransaction and row limit. A [returned query](windows-support.md#returning-a-scalar-query) runs after C# returns. It retains the row limit and propagates errors directly to the calling SQL statement without an extra subtransaction. PostgreSQL chooses custom or generic plans and handles dependency, statistics and search path changes under its [prepared statement rules](https://www.postgresql.org/docs/19/sql-prepare.html).

The extension also clears its kept plans when the effective role or security context changes, on relation, procedure, type, cast and collation invalidations, or when built-in planner, EXPLAIN, locale and compatibility settings change. A third-party planner hook with its own settings can require explicit invalidation. Disable reuse for such workloads, or if preparing a query changes its performance. Eviction frees the least recently used plan. The entry limit bounds the number of plans. Memory usage depends on their sizes.

Simple SELECT, INSERT, UPDATE and DELETE statements up to 8,192 bytes with at most 64 arguments are eligible. Leading comments, embedded semicolons, quoted string literals, dollar quotes, utility commands and recursive SPI during active plan execution take the one-shot path. This avoids capturing a literal such as `'now'::timestamp` at prepare time. Use positional parameters, qualify object names and keep `search_path` safe.

## UTF-8 text spans

Ordinary `text` arguments use C# strings. For byte-oriented work in a UTF-8 database, put `// plcsharp-utf8` alone on the first nonblank line of a `STRICT` inline scalar function. For example, strip an ASCII prefix without decoding the rest of the string.

```sql
CREATE FUNCTION untag(s text) RETURNS text STRICT LANGUAGE plcsharp AS $$
    // plcsharp-utf8
    return s.StartsWith("id:"u8) ? s[3..] : s;
$$;
SELECT untag('id:東京'), untag('other'), untag(NULL);
```

Every scalar `text` argument and the `text` return type become `ReadOnlySpan<byte>`. Indexes count bytes. Keep slices on character boundaries. An unchanged input reuses its original Datum. Other results are checked for valid UTF-8 and embedded NUL before copying into PostgreSQL memory. A default or empty span returns empty text. PostgreSQL handles NULL inputs through `STRICT`. Use the ordinary string mapping when the body needs to return SQL NULL for a text result.

The function must have a text input. Other scalar mappings remain available, for example `RETURNS integer` with `return s.Length;` returns the byte count. The marker excludes OUT/INOUT, sets, records, triggers and void functions. The input span borrows PostgreSQL memory for this invocation only. Never mutate the buffer or retain a pointer. See the [conversion checks](../tests/robustness.sql) and [paired echo workload](measurements.md#utf-8-span-echo).

## Native and managed lifetimes

The native module uses the PostgreSQL allocator. All sizes are bytes unless a row or element count is explicitly indicated. See [SPI memory management](https://www.postgresql.org/docs/19/spi-memory.html).

| Object | Owner, lifetime and cleanup |
| --- | --- |
| Function metadata, arguments, trigger rows and null flags | PostgreSQL owns the call frame and catalog tuples. Up to eight inputs use stack slots in the native handler. Larger argument vectors use the current PostgreSQL memory context. Read-only spans borrow the slots only during the delegate. Copy variable-length inputs before retaining any data beyond the call. Never retain a Datum pointer in a delegate, enumerator, static field or task. The native cache retains OIDs, catalog tuple identity and scalar metadata. |
| Detoasted text, JSON, bytea, bit strings, arrays, ranges, records and geometry | Native getters expose borrowed pointers in the caller or tuple context. Read only the declared length. The managed handlers materialize managed values except for opt-in text spans. Managed arrays passed to native constructors live through that call only. For changed strings, the UTF-8 encoder writes directly into PostgreSQL storage. |
| Outgoing Datums, records and trigger replacements | The native handler restores its caller's context after `SPI_connect_ext`. Constructors allocate by-reference outputs there. A scalar returning an unchanged text, varchar or bpchar input can return the original Datum within the same call. PostgreSQL owns the result after `SPI_finish` and releases storage on context reset. C# never frees PostgreSQL allocations. A scalar or single-column result uses a call-local slot. Wider results use zero-initialized arrays in the PostgreSQL context. Resizing a record discards the old slots. |
| SPI parameters, intermediate values and tuple tables | Generated interop borrows parameter and result scratch spans for each native call. Up to 16 parameters and 64 result cells use stack scratch space. Wider inputs or rows fall back to managed arrays. Native parameter values belong to the current context. Single-value positional scalar results skip reader creation. For kept plans the executor can deliver a single pass-by-value column directly without creating a tuple table. The reader copies column names, OIDs, null flags and all rows, then frees the table with `SPI_freetuptable` in `finally`. No tuple table crosses an SPI boundary. Disposing the reader releases managed references. |
| Failed statement and failed save | The C wrapper copies `ErrorData` into the parent context before clearing the error and rolling back. Field pointers are borrowed. Managed code copies them before `FreeErrorData`. A successful save releases its internal subtransaction. A failed save rolls it back. Both restore the parent memory context and resource owner. |
| Set-returning functions | Where PostgreSQL prefers materialization, scalar SRFs, matching `RETURNS TABLE` and `SETOF record` functions fill up to 256 cells at a time. Each batch contains whole rows. The tuplestore copies the rows before batch memory resets and may spill under `work_mem`. Select-list calls and rows wider than the buffer keep value-per-call delivery. Dynamic records check the field count and each non-null OID against the caller’s column list before insertion. A mismatched batched record raises `38000`. Each iterator has a context reset callback. The managed cache owns the iterator until cleanup, including early termination. Iterator state must contain managed copies. Avoid database access in iterator cleanup. |
| Generated code | Per-backend Roslyn references and templates are reused. Replacing a function requests unloading of its collectible context. `DO` blocks request unloading after use. Host dependencies and the CLR live for the backend lifetime. |

Native constructors guard variable lengths against `MaxAllocSize` before adding headers or multiplying element sizes. Multi-column result vectors use PostgreSQL's checked array allocators. Array conversion checks rank, dimensions and element products, and bit strings use the packed byte length. Invalid variable-size pointer results become managed exceptions. This contract assumes well-formed PostgreSQL inputs and trusted managed callers. It is not certification of every native error or out-of-memory path.

The [privilege tests](../tests/privileges.sql) exercise author and execution restrictions and reject a path to an installed DLL. The [robustness tests](../tests/robustness.sql) exercise limits, cancellation, thread checks, SQLSTATE recovery and long UTF-8 values. [Resource tests](../tests/resources.sql) record one backend's PID, working set, handle count, managed heap and cumulative allocations. These samples cannot establish leak freedom or a safe production budget.
