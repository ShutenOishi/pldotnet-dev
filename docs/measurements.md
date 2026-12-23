# PL/C# measurements and engineering decisions

## Phase 6 results on PG19

**Returned SPI counts were within 2.5% of PL/pgSQL in all four jobs.** Positional readers and integer sets were also within that range. Integer calls, UTF-8 span echoes and two-column sets took less time than PL/pgSQL. Ordinary string echoes and counts executed inside C# took longer.

[Run 51309783084](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/51309783084) tested the final code revision `cde6567` on PostgreSQL 19.0 x64 with .NET 10.0.16 and 11.0.1. Each job passed 569 SQL assertions, 436 xUnit tests and the separate EF, warmup and cache checks. The [recorded CI medians and ranges](phase6-final-ci.csv) come from the four `benchmarks.json` artifacts. Filter by run ID to separate this snapshot from the earlier [paired EF comparison](#typed-integer-projections-and-generated-keys). PG15–18 have [experimental build support](windows-support.md#postgresql-1518-readiness) and no CI measurements here.

### Warm PL/C# versus PL/pgSQL

Each cell divides the PL/C# median elapsed time by the matching PL/pgSQL median. **Below 1× favors PL/C#.** [The harness](../tests/performance/warm.sql) rotates the order of PL/C#, PL/pgSQL and plain SQL in the same backend and transaction. Each variant gets one warmup and nine timed rounds with checked results. A round covers 100,000 scalar calls or output rows, or 5,000 SPI calls. Both text variants echo the same 256 ASCII bytes.

| Warm workload | Windows .NET 10 | Windows .NET 11 | Linux .NET 10 | Linux .NET 11 |
| --- | ---: | ---: | ---: | ---: |
| No arguments | 0.853× | 0.938× | 0.839× | 0.802× |
| Strict integer | 0.843× | 0.877× | 0.785× | 0.722× |
| Integer, half NULL | 0.843× | 0.898× | 0.805× | 0.773× |
| Text echo, UTF-8 span | 0.867× | 0.918× | 0.830× | 0.741× |
| Text echo, string | 1.084× | 1.196× | 1.149× | 1.024× |
| Integer set | 0.990× | 1.016× | 0.987× | 1.012× |
| Two-column table | 0.383× | 0.494× | 0.423× | 0.424× |
| Dynamic record | 0.597× | 0.705× | 0.632× | 0.577× |
| SPI reader, positional | 0.994× | 1.008× | 0.990× | 1.020× |
| SPI reader, command | 1.056× | 1.021× | 1.058× | 1.093× |
| SPI count, returned query | 1.024× | 1.000× | 1.015× | 1.010× |
| SPI count, positional | 1.156× | 1.148× | 1.135× | 1.183× |
| SPI count, command | 1.243× | 1.175× | 1.211× | 1.269× |

For the Windows .NET 11 returned count, PL/C# took 16.377 ms (15.807–17.816) and PL/pgSQL took 16.383 ms (15.897–17.456). Treat that as parity. Plain SQL took 6.988 ms. These are report-only observations on shared runners. Load, tiering and garbage collection can move the medians. Compare each cell with its own control. Different jobs cannot establish a runtime ranking or a speed change between revisions.

* The [UTF-8 span](deployment.md#utf-8-text-spans) result uses a strict byte-oriented function that returns its input unchanged. Use the string row for the usual C# mapping.
* The [returned query](windows-support.md#returning-a-scalar-query) binds the original SQL arguments and runs after C# returns. SQL errors go directly to the caller. When C# must bind computed values or catch an error, use the positional or command API and budget for its recovery subtransaction.
* The reader sums 5.5 rows per call on average. The dynamic record uses the same typed PL/pgSQL control as the two-column table. Set timings count output rows from one invocation.

### Startup and EF Core

Median milliseconds from the same four jobs. The cold scalar and first EF statement timers run from statement receipt through result evaluation in fresh backends using ReadyToRun. They include CLR startup and compilation of the scalar function or DLL wrapper. The LINQ and compiled timers start inside the [benchmark DLL](../tests/efbench/Bench.cs). Each uses a new context for the first count, then 50 untimed counts and 500 timed counts in that context. Each initial and 500-query figure is the median of three trials. The last column covers nine rounds per variant, each with 16 saves of 16 rows, alone or with one compiled read after every save.

| Runner | Cold scalar | First EF statement | First LINQ / compiled | 500 LINQ / compiled | 256 inserts / with reads |
| --- | ---: | ---: | ---: | ---: | ---: |
| Windows .NET 10 | 628.511 | 973.912 | 292.560 / 303.680 | 71.071 / 18.945 | 12.610 / 14.453 |
| Windows .NET 11 | 362.801 | 544.803 | 162.760 / 172.990 | 15.489 / 4.394 | 4.980 / 5.741 |
| Linux .NET 10 | 473.983 | 712.596 | 223.250 / 236.880 | 47.314 / 6.486 | 8.728 / 10.820 |
| Linux .NET 11 | 596.980 | 925.024 | 294.140 / 289.630 | 70.733 / 16.036 | 12.586 / 14.315 |

The [pool hook](warmup.md) can move compilation into connection setup. Model creation and query preparation are separate. The CSV lists setup times alongside subsequent calls, as well as the separate fresh and pooled context tests. The 500-query loop above excludes repeated SQL-to-C# calls.

See [reproduction instructions](#how-to-reproduce-the-ci-measurements) for timing boundaries and the optional same-runner comparison. The sections below record earlier experiments and revisions.

## Interleaved EF reads and saves

Run [ef-save.sql](../tests/performance/ef-save.sql) with `psql -XwqAt -v interleaved=1 -f tests/performance/ef-save.sql` after loading `scalars.sql`. Each measured round uses one context to insert 16 groups of 16 identity rows. After each save it clears the tracker and checks that a compiled query starting at the first new key sees 16 rows. This exercises the separate bounded rewrites for saves and ordinary commands.

Local Ubuntu x64, PG19.0 (`-O1`), ReadyToRun. A was `4f19899`, B was `5f85102`, which separates the save and query rewrites. Both used the same fixture in order A B B A B A A B on the same VM and cluster for each runtime. Each pass used a fresh backend with one untimed and nine measured rounds. Each median covers 36 rounds per build, including the cost of the interleaved counts.

| Runtime | Median ms before → after | Min–max ms before → after | Managed bytes per inserted row |
| --- | ---: | ---: | ---: |
| 10.0.16 | 15.331 → 19.647 | 12.462–115.842 → 12.903–138.792 | 6,153 → 5,669 |
| 11.0.0 | 21.323 → 18.158 | 13.160–141.838 → 10.263–138.711 | 6,497 → 6,014 |

The managed allocation medians fell by 483.25 bytes per inserted row on both runtimes. The elapsed medians moved in opposite directions. This workload favors alternating stable query shapes. It trades a second bounded SQL rewrite per connection for less repeated parsing.

## Typed integer projections and generated keys

[Paired run 51260399133](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/51260399133) measured `4f19899` first and `54d713a` second on each PG19 runner, with separate installations and the same benchmark driver and fixtures. Arrows show reference → candidate medians in milliseconds. Each projection batch reads 256 integers in each of 100 queries. The [recorded results](phase6-final-ci.csv) include ranges and managed bytes per operation.

| Runner | 100 projections | 500 warm compiled counts | 256 identity inserts |
| --- | ---: | ---: | ---: |
| Windows .NET 10 | 20.833 → 16.760 | 21.103 → 18.782 | 12.113 → 12.257 |
| Windows .NET 11 | 17.497 → 15.670 | 7.663 → 7.528 | 10.847 → 10.894 |
| Linux .NET 10 | 12.058 → 10.921 | 5.020 → 5.084 | 7.779 → 7.844 |
| Linux .NET 11 | 12.136 → 11.271 | 5.291 → 5.131 | 8.539 → 8.521 |

The projection medians fell on all four runners and managed allocations fell by about 6,144 bytes per 256-value query. Count and insert timings moved both ways. The fixed order leaves room for drift. For example, the Windows .NET 11 PL/pgSQL control for the returned count fell from 27.892 to 24.143 ms while PL/C# fell from 28.632 to 24.805 ms. Both ratios round to 1.03×.

### Earlier local pair

Local Ubuntu x64, PG19.0 (`-O1`), ReadyToRun, comparing `54d713a` with the typed reader on the same VM and cluster per runtime. Each fresh backend ran [100 compiled projections](../tests/performance/ef-reader.sql), [256 identity inserts](../tests/performance/ef-save.sql) and [500 compiled counts](../tests/efbench/Bench.cs) in that order. .NET 10 ran B A A B and .NET 11 ran A B B A with A as the reference. Each projection round checked 25,600 rows summing to 3,302,400. Each insert round checked the generated values and row count. Each count loop checked a sum of 2,750.

| Runtime | Workload | Median ms before → after | Min–max ms before → after | Median managed bytes per query or insert |
| --- | --- | ---: | ---: | ---: |
| 10.0.16 | Projections | 19.593 → 17.855 | 16.679–135.150 → 15.940–132.221 | 59,734 → 53,590 |
| 11.0.0 | Projections | 20.008 → 23.942 | 16.085–550.098 → 14.024–244.242 | 59,726 → 53,582 |
| 10.0.16 | Inserts | 12.486 → 13.401 | 11.941–20.567 → 12.048–16.798 | 5,584 → 5,560 |
| 11.0.0 | Inserts | 15.590 → 13.532 | 11.816–60.721 → 11.541–64.635 | 5,931 → 5,907 |
| 10.0.16 | Counts | 9.326 → 10.005 | 9.215–9.438 → 9.722–10.289 | 2,224 → 2,200 |
| 11.0.0 | Counts | 15.257 → 18.685 | 15.069–15.444 → 18.123–19.247 | 2,208 → 2,184 |

Per build and runtime there were 18 rounds after warmup for projections and inserts and only two count loops. The integer reader saved 24 managed bytes per non-null integer in these workloads. Timing was mixed, with both count medians higher and large outliers in projections. These local samples do not establish a throughput gain.

## Context pooling

[The pool workload](../tests/performance/ef-pool.sql) compares a fresh `new Store(SpiDb.Options<Store>())` with `SpiDb.Rent<Store>()` on the same build. Each SQL-to-C# call acquires and disposes a context around one parameterized compiled count. Each side checks a sum of 2,750 across 500 calls. After loading [scalars.sql](../tests/performance/scalars.sql), run `psql -XwqAt -v pool=1 -f tests/performance/ef-context.sql` in the benchmark database. CI reports this pair as `ef_pool` when the revision includes the pool fixture.

Local Ubuntu x64, PG19.0 (`-O1`), ReadyToRun. Three fresh backends per runtime each ran one warmup and nine measured rounds, alternating the two variants in the same transaction. Medians and ranges cover 27 rounds per side.

| Runtime | Fresh → pooled ms | Fresh → pooled range in ms | Managed bytes per invocation |
| --- | ---: | ---: | ---: |
| .NET 11.0.0 | 228.141 → 14.527 | 61.580–785.563 → 10.636–77.604 | 45,185 → 2,216 |
| .NET 10.0.16 | 176.080 → 11.389 | 54.527–532.346 → 10.266–74.081 | 43,886 → 2,232 |

Each session had a lower pooled median. The large spread makes the size of the timing gain host-dependent. This workload includes context acquisition and SQL dispatch. The first and warm LINQ measurements below use a single ordinary context. [Pooling requires a stateless context](efcore-spi.md#opt-in-context-pooling).

## EF reader and statement binding after `9c2f5c9`

A local allocation probe reused one logical connection and issued 1,000 fresh commands per round for `SELECT @p::int AS value`. It set a different integer each time and checked the sum. On both runtimes the warm reader, including execution and reading the integer, fell from 232 to 168 bytes per query. The command and parameter still cost 168 and 360 bytes. One-cell results now store the column and value directly. For repeated named modifications the adapter can also [bind a smaller range per statement](efcore-spi.md#what-runs-in-the-backend).

Local Ubuntu x64, PG19.0 (`-O1`), .NET 11.0.0 ReadyToRun. The same cluster ran A B B A B A A B with A at `9c2f5c9` (the following documentation commit has identical binaries). Each pass used a fresh backend per [count variant](../tests/efbench/Bench.cs), reversing variant order each pass, and a third backend for [nine insert rounds](../tests/performance/ef-save.sql). Values are medians across four sessions per build, 36 rounds for inserts. Times include host contention.

| Workload | Median ms before → after | Managed bytes per query or row |
| --- | ---: | ---: |
| First LINQ | 438.49 → 551.98 | — |
| First compiled | 454.06 → 413.80 | — |
| 500 warm LINQ | 40.773 → 76.707 | 6,538 → 6,474 |
| 500 warm compiled | 9.781 → 10.627 | 2,272 → 2,208 |
| 256 inserts | 14.176 → 13.358 | 5,971 → 5,899 |

Both warm count medians rose in this local pair. The LINQ ranges were 35.533–93.384 → 39.785–107.914 ms and compiled ranges were 8.898–12.638 → 9.777–11.717 ms. Insert ranges were 11.809–114.721 → 11.359–108.389 ms. The reproducible saving here is allocation. The timings alone do not establish a query speedup.

## Paired PG19 results through `35e3bee`

[Run 51215020812](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/51215020812) measured the candidate first, then `63044cc` on the same runner with a fresh cluster. Each job used PostgreSQL 19.0, .NET 11.0.1 or 10.0.16, the same driver and EF fixture, and the same controls. [The measurements](phase6-ci.csv) include job IDs, operation counts, medians, ranges, managed allocations and ratios. All four jobs passed the 569 SQL assertions, 436 xUnit tests and separate EF checks. Times below are report-only. Compare within each row. Arrows go from reference to candidate.

### SPI count

Each cell uses the median of nine batches of 5,000 counts. Ratios divide C# time by the matching PL/pgSQL time, so lower is faster. The [positional and returned queries](../tests/performance/scalars.sql) count the same rows with the same bound integer, VOLATILE semantics and row cap. The reference has only the positional and command APIs. The returned-query columns compare the new form to its own control on the candidate.

| OS and .NET | Positional ms | Positional ratio | Returned query / PL/pgSQL ms | Returned ratio | Npgsql command ratio |
| --- | ---: | ---: | ---: | ---: | ---: |
| Windows .NET 11 | 29.577 → 25.963 | 1.151 → 1.116 | 23.283 / 23.307 | 0.999 | 1.192 → 1.171 |
| Windows .NET 10 | 43.168 → 38.298 | 1.193 → 1.182 | 33.025 / 32.439 | 1.018 | 1.254 → 1.255 |
| Linux .NET 11 | 24.752 → 23.551 | 1.172 → 1.133 | 21.004 / 20.722 | 1.014 | 1.231 → 1.175 |
| Linux .NET 10 | 20.967 → 19.936 | 1.191 → 1.141 | 17.961 / 17.391 | 1.033 | 1.283 → 1.230 |

On Windows .NET 11 the new form took 23.101–24.865 ms against 23.078–29.999 ms for PL/pgSQL. Treat 0.999× as parity. The other jobs were 1.4–3.3% over their controls. The per-thread managed counter measured 0 bytes per returned count, 48 for positional and 592 (.NET 11) or 664 (.NET 10) for the disconnected command. PostgreSQL still allocates memory. Plain SQL took 10.343 ms for the Windows .NET 11 returned-query control.

The positional control on that runner also sped up, 25.702 → 23.255 ms. The fixed order and extra candidate workload make small differences hard to attribute. [The earlier receiver-only run](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/51207573591) measured Windows .NET 11 at 1.219× → 1.155× for positional counts. Its Linux .NET 11 time rose 17.418 → 18.299 ms even as the ratio fell. For [1,000 scalar calls producing 128 rows each](../tests/performance/scalar-rows.sql), all four paired medians fell in both runs. Windows .NET 11 measured 20.657 → 16.466 ms in the later pair.

### EF Core over SPI

Median milliseconds. [First counts](../tests/efbench/Bench.cs) include context construction and model setup inside the method. Each variant starts in three fresh backends and runs 50 more checked queries before timing 500 in the same context. [The write test](../tests/performance/ef-save.sql) measures nine rounds of 16 saves with 16 identity rows each, checking generated keys and row counts.

| OS and .NET | First LINQ | First compiled | 500 LINQ | 500 compiled | 256 inserts |
| --- | ---: | ---: | ---: | ---: | ---: |
| Windows .NET 11 | 209.47 → 213.09 | 217.51 → 218.49 | 49.521 → 45.369 | 8.362 → 6.700 | 17.735 → 9.386 |
| Windows .NET 10 | 294.11 → 296.80 | 298.98 → 305.75 | 79.180 → 74.735 | 24.249 → 19.627 | 31.564 → 12.467 |
| Linux .NET 11 | 214.93 → 218.86 | 212.25 → 218.48 | 47.033 → 47.074 | 7.216 → 6.560 | 19.169 → 8.330 |
| Linux .NET 10 | 225.18 → 218.25 | 229.76 → 221.05 | 21.262 → 19.275 | 6.550 → 5.811 | 13.789 → 9.096 |

First-query times moved both ways. Warm compiled queries and saves took less time on all four jobs. Each warm query allocated 624 fewer managed bytes on .NET 11 and 696 fewer on .NET 10. Windows .NET 11 insert allocation fell from 8,067 to 5,989 bytes per row. Insert batches ranged from 16.596–57.531 → 8.685–50.799 ms there. [Another same-runner pair](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/51209831893) measured 5.876 → 5.340 ms for the same 256 inserts on Windows .NET 11. The size of the timing benefit varies considerably.

## Returning a scalar query

The [opt-in marker](windows-support.md#returning-a-scalar-query) moves the final SQL execution past the managed return. Only this query can use the SQL caller's error handler directly. It reuses the original SQL arguments, plan checks, receiver and row cap. Normal `Spi.ExecuteScalar` calls keep their internal recovery point. In [warm.sql](../tests/performance/warm.sql) the `spi_scalar_query` and `spi_scalar_positional` cases run identical SQL, both with default VOLATILE semantics. Each has its own PL/pgSQL and plain SQL control.

A local PG19.0 (`-O1`) .NET 11.0.0 ReadyToRun probe ran just these two cases in three fresh backends. Across 27 checked rounds of 5,000 calls, the positional → returned-query medians were 41.14 → 37.01 ms, or 1.105× → 1.004× PL/pgSQL. The controls measured 37.22 → 36.85 ms. C# ranges of 39.81–70.68 and 36.25–60.05 ms overlap. The managed allocation counter fell from 48 to zero bytes per call. This probe measured the by-value count before adjusting the lifetime of by-reference results.

A follow-up experiment on the same local host encoded SQL directly into a single native string. Four sessions per build ran in order A B B A B A A B, comparing `9c2f5c9` with the experiment. Over 36 rounds per build the returned-count median moved 37.962 → 37.764 ms while PL/pgSQL moved 37.671 → 37.356 ms. The ratio moved 1.008× → 1.011×. The experiment did not justify another interop entry point and was left out.

## EF command and modification batches

At this revision the adapter used Npgsql's batch command for parameter storage, retained one bounded placeholder rewrite on the logical connection and combined column names and types in one metadata array. Since `5f85102` it retains [separate rewrites for saves and other commands](#interleaved-ef-reads-and-saves). Repeated commands still bind fresh data. EF can now send up to 16 modifications in one command. SPI still executes the statements individually, with an outer rollback scope for the whole save.

Local Ubuntu x64, PG19.0 (`-O1`), .NET 11.0.0 ReadyToRun. Order A B B A A B, with A at `af821f6`. Each [EF count](../tests/efbench/Bench.cs) variant ran in three fresh backends per build with 50 untimed calls after the first. [The write workload](../tests/performance/ef-save.sql) used another three backends per build, one warmup and nine checked batches each. Each batch created one context and saved 16 sets of 16 identity rows. It checked generated keys, amounts and cumulative row counts.

| Workload | Median ms before → after | Managed bytes per warm query or inserted row |
| --- | ---: | ---: |
| First LINQ count | 457.63 → 409.68 | — |
| First compiled count | 404.04 → 412.65 | — |
| 500 warm LINQ counts | 44.75 → 48.13 | 7,162 → 6,538 |
| 500 warm compiled counts | 10.93 → 11.03 | 2,896 → 2,272 |
| 256 inserts with generated keys | 16.58 → 13.10 | 8,019 → 5,971 |

These runs show lower managed allocation. Both warm query medians rose slightly. Warm compiled ranges were 9.18–40.23 → 10.19–11.40 ms. Insert ranges were 10.73–120.59 → 11.11–162.63 ms, with large outliers early in each session. Treat elapsed times as descriptive.

## Scalar result delivery after `63044cc`

A temporary probe on Ubuntu x64, PG19.0 (`-O1`) and .NET 11.0.0 ReadyToRun timed [the positional count](../tests/performance/scalars.sql) at `63044cc`. Three fresh sessions each ran one untimed batch and nine measured batches of 5,000 calls. Median batch averages in µs per call were 0.14 for managed validation and binding, 0.21 entering the subtransaction, 0.21 checking the plan context, 0.06 finding the plan, 6.87 executing it, 0.61 checking the result and releasing the subtransaction, and 0.15 for managed conversion and tuple table cleanup. These intervals include clock reads and scheduling. The managed interval around the entire native call was 8.29 µs and overlaps the native timings.

Even a read-only plan can raise an error partway through execution. C# can catch it and immediately issue more SQL, so the backend needs a rollback point. Changing SPI to read-only mode would also change snapshot visibility. The [write-then-fail case](../tests/robustness.sql) illustrates the additional risk of inferring safety from the SQL prefix. Keep statement recovery and normal snapshots.

For a kept plan with a single pass-by-value output column, a scalar receiver copies the first Datum directly from the executor slot. It counts every delivered row through the usual limit, including DML with `RETURNING`. It decides from the current descriptor on every execution. Wider and pass-by-reference results use the SPI tuple table. The [regressions](../tests/spiplans.sql) cover shape changes, a late error, rollback and the 64-argument cache boundary.

On the same local host, fresh sessions alternated baseline and receiver in order A B B A A B. Each ran the four SPI cases from [warm.sql](../tests/performance/warm.sql) and [scalar-rows.sql](../tests/performance/scalar-rows.sql) in separate backends. Across 27 measured batches per build, 1,000 calls producing 128 rows each took 33.25 → 28.40 ms (ranges 29.56–82.99 → 24.71–46.82). The one-row variant took 14.07 → 13.70 ms. For 5,000 counts the command path took 46.60 → 45.16 ms and positional took 44.21 → 44.88 ms, or 1.16× → 1.17× its PL/pgSQL control. The positional batches ranged from 41.83–185.63 → 39.89–116.97 ms. These local timings do not establish a count improvement.

## One EF context per PL/C# call

[ef-context.sql](../tests/performance/ef-context.sql) compares rebuilding default options with `SpiDb.Configure(new DbContextOptionsBuilder<Store>()).Options` against the shared defaults returned by `SpiDb.Options<Store>()`. Both paths create a fresh context per SQL function call, run the same compiled parameterized count and dispose the context. Each warmed batch calls the function 500 times and must sum to 2,750. The [isolation check](../tests/efcore.sql) verifies that the contexts have separate connections and tracked objects, and a custom no-tracking builder leaves default tracking intact.

Local Ubuntu x64 PG19.0 ReadyToRun. Three fresh backends per runtime each ran one warmup and nine checked rounds alternating the two paths. The medians below cover 27 batches per path. Allocation includes SQL-to-managed dispatch and disposal. This differs from the older 500-query test in a single context.

| Runtime | Median ms, rebuilt → shared | Managed bytes/call, rebuilt → shared | Timing ranges in ms |
| --- | ---: | ---: | --- |
| .NET 11.0.0 | 108.66 → 75.32 | 67,945 → 44,401 | 61.67–526.99 → 38.92–309.14 |
| .NET 10.0.16 | 98.83 → 74.04 | 65,769 → 43,153 | 57.99–397.54 → 35.72–282.80 |

The allocation reduction is about 23 KB per call in this workload. The timing ranges overlap substantially. The default configuration is shared per context type within a backend. Both variants in this comparison create a fresh context. The separate [pool comparison](#context-pooling) uses `SpiDb.Rent<T>()`.

## Paired PG19 results through 333b652

[Run 51197139617](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/51197139617) tested `333b652` first and `118eb4a` second on each runner. Both used the same warm driver, EF fixture and PostgreSQL 19.0, with .NET 11.0.1 or 10.0.16. All four jobs passed the 569 database assertions, 436 xUnit tests and separate EF checks on both builds. [The job medians](phase5-ci.csv) include the PL/pgSQL and SQL controls and the EF workloads. Compare within a row. The two builds used separate clusters, the order was fixed and the candidate also measured three new API variants. Timings are report-only.

### Same function bodies across builds

Median milliseconds for 100,000 rows or 5,000 SPI calls, nine timed rounds. The SPI calls use the disconnected Npgsql command on both builds. Arrows show reference → candidate.

| Runner | Typed pairs | Dynamic records | SPI count | SPI reader |
| --- | ---: | ---: | ---: | ---: |
| Windows .NET 11 | 86.189 → 11.601 | 69.916 → 17.812 | 51.135 → 41.226 | 42.644 → 33.696 |
| Windows .NET 10 | 55.441 → 8.194 | 50.044 → 12.432 | 29.237 → 26.285 | 26.603 → 22.368 |
| Linux .NET 11 | 74.967 → 8.480 | 61.900 → 13.125 | 26.050 → 25.482 | 22.610 → 20.940 |
| Linux .NET 10 | 55.134 → 7.591 | 48.746 → 11.332 | 26.129 → 24.976 | 22.694 → 21.795 |

The two-column table improved by 6.8–8.8× and the dynamic record by 3.9–4.7×. The corresponding PL/pgSQL controls moved by less than 5% either way. Dynamic records saved 384 managed bytes per row. Command readers saved 216 bytes per call, and the EF LINQ and compiled workloads each saved 72 bytes per query. Command count allocations stayed flat. The Windows .NET 11 PL/pgSQL count itself fell from 37.852 to 32.586 ms. The C# / PL/pgSQL count ratio moved from 1.35× to 1.27× there and from 1.26× to 1.27× on Windows .NET 10. This comparison predates [returned scalar queries](#returning-a-scalar-query).

### Opt-in APIs within the candidate

These pairs run in the same backend against the same data. Arrows compare string → span or command → positional values. The final columns divide the opt-in time by that workload's PL/pgSQL control. Text measures 100,000 echoes of 256 ASCII bytes. SPI measures 5,000 calls.

| Runner | Text ms | Count ms | Reader ms | Span / PL | Count / PL | Reader / PL |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Windows .NET 11 | 57.963 → 47.395 | 41.226 → 38.805 | 33.696 → 32.178 | 0.86× | 1.19× | 0.98× |
| Windows .NET 10 | 50.799 → 37.256 | 26.285 → 24.951 | 22.368 → 21.007 | 0.86× | 1.19× | 1.00× |
| Linux .NET 11 | 37.927 → 26.564 | 25.482 → 23.690 | 20.940 → 19.365 | 0.79× | 1.19× | 0.96× |
| Linux .NET 10 | 29.657 → 21.643 | 24.976 → 23.632 | 21.795 → 20.466 | 0.84× | 1.16× | 0.99× |

The span echo measured zero managed bytes per call versus 536 for a string. Positional calls allocated 48 bytes per count and 440 per reader on both runtime majors. They saved 544 bytes per call on .NET 11 and 616 on .NET 10. These entry points require a change to the C# body. EF keeps the command adapter. The differences of a few percent for SPI are sensitive to runner variation. Plain SQL remained faster on these workloads.

## Table functions

The new `pairs` case in [warm.sql](../tests/performance/warm.sql) sums both columns of 100,000 rows `(i, 2 * i)` and checks 15,000,150,000. The C# and PL/pgSQL functions use `RETURNS TABLE`. SQL uses `generate_series`. For a two-column table each managed batch now supplies 128 rows. NULL flags and by-reference values stay valid through the tuplestore copy. [Boundary and spill checks](../tests/batches.sql) include a width that does not divide 256.

Local Ubuntu x64, PG19.0 and .NET 11.0.0 ReadyToRun, order A, B, B, A, A, B with one warmup and nine timed rounds per backend. A was `c08111d`. The median time for C# was 179.01 → 14.02 ms, with ranges of 107.45–425.54 and 12.48–82.58 ms. PL/pgSQL went from 35.48 to 78.92 ms, SQL from 13.10 to 11.92 ms. C# improved in every pair, but the drift in the controls makes the size of the change uncertain. The managed allocation counter remained at 0.0006 bytes per row.

### Dynamic records

The `records` case returns the same two integers as `object[]` from a `SETOF record` function. PL/pgSQL and SQL controls are the same as in `pairs`. The generated handler uses the current caller's record descriptor and checks each non-null value. Common primitive fields use their default mapping directly, avoiding a temporary Npgsql parameter. Explicitly typed parameters remain available for ambiguous types.

Same local method and order, now comparing `00e6cf0` with both changes together. Managed bytes per row fell from 472 to 88, including the user array and boxed values. Across 27 rounds the C# median was 150.71 → 42.14 ms. Ranges of 92.64–402.13 and 17.28–193.60 ms overlap. The controls also varied, with PL/pgSQL at 38.91 → 68.98 ms and SQL at 11.94 → 13.08 ms. Prefer the declared table when the shape is fixed.

## Positional SPI calls

### Starting point

[Paired CI run 51186515635](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/51186515635) measured `47b152b` and then `118eb4a` on each runner. Values below are reference → candidate medians for 5,000 disconnected command calls, nine rounds per build. The reader saved 168 managed bytes per call on all four jobs. Count allocation stayed flat. Windows controls also moved considerably. For example, the .NET 11 PL/pgSQL reader fell from 18.16 to 16.20 ms.

| Runner | Count ms | Count / PL/pgSQL | Reader ms | Reader / PL/pgSQL |
| --- | ---: | ---: | ---: | ---: |
| Windows .NET 11 | 21.99 → 19.36 | 1.22× → 1.21× | 19.38 → 17.35 | 1.07× → 1.07× |
| Windows .NET 10 | 31.98 → 28.37 | 1.24× → 1.22× | 29.45 → 24.52 | 1.11× → 1.02× |
| Linux .NET 11 | 20.08 → 19.50 | 1.32× → 1.25× | 17.26 → 16.50 | 1.12× → 1.08× |
| Linux .NET 10 | 20.17 → 19.40 | 1.32× → 1.27× | 17.87 → 16.40 | 1.14× → 1.07× |

A fresh instrumented build of `47b152b` on local Ubuntu x64, PG19.0 and .NET 11.0.0 measured about 0.10 µs for parameter binding with cancellation, 0.22 µs checking plan settings, 0.06 µs finding the plan and 0.19/0.58 µs entering/leaving the subtransaction. Copying the reader averaged about 0.42 µs per call including 0.10 µs for batched deformation. These are approximate medians of the last five 5,000-call averages. A clock read cost about 0.05 µs. Execution dominated at about 6.7 µs for counts and 4.9 µs for reads. SELECT recovery still needs the subtransaction.

### Binding without creating a command

The [positional overloads](windows-support.md#in-process-sql) accept typed tuples and use the same execution path, plan policy and result conversion. The original `spi_scalar` and `spi_reader` workloads still build a fresh command. Their `_positional` counterparts bind the same values without a command or parameter collection. All four ran together on the same table in each of three new local backends with .NET 11.0.0 ReadyToRun. Each median covers 27 checked [warm batches](../tests/performance/warm.sql) of 5,000 calls.

| Command → positional | PL/C# ms | PL/pgSQL ms | SQL ms | Managed bytes/call |
| --- | ---: | ---: | ---: | ---: |
| Count | 63.74 → 50.55 | 39.97 → 47.39 | 14.26 → 14.00 | 592 → 48 |
| Reader | 50.20 → 46.73 | 37.99 → 37.46 | 14.07 → 13.95 | 1,032 → 488 |

Both operations saved 544 bytes per call. Some rounds exceeded 280 ms and the count direction reversed in one backend. Use the allocation difference as the repeatable result. These timings do not establish a throughput gain or predict the effect on EF, which still uses the command adapter.

### Single-result readers

The reader now holds the first result directly. Only additional results need a list. A second .NET 11.0.0 ReadyToRun comparison used `38b5d2d` as A and this change as B, in order A, B, B, A, A, B on the same host. Each backend ran both reader workloads. Across 27 rounds per build, the command reader went from 1,032 to 984 managed bytes per call, and the positional reader from 488 to 440. Median batch times were 53.21 → 50.85 ms and 49.67 → 43.09 ms with PL/pgSQL controls of 38.15 → 38.40 and 38.47 → 38.23 ms. Individual C# batches ranged from 35 to 108 ms. Treat the 48-byte allocation saving as the reliable change.

### First value of a multi-row statement

[scalar-rows.sql](../tests/performance/scalar-rows.sql) measures a positional disconnected command with two integer parameters and checks a sum of 500,500 for each 1,000-call batch. It alternates a one-row control with 128 returned rows. Both builds still execute the complete statement and enforce the row cap. Only the first row needs to cross into managed code for `ExecuteScalar`.

On the same local PG19.0 and .NET 11.0.0 ReadyToRun setup, `a16316f` and the change ran in order A, B, B, A, A, B with nine timed rounds per backend. At 128 rows, managed allocation dropped from 5,064 to 808 bytes per call. The one-row control stayed at 808. The 128-row timing median increased from 43.79 to 47.91 ms, with ranges of 38.90–92.27 and 29.26–129.53 ms. The one-row control also increased from 14.45 to 18.10 ms. This result supports an allocation saving only.

### Trailing SQL terminators

For the two command-based SPI cases in [warm.sql](../tests/performance/warm.sql), append one semicolon and two spaces after `$1` in each C# SQL string. This used to invoke the compatibility scanner, including construction of a reader for the scalar. The adapter now passes that single statement directly to SPI. A terminator and whitespace are part of the exact plan key.

The local .NET 11.0.0 ReadyToRun builds were `1719c69` (A, same binaries as `74df3b5`) and the terminator change (B). Three pairs in order A, B, B, A, A, B gave medians of 58.90 → 108.92 ms for counts and 54.53 → 105.63 ms for reads. A concurrent build affected early rounds and the PL/pgSQL count also moved from 36.52 to 99.56 ms. Repeating after the builds in order B, A, A, B, B, A gave 50.86 → 51.48 ms and 46.51 → 42.26 ms, with PL/pgSQL at 37.25 → 38.20 and 36.34 → 37.70 ms respectively. No consistent elapsed-time conclusion. In both comparisons, allocation fell from 1,288 to 592 bytes per count and from 1,424 to 984 per read.

## UTF-8 span echo

[The new opt-in mapping](deployment.md#utf-8-text-spans) and the regular string mapping ran in the same backend on the same table, with one warmup and nine checked rounds per backend. Three fresh local Ubuntu x64 PG19.0 backends used .NET 11.0.0 ReadyToRun. Each sample echoes 100,000 256-byte ASCII values and sums their lengths to 25,600,000. Run [scalars.sql](../tests/performance/scalars.sql) before [warm.sql](../tests/performance/warm.sql). Both workloads appear in candidate CI results. Older reference builds only have the string workload.

| Mapping | PL/C# median ms (range) | PL/pgSQL ms | SQL ms | Managed bytes/call |
| --- | ---: | ---: | ---: | ---: |
| String | 59.08 (52.12–206.68) | 53.33 | 14.77 | 536 |
| UTF-8 span | 40.90 (38.85–136.54) | 52.08 | 14.20 | 0 |

The 27-round ranges overlap on this shared machine. The allocation difference was consistent. Both paths reuse the input Datum. Slices and newly generated text still incur output work. This comparison measures a change in the function signature chosen by the author. Existing string functions retain their behavior.

## SPI plan hits after 118eb4a

Local Ubuntu 24.04 x64, PG19.0 built with `-O1`, .NET 11.0.0 ReadyToRun. Both builds used the same server, a fresh backend per run and the two SPI cases from [warm.sql](../tests/performance/warm.sql). Each backend ran one warmup and nine timed rounds with rotating controls and verified sums. Order was A, A, B, B, A, B. A is `118eb4a`. B groups live settings by storage type and checks SQL eligibility only on a miss. Values are medians of 27 batches of 5,000 calls in ms. Timing is report-only.

| Workload | PL/C# A → B | PL/pgSQL A → B | SQL A → B | C# / PL/pgSQL A → B |
| --- | ---: | ---: | ---: | ---: |
| SPI count | 47.77 → 44.36 | 36.39 → 36.36 | 13.59 → 13.61 | 1.31× → 1.22× |
| SPI reader | 41.55 → 39.04 | 36.00 → 35.68 | 13.76 → 13.72 | 1.15× → 1.09× |

C# count rounds ranged from 43.69–67.56 ms before and 42.31–94.09 ms after. Reader ranges were 37.58–67.09 and 35.56–86.58 ms. The ranges overlap. The paired medians suggest a modest improvement on this machine. Managed allocation stayed at 592 and 1,200 bytes per call respectively.

A separate instrumented baseline used monotonic timestamps around native stages and `Stopwatch.GetTimestamp()` in managed code. For the last five count/reader pairs, approximate median batch averages per statement were 0.12 µs in parameter binding including cancellation, 0.36 µs checking the plan context, 0.23 µs scanning SQL and finding the plan, and 0.21/0.58 µs entering/leaving the subtransaction. Buffering the average 5.5-row reader took about 0.99 µs including 0.31 µs in timed tuple deformation. A clock read alone cost about 0.05 µs, **per row** in the deformation probe. These overlapping timings include instrumentation and scheduling noise. They are useful for choosing experiments, not additive cost estimates.

The [recovery test](../tests/robustness.sql) runs a SELECT that writes through a function and then fails. The C# catch block must be able to issue another command immediately and see the earlier state. Keep the subtransaction even on a SELECT plan hit. The [plan tests](../tests/spiplans.sql) also check that changing each kind of tracked setting clears an unrelated kept plan.

### Buffered reads

A second comparison used `bf47d48` as A and batched tuple deformation with one flat managed result buffer as B. Same local setup, order B, A, A, B, A, B. The 5.5-row reader fell from 1,200 to 1,032 managed bytes per call in every run, saving 168 bytes. Count stayed at 592 bytes and now reads a single value, OID and NULL flag in one native call. The full statement still executes with the same row cap.

Wall-clock medians for 5,000 reads went from 62.50 to 45.85 ms, while the PL/pgSQL control went from 58.05 to 36.73 ms. Counts went from 71.46 to 45.54 ms with a 39.54 to 36.61 ms control. Some 5,000-call rounds exceeded 180 ms on this busy host. **No elapsed-time conclusion** from this pair. Compare allocation totals and use the same-runner CI data for throughput.

## Startup and steady state in 0.11

[Paired run 51133258629](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/51133258629) compares `d062446` with `3b3f398`. Within each job both builds used PostgreSQL 19.0 x64, the same runner, [driver](../scripts/benchmark.py) and [EF fixture](../tests/efbench/Bench.cs). The candidate ran first, then the reference on a separate cluster. The jobs used .NET 10.0.16 or 11.0.1 on separate Windows Server 2025 and Ubuntu 24.04 runners. Compare within one row. Medians can drift with machine load, tiering, filesystem caches and run order. [Raw samples](startup-ci.csv) include allocation deltas, control timings and checksums. All four jobs passed the 569 SQL assertions, 436 xUnit tests, separate EF checks, session warmup and cache tests. Timings are report-only.

**Practical choice.** Keep the default ReadyToRun deployment. For short sessions, [authenticated IL caching](warmup.md#reuse-compiled-assemblies-across-backends) cuts repeated compilation. For a connection pool, [prepare a short allowlist](warmup.md#a-pool-hook) once per physical backend. If an EF operation needs to be ready immediately, prime its exact query only when that operation is safe to run. Pool warmup moves work to setup. Include that cost if clients wait for a new connection.

### First scalar call

Milliseconds, median of three fresh backends per variant. The Before and Default columns measure the full first statement in the default deployment. Cache timings include CLR startup, verification, loading and execution on a prepopulated cache. The SQL and login variants use no disk cache. Each shows the earlier work separately from the first `bench_scalar(41)` statement, checked to return 42.

| Runner / runtime | Before | Default | Cache hit | SQL setup | After SQL | Login with preload | After login |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Windows / .NET 11 | 337.70 | 330.86 | 75.60 | 330.81 | 0.83 | 326.44 | 0.76 |
| Windows / .NET 10 | 686.66 | 682.90 | 143.85 | 681.05 | 1.10 | 678.51 | 1.15 |
| Linux / .NET 11 | 371.75 | 368.61 | 56.76 | 368.91 | 0.92 | 364.84 | 0.81 |
| Linux / .NET 10 | 526.63 | 510.86 | 83.32 | 508.76 | 1.03 | 500.83 | 0.95 |

SQL setup times `pldotnet.plcsharp_warmup` as its own statement. Login measures server backend start through receipt of the first client command, including authentication and client delay. A separate statement then measures the scalar. The setup columns measure different intervals. Cache population takes place in another backend. Only the login column includes connecting. Intervals use separate medians.

### First EF query

Each fresh backend creates and populates a ten-row temporary table before timing. The measured SQL statement calls `bench_first(1)` in an installed DLL, constructs a new context and returns 10 via a static parameterized `EF.CompileQuery`. Default timings include starting CoreCLR, loading that DLL, compiling its wrapper, model building and query execution. The older `ef_first` timer starts inside the DLL and excludes host and wrapper costs.

| Runner / runtime | Before | Default | Cache hit | After SQL warmup | After model | After priming query |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Windows / .NET 11 | 508.65 | 512.01 | 248.73 | 170.77 | 66.39 | 10.02 |
| Windows / .NET 10 | 1027.76 | 1053.62 | 488.83 | 329.19 | 139.27 | 24.63 |
| Linux / .NET 11 | 572.27 | 579.61 | 254.56 | 189.59 | 75.26 | 12.55 |
| Linux / .NET 10 | 796.64 | 769.27 | 343.70 | 237.51 | 100.09 | 15.41 |

The following setup milliseconds precede the last three variants above. The SQL hook prepares only the wrapper. The model case calls `bench_first(0)` to access `db.Model`. The query case calls `bench_first(2)` and checks for nine matches. Priming runs the application's code and reads data. Generic warmup never calls the application. The three setup variants run independently without disk reuse. No DbContext is retained between calls.

| Runner / runtime | SQL setup | Model setup | Query setup |
| --- | ---: | ---: | ---: |
| Windows / .NET 11 | 356.23 | 487.44 | 513.85 |
| Windows / .NET 10 | 733.43 | 947.38 | 1047.21 |
| Linux / .NET 11 | 401.56 | 524.66 | 599.99 |
| Linux / .NET 10 | 543.19 | 696.55 | 786.03 |

### Warm throughput

Each row reports batch milliseconds for 100,000 scalar calls or SRF rows, or 5,000 SPI operations. Ratios are PL/C# time divided by PL/pgSQL time in that build. The last column is the change in the PL/C# median. Each median uses nine timed rounds after a full warmup.

| Runner / runtime | Workload | C# before | C# after | PL/pgSQL before | PL/pgSQL after | Ratio before → after | C# change |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Windows / .NET 11 | Integer | 25.91 | 24.49 | 28.17 | 27.82 | 0.92× → 0.88× | -5.5% |
| Windows / .NET 11 | SRF | 14.56 | 6.15 | 5.80 | 6.22 | 2.51× → 0.99× | -57.8% |
| Windows / .NET 11 | SPI count | 60.15 | 19.98 | 18.06 | 15.73 | 3.33× → 1.27× | -66.8% |
| Windows / .NET 11 | SPI reader | 50.33 | 17.62 | 18.10 | 16.16 | 2.78× → 1.09× | -65.0% |
| Windows / .NET 11 | Text | 41.38 | 35.01 | 29.63 | 28.55 | 1.40× → 1.23× | -15.4% |
| Windows / .NET 10 | Integer | 45.56 | 45.08 | 55.10 | 53.48 | 0.83× → 0.84× | -1.1% |
| Windows / .NET 10 | SRF | 28.97 | 9.63 | 10.01 | 9.98 | 2.89× → 0.96× | -66.7% |
| Windows / .NET 10 | SPI count | 248.96 | 47.05 | 38.90 | 33.11 | 6.40× → 1.42× | -81.1% |
| Windows / .NET 10 | SPI reader | 170.87 | 38.95 | 38.86 | 34.01 | 4.40× → 1.15× | -77.2% |
| Windows / .NET 10 | Text | 76.31 | 62.23 | 55.51 | 56.37 | 1.37× → 1.10× | -18.5% |
| Linux / .NET 11 | Integer | 18.84 | 18.12 | 23.12 | 23.57 | 0.82× → 0.77× | -3.8% |
| Linux / .NET 11 | SRF | 16.25 | 5.01 | 4.67 | 4.63 | 3.48× → 1.08× | -69.2% |
| Linux / .NET 11 | SPI count | 53.11 | 19.06 | 14.61 | 14.97 | 3.64× → 1.27× | -64.1% |
| Linux / .NET 11 | SPI reader | 41.44 | 16.43 | 14.28 | 14.64 | 2.90× → 1.12× | -60.4% |
| Linux / .NET 11 | Text | 35.04 | 29.34 | 24.92 | 25.27 | 1.41× → 1.16× | -16.3% |
| Linux / .NET 10 | Integer | 25.86 | 23.76 | 32.02 | 31.12 | 0.81× → 0.76× | -8.1% |
| Linux / .NET 10 | SRF | 23.51 | 6.20 | 6.13 | 6.10 | 3.83× → 1.02× | -73.6% |
| Linux / .NET 10 | SPI count | 75.49 | 25.45 | 19.91 | 19.53 | 3.79× → 1.30× | -66.3% |
| Linux / .NET 10 | SPI reader | 57.52 | 22.88 | 19.60 | 19.66 | 2.93× → 1.16× | -60.2% |
| Linux / .NET 10 | Text | 47.69 | 36.57 | 33.61 | 32.85 | 1.42× → 1.11× | -23.3% |

There is clear runner variation. For example, the Windows .NET 11 SQL-only count fell from 8.83 to 6.88 ms and its PL/pgSQL control fell 12.9%. The Windows .NET 10 baseline SPI count was particularly slow and its SQL-only control fell 20.3%. On Linux .NET 10 the SQL-only count changed by just 0.2%, while the PL/C# count fell 66.3%. The control changes limit how much of the raw elapsed-time difference can be attributed to the implementation. Treat ratios around one as close results.

* Kept SPI plans reduce repeated parsing and planning. Positional single-value results also avoid a buffered reader, saving 312 managed bytes per count. Command creation and a recovery subtransaction still cost time. Reader allocations are unchanged. On local Linux .NET 11, with a three-entry limit, the count of matching `CachedPlanSource` rows in `pg_backend_memory_contexts` was three after 1,000 distinct SELECTs and three after 10,000 more. It fell to zero after disabling the cache and executing the next SPI command. See [bounded plan tests](../tests/spiplans.sql).
* PostgreSQL prefers a tuplestore for the measured FROM invocation. Batches carry up to 256 values and NULL flags through one managed call. This result does not cover composite sets or the lazy select-list path.
* An unchanged text result reuses the original PostgreSQL Datum. Changed strings encode directly into PostgreSQL memory. The 256-byte echo still allocates 536 managed bytes per call because the C# input is a UTF-16 string. Different text operations can give different results.

The same plan cache benefits the existing EF batch of 500 queries in one context. The table reports milliseconds after the first query and 50 untimed queries.

| Runner / runtime | Compiled before | Compiled after | LINQ before | LINQ after |
| --- | ---: | ---: | ---: | ---: |
| Windows / .NET 11 | 8.70 | 4.23 | 25.80 | 15.70 |
| Windows / .NET 10 | 54.80 | 23.36 | 111.78 | 79.07 |
| Linux / .NET 11 | 10.00 | 5.61 | 26.98 | 18.88 |
| Linux / .NET 10 | 13.69 | 7.35 | 39.03 | 24.11 |

### Why the preload boundary matters

* On Linux PG19 with .NET 11.0.0, a baseline `LOAD 'pldotnet'` produced six threads in one backend. `ps -T` showed the backend plus EventPipe, DebugPipe, Debugger, Finalizer and Tiered JIT. A [forked child](https://man7.org/linux/man-pages/man2/fork.2.html) inherits lock state but only the calling thread. Starting this CLR in a forking postmaster would strand thread-dependent state. With shared preload in 0.11 the postmaster had one thread, the settings were visible and a backend computed 42. On Windows [PostgreSQL reloads shared libraries in each process](https://www.postgresql.org/docs/19/runtime-config-client.html#RUNTIME-CONFIG-CLIENT-PRELOAD).
* PG19's `InitPostgres` in `src/backend/utils/init/postinit.c` runs session and local preload after role settings and search path initialization, inside the startup transaction. Both worked in the Linux probe with an administrator-installed plugin link for local preload. The [login test](../tests/warmup.sql) verifies that missing or malformed functions leave the good entries usable. With `PLDOTNET_RUNTIME=invalid`, session preload warned, ordinary SQL returned 42, an actual C# call failed, and ordinary SQL still returned 43.
* A worker cannot share managed heaps, delegates, EF models or JIT state with client backends. Reusable, authenticated IL can be seeded from an ordinary SQL session. A persistent worker would add process and lifecycle costs.
* For the installed user DLL probe, Linux x64 .NET 11.0.0 Crossgen2 compiled the Release EfBench DLL against the framework and deployed engine dependencies. The image grew from 8,704 to 14,336 bytes. With `DOTNET_JitDisasm=Bench.Store:OnModelCreating` both variants returned 10 and both JIT logs showed a 154-byte FullOpts compilation of that method. [Collectible load contexts ignore ReadyToRun code](https://learn.microsoft.com/en-us/dotnet/standard/assembly/unloadability#limitations). Keep the engine's precompiled images and the existing collectible policy for SQL functions.

### Tiering on Linux

The same .NET 11.0.0 ReadyToRun engine ran three rounds, rotating the order of settings and restarting the PG19 server for each setting. Every measurement used a fresh backend. The first three columns use the SQL boundaries above. [The hot probe](../tests/tiering.sql) warms 100,000 calls, waits 500 ms and sums 500,000 calls to 125,000,750,000. See [all nine samples](startup-tiering-linux.csv). These local times use a different machine from CI.

| Server environment | Scalar ms | Cached scalar ms | EF ms | Hot 500k ms |
| --- | ---: | ---: | ---: | ---: |
| Defaults | 925.46 | 141.22 | 1,302.97 | 214.97 |
| `DOTNET_TC_QuickJit=0` | 1,267.43 | 145.76 | 1,843.00 | 231.18 |
| `DOTNET_TieredCompilation=0` | 1,298.01 | 154.55 | 1,988.55 | 252.21 |

Keep [runtime defaults](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/compilation). Neither override improved median startup here. Three samples under variable load give limited evidence about long-running workloads.

## Previous comparison against 35837ce

[PG19 comparison run 51081726036](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/51081726036) measured the revised engine (`ce00e02`) and the original engine with the benchmark harness (`35837ce`) on the same runner within each job. The four jobs used separate shared runners, PostgreSQL 19.0 x64, .NET 10.0.16 or 11.0.1, and Release builds. In this run the engine used ReadyToRun for all warm measurements. All four jobs passed 569 SQL regression checks, the separate EF assertions and 436 xUnit tests. The [round samples and medians](benchmarks-ci.csv) include both revisions, the SQL controls and whole-batch managed byte deltas. Empty cells indicate unmeasured counters or unused rounds.

**These are CI-runner observations.** Job placement, load, filesystem caches, tiering and garbage collection vary. In each job the revised build ran first, then the reference in a separate installation with a new cluster. This controls machine selection but leaves order effects. Small differences can reverse. Do not rank runtimes by comparing jobs or use these numbers as production budgets.

### Windows CI comparison

Windows Server 2025 medians cover 100,000 scalar calls or SRF rows, or 5,000 SPI calls. Ratios divide the PL/C# batch time by the reference time. Below 1 favors C#, above 1 favors the reference. The SQL floor uses no user function.

| .NET | Workload | PL/C# ms | PL/pgSQL ms | SQL ms | C# / PL/pgSQL | C# / SQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 10 | No arguments | 32.14 | 35.45 | 18.38 | 0.91× | 1.75× |
| 10 | Strict integer | 33.30 | 39.15 | 19.37 | 0.85× | 1.72× |
| 10 | Half NULL | 33.76 | 39.29 | 19.88 | 0.86× | 1.70× |
| 10 | 256-byte text | 53.16 | 40.07 | 19.85 | 1.33× | 2.68× |
| 10 | SRF rows | 20.37 | 8.11 | 7.48 | 2.51× | 2.72× |
| 10 | SPI count | 95.71 | 22.86 | 10.16 | 4.19× | 9.42× |
| 10 | SPI reader | 68.86 | 23.57 | 10.39 | 2.92× | 6.63× |
| 11 | No arguments | 22.92 | 25.25 | 14.71 | 0.91× | 1.56× |
| 11 | Strict integer | 24.85 | 27.66 | 15.44 | 0.90× | 1.61× |
| 11 | Half NULL | 24.59 | 28.15 | 15.42 | 0.87× | 1.59× |
| 11 | 256-byte text | 39.56 | 28.17 | 15.94 | 1.40× | 2.48× |
| 11 | SRF rows | 13.82 | 5.90 | 5.53 | 2.34× | 2.50× |
| 11 | SPI count | 50.96 | 15.00 | 6.63 | 3.40× | 7.69× |
| 11 | SPI reader | 40.55 | 15.41 | 6.71 | 2.63× | 6.05× |

The revised C# functions took 9–15% less time than PL/pgSQL for dispatch, strict integers and nullable integers. The ranking reversed for text, sets and database access. PL/C# took 1.33–1.40 times the PL/pgSQL time for text, 2.34–2.51 times for sets, 3.40–4.19 times for counts and 2.63–2.92 times for reading rows. Plain SQL had the shortest median in every Windows comparison. For a query that can be expressed directly in SQL, crossing the language boundary per row was expensive.

### Windows startup and EF Core

All times are medians in milliseconds over three fresh backends per case. Cold start includes loading the CLR and compiling an integer function. First EF query time starts inside the loaded DLL. The last two columns cover 500 warm queries in one context.

| .NET | Cold IL | Cold R2R | First LINQ | First compiled | 500 LINQ | 500 compiled |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | 1074.67 | 527.82 | 233.42 | 237.63 | 78.53 | 26.58 |
| 11 | 679.88 | 322.52 | 159.58 | 175.48 | 22.84 | 7.50 |

ReadyToRun reduced median cold time by 51% on this .NET 10 job and 53% on the .NET 11 job compared with IL. Both first compiled queries took longer than first LINQ queries, but the repeated compiled counts took about one third of the LINQ time. The two runtime jobs ran on different machines. For example, the same unchanged reference engine took 534.64 ms for the .NET 11 ReadyToRun cold call in [the earlier baseline run](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/51078663759) and 316.08 ms in the comparison job.

### Windows before and after

The arrows show the baseline followed by the revised build. A single value in a B/op column means the two medians were equal. Timings are per batch. Bytes are per operation, rounded to the nearest byte except for the SRF iterator, which allocated 48 bytes for the whole set.

| Workload | .NET 10 ms | .NET 11 ms | .NET 10 B/op | .NET 11 B/op |
| --- | ---: | ---: | ---: | ---: |
| No arguments | 38.14 → 32.14 | 28.06 → 22.92 | 0 | 0 |
| Strict integer | 40.18 → 33.30 | 29.84 → 24.85 | 0 | 0 |
| Half NULL | 40.44 → 33.76 | 30.74 → 24.59 | 0 | 0 |
| 256-byte text | 59.82 → 53.16 | 45.27 → 39.56 | 536 | 536 |
| SRF rows | 26.40 → 20.37 | 17.86 → 13.82 | 0.00048 | 0.00048 |
| SPI count | 108.36 → 95.71 | 58.23 → 50.96 | 1,776 → 976 | 1,704 → 904 |
| SPI reader | 80.80 → 68.86 | 47.51 → 40.55 | 2,056 → 1,272 | 1,984 → 1,200 |
| 500 LINQ | 82.41 → 78.53 | 25.75 → 22.84 | 8,010 → 7,426 | 7,818 → 7,234 |
| 500 compiled | 29.95 → 26.58 | 8.45 → 7.50 | 3,640 → 3,056 | 3,552 → 2,968 |

- The [native handler](../src/pldotnet_main.c) keeps the declaration, short input vectors and one output slot in the call frame. It only builds SRF arguments for the first invocation. Catalog identity checks still run on each call. Larger inputs and wider results retain PostgreSQL-managed storage.
- The [SPI adapter](../dotnet_src/TypeHandlers/Spi.cs) uses source-generated interop with bounded spans and reuses column-name slots after copying their contents. It builds one list for the buffered reader and skips rewriting single positional commands. Named and multi-statement SQL still use the parser. The row cap, cancellation, parameter binding, error rollback and eager copying of results remain in place.

Strict integer batch time dropped 17.1% on .NET 10 and 16.7% on .NET 11. SRF time dropped 22.8% and 22.6%. On both targets the adapter saved 800 managed bytes per count, 784 per reader call and 584 per warm EF query for both shapes. The measured SPI times fell 12–15%, but the corresponding PL/pgSQL controls also fell 10–11% and SQL controls fell 21–22%. These runs cannot attribute the whole timing difference to the adapter. Cold ReadyToRun time actually rose 4.4% and 2.0% against the reference.

These are combined build changes. The allocation deltas are more repeatable than timing differences. The short text echo still constructs a managed string. The build keeps default tiering, ReadyToRun packaging and the existing delegate cache. These builds prepared each statement separately. Version 0.11 introduced [bounded SPI plan reuse](deployment.md#spi-plan-reuse) with [invalidation tests](../tests/spiplans.sql). The public mutable type dictionaries retain their API. Replacing them with frozen collections would change that contract.

### Linux CI comparison

Ubuntu 24.04 uses the same workloads, units, ratios and timing boundaries as Windows. The earlier local Linux experiments below used different versions and workloads.

| .NET | Workload | PL/C# ms | PL/pgSQL ms | SQL ms | C# / PL/pgSQL | C# / SQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 10 | No arguments | 23.80 | 29.49 | 8.88 | 0.81× | 2.68× |
| 10 | Strict integer | 26.60 | 33.30 | 9.71 | 0.80× | 2.74× |
| 10 | Half NULL | 25.39 | 32.95 | 9.94 | 0.77× | 2.56× |
| 10 | 256-byte text | 47.49 | 35.56 | 10.55 | 1.34× | 4.50× |
| 10 | SRF rows | 24.06 | 6.34 | 6.07 | 3.79× | 3.96× |
| 10 | SPI count | 74.76 | 20.36 | 6.30 | 3.67× | 11.87× |
| 10 | SPI reader | 57.35 | 20.40 | 6.45 | 2.81× | 8.89× |
| 11 | No arguments | 23.71 | 29.66 | 9.17 | 0.80× | 2.59× |
| 11 | Strict integer | 26.40 | 33.28 | 9.89 | 0.79× | 2.67× |
| 11 | Half NULL | 25.54 | 32.58 | 10.15 | 0.78× | 2.52× |
| 11 | 256-byte text | 46.37 | 35.00 | 10.86 | 1.32× | 4.27× |
| 11 | SRF rows | 23.51 | 6.26 | 6.02 | 3.76× | 3.91× |
| 11 | SPI count | 73.92 | 20.39 | 6.23 | 3.63× | 11.86× |
| 11 | SPI reader | 56.66 | 20.00 | 6.29 | 2.83× | 9.01× |

| .NET | Cold IL | Cold R2R | First LINQ | First compiled | 500 LINQ | 500 compiled |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | 1202.59 | 547.64 | 257.86 | 262.89 | 39.59 | 14.65 |
| 11 | 1178.17 | 512.93 | 243.20 | 249.62 | 38.86 | 13.91 |

On these Linux jobs, plain SQL also had the lowest median for every warm workload. C# beat PL/pgSQL for dispatch and integer workloads but took 3.76–3.79 times as long to produce the set. Relative to the original engine, strict integer time fell about 28% and SPI batch times fell 1.5–4.5%. The managed savings per SPI call and EF query matched Windows. Warm EF times changed by less than 1% in either direction. Fewer allocations do not guarantee a proportional throughput improvement.

## How to reproduce the CI measurements

Run the [Windows or Linux CI script](windows-support.md) from a clean checkout with the requested runtime. The package is built before any fixtures are installed. After regression and client tests, [benchmark.py](../scripts/benchmark.py) creates a separate `pldotnet_bench` database, installs `pldotnet` and checks the actual .NET major. Use only a disposable installation with no other clients. The script temporarily swaps the selected managed directory between fresh connections and installs a test assembly. If the build and server accounts differ, ensure the backend can read both publishes.

Each `pg19-<runner>-net<major>` artifact contains `benchmarks.json` with the environment, round samples, checksums, medians, operations per second and elapsed-time ratios, plus `benchmarks.md` and logs. The job summary repeats the table. Archive the results before the 14-day artifact expiry.

The current workflow pins the reference to `54d713a` and copies the same warm SQL workloads to both builds. To run both revisions, select `compare` on manual dispatch or include `[bench-compare]` in the tip commit message on this branch. This also saves `reference.json` and `comparison.md`. Recreate the comparison from the extracted files with `python scripts/compare-benchmarks.py reference.json benchmarks.json`. Incorrect answers, failed builds and missing dependencies fail verification. There is no speed or allocation threshold.

- **Warm calls.** [warm.sql](../tests/performance/warm.sql) runs all three variants on the same data in one transaction and backend per build. PostgreSQL JIT and parallel query are off. Each variant runs a full untimed batch. After a 500 ms pause, nine rounds rotate which variant runs first. Server-side `clock_timestamp()` brackets one aggregate per batch, including planning, scanning and aggregation. There is no client round trip per call. Every batch, including warmup, must return its expected checksum. All functions use the default volatility.
- **Scalars.** The dispatch control returns 1 with no input. The strict integer adds 1. Text echoes 256 ASCII characters per row and SQL sums the byte lengths. The non-strict integer adds 1 with alternating NULL inputs and SQL maps NULL results to −1. The SQL expressions read the same 100,000-row temporary table. They avoid the language call and can exploit PostgreSQL's own representation of text.
- **Sets.** A single invocation produces integers 1 through 100,000 via C# `yield return` or PL/pgSQL `RETURN NEXT`. Each result is summed, as is the SQL `generate_series` control. Throughput counts output rows.
- **SPI.** Each batch issues 5,000 parameterized counts or reads and sums matching rows. The temporary table contains amounts 1 through 10 and the minimum cycles through all ten values. The original C# workloads use a fresh disconnected command with a positional integer parameter. Their `_positional` variants use typed tuples. The `spi_scalar_query` variant appears when the build defines `bench_query_count`. It runs the final statement after C# returns and binds the original SQL arguments. PL/pgSQL uses static SQL with a variable, including a row loop for the reader. PostgreSQL can reuse a plan there. Since 0.11 the engine reuses [bounded SPI plans](deployment.md#spi-plan-reuse) and keeps a subtransaction per statement executed from inside C#. Older revisions use `SPI_execute_with_args` for each call. Plain SQL uses correlated subqueries with the same filter and computes the reader sum in SQL. It is a reference for the result, without the cost of delivering individual rows to user code.
- **Additional SPI and EF workloads.** The driver runs [scalar-rows.sql](../tests/performance/scalar-rows.sql) and [ef-context.sql](../tests/performance/ef-context.sql) in fresh backends after the main warm workloads. Both alternate variants over one warmup and nine measured rounds. `spi_first` reports 1,000 scalar calls with one or 128 rows returned per command. `ef_context` reports 500 separate invocations of a compiled query, each with its own context. `rebuild` explicitly constructs a new builder. `defaults` calls `SpiDb.Options<T>()`. This builds new options on the historical `118eb4a` reference and uses shared defaults on `63044cc` and later. The `ef_pool` pair alternates fresh and rented contexts with the same compiled count. The driver runs [ef-save.sql](../tests/performance/ef-save.sql) in separate backends for 256 tracked inserts alone (`identity`) and with 16 compiled reads (`interleaved`), each after a full untimed batch. [The integer projection](../tests/performance/ef-reader.sql) checks 100 compiled queries of 256 rows each per round.
- **Allocations.** The [same counter](../tests/performance/scalars.sql) as [allocations.sql](../tests/allocations.sql) runs just outside the warm timers. Divide the delta of `GC.GetAllocatedBytesForCurrentThread()` by operations. EF samples the same counter inside its DLL. These values include measurement overhead and exclude native memory, other threads and retained size. A displayed zero describes the observed counter delta.
- **Cold calls.** Three pairs alternate R2R-first and IL-first order, starting with R2R. The server measures from statement receipt to evaluation of the materialized result of `bench_scalar(41)`, verified as 42. This includes CLR initialization, first compilation of an existing SQL function and execution. It excludes connection setup. Both builds are framework-dependent Release publishes. Only the extension publish changes, with framework and tiering settings left at their defaults. Filesystem caches are left warm.
- **EF Core.** [EfBench](../tests/efbench) runs three paired trials of runtime-model LINQ and a static `EF.CompileQuery` delegate, reversing order between pairs and using a fresh backend for each variant. The stopwatch starts in the prebuilt method before constructing the context. The first count must return 10. CLR startup, compiling the wrapper and creating the table are outside this timer. After 50 additional checked queries, 500 counts in the same context must sum to 2,750. These in-method timings exclude repeated SQL-to-C# dispatch.

## What the earlier local profiles showed

Local diagnostics on Linux x64, PostgreSQL 19.0 and .NET 11.0.0 used a temporary instrumented baseline build. Monotonic clock reads bracketed SPI connection and finish, catalog and declaration lookup, result and input setup, and the delegate through return. For strict integers the respective medians were about 134, 162, 93 and 268 ns per call. The last interval was 639 ns for the 256-byte text echo. These are medians of 5,000-call batch averages after dropping the first batch of each workload. They include probe overhead and scheduling. The delegate interval includes Datum conversion and cleanup. The text difference also includes constructing a managed string and encoding the result. It does not isolate transcoding alone.

A separate timer around the native `pldotnet_SPIExecute` call accounted for about 29 of 33 µs for a count and 20 of 26 µs for a reader in this probe. It includes PostgreSQL planning, execution and the error-recovery subtransaction. The remainder includes managed command creation, marshalling and materialization.

An EF probe accumulated that same native interval for the 500 timed EF calls in each of three fresh sessions per shape. The medians were 22.45 ms inside SPI and 68.49 ms overall for LINQ, versus 13.01 ms inside SPI and 20.29 ms overall for the compiled query. Each of those six first counts spent under 1 ms inside the native execute wrapper. EF setup, translation and managed adapter work are outside that wrapper. Neither instrumentation nor these local numbers are part of the CI timing loop.

To isolate the native change, three pairs of fresh Linux backends ran the same warm SQL against the same baseline .NET 11.0.0 ReadyToRun publish, reversing build order between pairs. Across [27 timed batches per build](handler-linux.csv), median elapsed time for 100,000 strict integer calls fell from 50.233 to 41.290 ms, nullable calls from 50.567 to 41.264 ms and SRF rows from 44.999 to 35.087 ms. One pair went the other way for strict integers (50.96 to 66.86 ms). Treat these as local development evidence only.

## Earlier local Linux experiments

Unless noted, these historical samples are from a shared Linux x64 host running PostgreSQL 19.0, .NET SDK 11.0.100 and Release builds. They describe the indicated workload and version only.

### Managed allocations

[allocations.sql](../tests/allocations.sql) warms 5,000 calls, then measures 20,000 calls each with `GC.GetAllocatedBytesForCurrentThread`. The comparison used the same local .NET 11.0.0 runtime, fresh backends and IL builds of `windows-support` (`4b4d6ed`) and the changes through `1e49965`.

| Workload | Before, bytes/call | After, bytes/call | SQL sum in both runs |
| --- | ---: | ---: | ---: |
| Strict integer plus one | 176.0084 | 0.0032 | 200,030,000 |
| Return 256 ASCII characters | 992.0052 | 536.0000 | 5,120,000 |

The new handlers borrow argument spans and null flags. Short UTF-8 conversions use stack storage and larger writes rent a cleared buffer. The engine also reuses metadata references, caches templates and compiles the inline method and its handler together. The measurement includes the counter calls. It excludes native allocations and other threads. It does not isolate any individual change or measure throughput.

### ReadyToRun startup

At `4431e67`, publish with `dotnet publish dotnet_src/PlDotNET.csproj -c Release -f net11.0 -r linux-x64 --no-self-contained -p:PublishReadyToRun=true` and repeat with `false` in separate directories. Test with .NET 11.0.0 and an existing `cold(i int)` function whose strict body is `return i + 1;`. Alternate deployments between fresh psql connections. Run `psql -XAt -v ON_ERROR_STOP=1 -c '\timing' -c 'SELECT cold(41)'`. Each call returned 42. This times the SQL statement including CLR startup and first C# compilation, with no attempt to flush filesystem caches.

| Managed image | Five timings in ms | Median ms | Directory bytes, `du -sb` |
| --- | --- | ---: | ---: |
| IL | 2052.980, 2156.583, 2323.362, 2108.983, 2136.126 | 2136.126 | 25,049,811 |
| ReadyToRun | 903.135, 925.328, 1198.142, 945.721, 911.067 | 925.328 | 55,378,627 |

Both packaging paths now select ReadyToRun by default. The [build guide](windows-support.md) documents how to opt out. The timing comparison predates later compiler changes. The newer CI comparison above covers Windows and both runtime majors with a different timing boundary. During a separate deployment experiment, resolving the native import relative to a symlinked managed directory aborted a test backend. `c96e428` passes the module path explicitly. The symlink case subsequently passed scalar and EF tests on Linux. Keep deployed paths under administrator control.

### Compiled models and queries

At `490dc29` the [benchmark function](../tests/efbench) used one entity and ten rows in a PostgreSQL temporary table. It measured from entry in a prebuilt DLL to the first successful count, then 500 parameterized counts in the same context. The first interval excludes loading the CLR, launching psql and compiling the function wrapper. Every repetition returned 10 for the initial count and 2,750 for the sum of 500 counts. These are medians of three fresh backend sessions per case on IL builds, with EF 10.0.16 or 11.0.1. See the [24 raw samples](efbench-linux.csv). There was substantial host variation, including a 3,520 ms first query.

| Runtime | Model | Query | First ms | Next 500 ms |
| --- | --- | --- | ---: | ---: |
| 10.0.16 | Runtime | LINQ | 1082.17 | 68.68 |
| 10.0.16 | Runtime | Compiled | 1193.28 | 24.06 |
| 10.0.16 | Generated | LINQ | 799.01 | 81.02 |
| 10.0.16 | Generated | Compiled | 749.01 | 23.54 |
| 11.0.0 | Runtime | LINQ | 1239.33 | 92.41 |
| 11.0.0 | Runtime | Compiled | 1139.36 | 23.23 |
| 11.0.0 | Generated | LINQ | 834.75 | 78.09 |
| 11.0.0 | Generated | Compiled | 1082.57 | 23.80 |

Use static `EF.CompileQuery` delegates for frequently repeated, stable query shapes. For a stable prebuilt context, opt into generated models after measuring. An arbitrary inline function can define a new context, so there is no universal precompiled model. Performance effects vary and cannot simply be added together.

To reproduce these historical intervals, use the fixture at `490dc29`. The current fixture adds 50 untimed queries before the measured batch and also reports allocated bytes. In an isolated, administrator-controlled test installation, start with a clean generated output directory. Set `tfm` to the backend's target and `ef` to the corresponding EF version. Run from the repository root with the PostgreSQL connection environment set. Use separate tool directories and model output per target.

```sh
tfm=net11.0
ef=11.0.1
# For .NET 10 use tfm=net10.0 and ef=10.0.16
tools="$(mktemp -d)"
dotnet tool install --tool-path "$tools" dotnet-ef --version "$ef"
dotnet build tests/efbench -c Release -f "$tfm"
dest="$(pg_config --pkglibdir)/pldotnet-managed/$tfm/assemblies"
run_bench() {
    install -D -m 644 "tests/efbench/bin/Release/$tfm/EfBench.dll" "$dest/EfBench.dll"
    for compiled in false true; do
        psql -X -Atq -v compiled="$compiled" -f tests/efbench/measure.sql
    done
}
run_bench
"$tools/dotnet-ef" dbcontext optimize --project tests/efbench -c Store \
    --framework "$tfm" --configuration Release --no-build \
    -o "obj/$tfm/Compiled" --namespace Bench.Compiled
dotnet build tests/efbench -c Release -f "$tfm" --no-restore -p:CompiledModel=true
run_bench
```

Repeat for three pairs of builds, or keep the two DLLs separate and alternate them. Disconnect each test backend before replacing its DLL. Never install these fixtures on a production server.

### Tiering and PGO

[The tiering probe](../tests/tiering.sql) warms 100,000 scalar calls, pauses for 500 ms and times 500,000 calls. Each result was 125,000,750,000. The ReadyToRun build used .NET 11.0.0, PostgreSQL 19 and a fresh server for each environment setting. Three rounds alternated default, PGO off and tiering off.

| Server environment | Three timings in ms |
| --- | --- |
| Runtime defaults | 758.827, 450.934, 544.864 |
| `DOTNET_TieredPGO=0` | 274.293, 416.020, 1011.188 |
| `DOTNET_TieredCompilation=0` | 499.845, 744.738, 724.511 |

The ranges overlap. This small test under variable system load does not establish a consistent advantage for overriding [the runtime defaults](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/compilation). Keep them for both targets and repeat with a representative mixed workload before tuning.

### Trimming and NativeAOT

- The .NET 11 framework-dependent publish at `4431e67` with `-r linux-x64 --no-self-contained -p:PublishTrimmed=true` failed with `NETSDK1102`. Analysis also produced `IL2026` for reflection and dynamic assembly loading. A self-contained trimmed distribution was not qualified. Preserve metadata for Roslyn and EF.
- The Linux x64 .NET 10.0.16 spike isolated one required engine operation in a console application. In a JIT build the following loaded `PlDotNET.Common` with dynamic code supported. With `dotnet publish -c Release -r linux-x64 -p:PublishAot=true -p:RuntimeFrameworkVersion=10.0.16` the binary reported `False` and threw `PlatformNotSupportedException` at the dynamic load. This is a feasibility test of the required loading path. See [Native AOT limitations](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/).

```csharp
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

Console.WriteLine(RuntimeFeature.IsDynamicCodeSupported);
using var image = File.OpenRead(args[0]);
Console.WriteLine(new AssemblyLoadContext("probe", isCollectible: true)
    .LoadFromStream(image).FullName);
```

Keep CoreCLR and runtime compilation for user functions. A separate AOT design limited to precompiled functions would change the programming model.

## Earlier Windows and Linux resource and validation results

[resources.sql](../tests/resources.sql) calls a parameterized SPI scalar 10,000 times in one backend. It checks a sum of 500,500 per 1,000 calls and records the PID, working set, handle count, managed heap and cumulative allocations. The initial sample follows one warm-up call. Windows values come from [run 50897657094](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/50897657094). Linux values come from the local Release run at `ed70ff4`.

| Runtime | Initial working set, bytes | After 10,000 | Handles before → after |
| --- | ---: | ---: | ---: |
| Windows 10.0.16 | 140,505,088 | 148,652,032 | 714 → 714 |
| Windows 11.0.1 | 145,559,552 | 152,875,008 | 707 → 708 |
| Linux 10.0.16 | 168,734,720 | 177,991,680 | 94 → 94 |
| Linux 11.0.0 | 171,839,488 | 179,789,824 | 86 → 86 |

These samples include JIT, caches and garbage collection. They do not establish leak freedom or safe production thresholds. The local SQL drivers each reported `569 | 569` and passed the separate EF, cancellation, grant and resource assertions. A standalone xUnit 2.9.3 console run passed 436 tests on each runtime. The local VSTest host's loopback socket reached the environment proxy and timed out. [Run 50899231570](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/50899231570) exercised the standard `dotnet test` path in all four jobs. Separate Linux startup checks with only .NET 10 or only .NET 11 installed under the selected runtime root returned `10.0.16` and `11.0.0` respectively with `PLDOTNET_RUNTIME` unset.
