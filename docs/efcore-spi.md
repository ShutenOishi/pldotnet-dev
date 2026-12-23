# Using EF Core inside PL/C#

This development build extends Brick Abode's PL/.NET. It keeps `CREATE EXTENSION pldotnet` and `LANGUAGE plcsharp`. Use PostgreSQL 19, a UTF-8 database and the [matching runtime installation](windows-support.md). Only superusers should author C# functions. Review the [deployment policy](deployment.md) before granting execution.

## Try it in one psql session

Run this in a disposable database with the extension installed. The query sees two uncommitted rows in a temporary table. A new connection could not see that table.

```sql
BEGIN;
CREATE TEMP TABLE basket ("Id" integer PRIMARY KEY, "Amount" integer NOT NULL);
INSERT INTO basket VALUES (1, 7), (2, 35);

CREATE FUNCTION basket_total(minimum integer) RETURNS integer
LANGUAGE plcsharp STRICT AS $$
    using var db = new Store(SpiDb.Options<Store>());
    return db.Set<Item>().Where(i => i.Amount >= minimum).Sum(i => i.Amount);

// plcsharp-members
    public sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Item>().ToTable("basket", "pg_temp");
    }

    public sealed class Item
    {
        public int Id { get; set; }
        public int Amount { get; set; }
    }
$$;
SELECT basket_total(5), basket_total(10);
ROLLBACK;
```

The expected row is `42 | 35`. Put `// plcsharp-members` on a line by itself starting in column one after the method body. Text below the marker becomes members of the generated static class. It can include entity types, a context and static query delegates. The template imports `Microsoft.EntityFrameworkCore`, `PlDotNET.Handler` and LINQ. The same helper is available from a prebuilt function DLL referencing the matching `PlDotNET.Handlers` and EF Core assemblies.

For writes, use the usual change tracker and dispose the context in the same invocation.

```csharp
var row = new Item { Id = 3, Amount = 12 };
db.Add(row);
db.SaveChanges();
row.Amount += 5;
db.SaveChanges();
db.Remove(row);
db.SaveChanges();
```

[tests/efcore.sql](../tests/efcore.sql) is the executable example with a database-generated key, nullable text, a parameter containing SQL punctuation and Unicode, a projection, a typed join, an aggregate and rollback checks. A second temporary table exists before the transaction, so the test can check that the caller sees the inserted row before rollback and that no inserted row survives it.

## What runs in the backend

1. `SpiDb.Options<T>()` and `SpiDb.Configure(builder)` configure the [Npgsql provider](https://www.npgsql.org/efcore/) for the PostgreSQL major reported by the native module. The [CI target is PG19](windows-support.md#postgresql-1518-readiness). The SPI adapter defaults to 19 for offline configuration. Regenerate version-sensitive models for the intended server. Npgsql translates LINQ and generates PostgreSQL modification SQL. The adapter replaces the relational connection, modification batch factory and batch executor through EF services. No socket, DSN, credentials, data source or connection pool are needed.
2. `SpiRelationalConnection` creates a logical `SpiConnection`. Its `DbCommand` uses stock Npgsql input parameters. `SpiSql` translates named placeholders into numbered PostgreSQL parameters. Values never become SQL text. Each logical connection retains one rewrite for commands inside `SaveChanges` and one for other commands. Alternating a read with a save can reuse both. Each slot requires identical SQL and ordered parameter names and covers up to 8,192 UTF-16 code units, 16 statements and 64 names of up to 256 code units each. OIDs, values and NULL flags are rebound on every execution. For hand-written SQL, the [positional overloads](windows-support.md#in-process-sql) take `$1`, `$2` and explicit typed values. A single trailing semicolon is optional. EF uses the command adapter automatically. The compatibility scanner handles quoted text, identifiers, dollar quotes and comments, but is not a general PostgreSQL parser. Keep `standard_conforming_strings` enabled.
3. `DatumConversion.ParameterOid` and the existing handlers bind type OIDs, Datum values and null flags to [kept or one-shot SPI plans](deployment.md#spi-plan-reuse). `SpiDataReader` copies rows before freeing the tuple table. Each statement runs in an internal subtransaction. An error rolls it back before managed code receives a `PostgresException`.
4. The ordinary Npgsql update batch expects wire-protocol metadata. `SpiModificationBatch` groups up to 16 modifications in an EF command, splitting groups above 64 parameters. A single wider modification still runs on its own. SPI executes each statement separately. For bounded named batches without a literal `$` in the original SQL, each statement binds the range from its lowest to highest referenced parameter. This lets repeated inserts share a plan even when their EF parameter names differ. Mixed positional and named SQL keeps its original numbering. The reader keeps a row count or generated `RETURNING` row per statement for concurrency checks. A one-row, one-column result stores its copied name, type and value directly, without separate arrays. For projections consisting entirely of PostgreSQL `integer` columns, typed reads avoid boxing each value. Object access still returns a boxed integer or `DBNull.Value`. The public `RecordsAffected` remains the aggregate for the command. A missing expected row raises `DbUpdateConcurrencyException`. `SpiBatchExecutor` opens a further internal subtransaction around all commands in one `SaveChanges`. Failure rolls back that save even when the function catches the exception. Recreate the context or clear the change tracker before retrying.

A successful save releases only the inner subtransaction. The calling statement still controls commit and rollback. Earlier saves survive a later *caught* failed save, subject to the caller's transaction. Regular PostgreSQL rules apply to sequence advancement, permissions, triggers, isolation and search paths. Use schema-qualified names. EF cannot start an independent transaction, create savepoints through `Database.BeginTransaction` or switch databases. The legacy non-atomic `CALL` transaction helpers are a separate API.

## Limits and cancellation

- Prefer synchronous EF calls. The task-returning methods tested here complete work synchronously on the backend thread. No asynchronous I/O, background work, concurrent context use or parallel queries are provided. A continuation which changes threads cannot call SPI. Dispose each context or lease before returning. Never retain a reference to a context, connection, reader or queryable between SQL invocations.
- Set `statement_timeout` **before** calling the function. PostgreSQL checks cancellation inside SPI. Call `Spi.ThrowIfCancellationRequested()` in bounded CPU loops. The adapter polls while copying results and checks pending interrupts after managed calls. PostgreSQL cancellations surface as `57014`. Managed tokens are checked between save statements and batches, and before releasing the save scope. They cannot preempt a running SPI call or arbitrary C# code. A PostgreSQL timeout during a multi-batch save rolls back the save and reaches the SQL caller even if C# catches the wrapped error. [The cancellation test](../tests/efcore.sql) also verifies repeated failed saves and pooled reuse in the same backend. `DbCommand.Cancel` and client command timeouts are unsupported.
- Results are buffered. Bound both row count and row width. Use `Take`, selective projections and server-side aggregates. The [resource settings](deployment.md) limit rows per statement and distinct cached function OIDs. They do not cap total managed or native memory.
- Use mapped CLR types from [the handlers](../dotnet_src/TypeHandlers/Handler.cs). The EF suite exercises integer, nullable text, UUID, date, boolean and bytea. The SPI suite covers additional types independently. EF mappings that require Npgsql wire readers or unmapped OIDs can fail. In particular `numeric`, `jsonb`, provider-specific spatial plugins, user enums, multiranges and arbitrary custom PostgreSQL types are outside this EF contract. Cast to a supported type explicitly where appropriate.
- This is a query and tracked-DML adapter. Database creation, migrations, schema introspection, retries, distributed transactions, stored procedure mapping, COPY, streaming and arbitrary provider extensions are outside the tested surface. Connection metadata reports the target PostgreSQL major with minor version zero. For the actual database name and server version query PostgreSQL directly. Fully qualified client Npgsql calls still have normal network capabilities.

## Repeated queries and compiled models

The [pool hook guide](warmup.md#ef-core-and-jit) distinguishes wrapper compilation from building a model or warming a particular query. In the [benchmark DLL](../tests/efbench/Bench.cs), `First` creates a context per invocation. `Measure` uses one context for the first query, warmup and 500 timed queries. See [the PG19 results](measurements.md#startup-and-ef-core) for both timing boundaries.

`SpiDb.Options<Store>()` reuses the default configuration for that context type in the backend. Create and dispose a fresh `Store` in each call. Each context still has its own change tracker and logical connection. The [fresh-context benchmark](../tests/performance/ef-context.sql) measures this usage separately from repeated queries in a single context.

For entity reads without change tracking, reuse `SpiDb.NoTrackingOptions<Store>()`. This changes EF tracking only. PostgreSQL privileges and write capabilities stay the same. Use a separate builder for other policies. For example, to observe one modification per EF command when using command interceptors, set a smaller maximum.

```csharp
using var query = new Store(SpiDb.NoTrackingOptions<Store>());
var builder = SpiDb.Configure(new DbContextOptionsBuilder<Store>());
builder.UseNpgsql(pg => pg.MaxBatchSize(1));
using var db = new Store(builder.Options);
```

For a hot, stable query use a static delegate alongside the context declaration, then call `CountAtLeast(db, minimum)` in the function.

```csharp
private static readonly Func<Store, int, int> CountAtLeast =
    EF.CompileQuery((Store db, int n) => db.Set<Item>().Count(i => i.Amount >= n));
```

### Opt-in context pooling

For frequent calls with a **stateless** context like the `Store` above, rent a context for the duration of the call. The [compiled count example](../tests/performance/ef-pool.sql) uses this pattern.

```csharp
using var db = SpiDb.Rent<Store>();
return CountAtLeast(db, minimum);
```

For reads that should leave the tracker empty, use the same pool with tracking disabled for one rental.

```csharp
using var db = SpiDb.RentNoTracking<Store>();
return db.Set<Item>().Single(i => i.Id == id).Amount;
```

Disposal restores the configured tracking behavior for the next rental. This option does not restrict writes. Use a public constructor accepting `DbContextOptions<Store>`. The backend keeps up to one idle context per type through EF's `PooledDbContextFactory`. A nested rental gets a separate instance. Disposal returns the lease and EF resets the tracker and logical connection. Ordinary `Options<T>()` and `NoTrackingOptions<T>()` remain independent. There is no pool of network connections.

**SQL callers and roles can change between leases.** EF does not clear your fields or run `OnConfiguring` on each rental. Use a fresh context for per-caller configuration, tenant or role state, custom interceptors, or any mutable state you cannot reset. Never retain a lease or anything tied to it after disposal. Pass query values as parameters. See the [reset and failed-save tests](../tests/efcore.sql) and [paired measurements](measurements.md#context-pooling).

### Compiled models

For a prebuilt model, use a design-time context from the same target and EF version. Generate with `dotnet ef dbcontext optimize` and build the generated files into the function DLL. EF discovers the generated model, or use `SpiDb.Configure(new DbContextOptionsBuilder<Store>()).UseModel(Generated.StoreModel.Instance).Options`. Regenerate when the schema, mappings or target changes. See the [benchmark project](../tests/efbench) and [measurements](measurements.md). No generated model is shared across unrelated functions. Inline contexts use EF's runtime model by default. See [EF performance guidance](https://learn.microsoft.com/en-us/ef/core/performance/advanced-performance-topics) for compiled-model restrictions.
