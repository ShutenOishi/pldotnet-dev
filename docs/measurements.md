# PL/C# measurements and engineering decisions

These are observations from development builds. Unless noted, timings are from a shared Linux x64 host running PostgreSQL 19.0, .NET SDK 11.0.100 and Release builds. They describe the indicated workload and version only. Rerun on the target host before setting operational budgets.

## Managed allocations

[allocations.sql](../tests/allocations.sql) warms 5,000 calls, then measures 20,000 calls each with `GC.GetAllocatedBytesForCurrentThread`. The comparison used the same local .NET 11.0.0 runtime, fresh backends and IL builds of `windows-support` (`4b4d6ed`) and the changes through `1e49965`.

| Workload | Before, bytes/call | After, bytes/call | SQL sum in both runs |
| --- | ---: | ---: | ---: |
| Strict integer plus one | 176.0084 | 0.0032 | 200,030,000 |
| Return 256 ASCII characters | 992.0052 | 536.0000 | 5,120,000 |

The new handlers borrow argument spans and null flags. Short UTF-8 conversions use stack storage and larger writes rent a cleared buffer. The engine also reuses metadata references, caches templates and compiles the inline method and its handler together. The measurement includes the counter calls. It excludes native allocations and other threads. It does not isolate any individual change or measure throughput.

## ReadyToRun startup

At `4431e67`, publish with `dotnet publish dotnet_src/PlDotNET.csproj -c Release -f net11.0 -r linux-x64 --no-self-contained -p:PublishReadyToRun=true` and repeat with `false` in separate directories. Test with .NET 11.0.0 and an existing `cold(i int)` function whose strict body is `return i + 1;`. Alternate deployments between fresh psql connections. Run `psql -XAt -v ON_ERROR_STOP=1 -c '\timing' -c 'SELECT cold(41)'`. Each call returned 42. This times the SQL statement including CLR startup and first C# compilation, with no attempt to flush filesystem caches.

| Managed image | Five timings in ms | Median ms | Directory bytes, `du -sb` |
| --- | --- | ---: | ---: |
| IL | 2052.980, 2156.583, 2323.362, 2108.983, 2136.126 | 2136.126 | 25,049,811 |
| ReadyToRun | 903.135, 925.328, 1198.142, 945.721, 911.067 | 925.328 | 55,378,627 |

Both packaging paths now select ReadyToRun by default. The [build guide](windows-support.md) documents how to opt out. The timing comparison predates later compiler changes. There is no equivalent Windows or .NET 10 timing claim. During a separate deployment experiment, resolving the native import relative to a symlinked managed directory aborted a test backend. `c96e428` passes the module path explicitly. The symlink case subsequently passed scalar and EF tests on Linux. Keep deployed paths under administrator control.

## Compiled models and queries

The [benchmark function](../tests/efbench) uses one entity and ten rows in a PostgreSQL temporary table. It measures from entry in a prebuilt DLL to the first successful count, then 500 parameterized counts in the same context. The first interval excludes loading the CLR, launching psql and compiling the function wrapper. Every repetition returned 10 for the initial count and 2,750 for the sum of 500 counts. These are medians of three fresh backend sessions per case on IL builds, with EF 10.0.16 or 11.0.1. See the [24 raw samples](efbench-linux.csv). There was substantial host variation, including a 3,520 ms first query.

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

To reproduce in an isolated, administrator-controlled test installation, start with a clean generated output directory. Set `tfm` to the backend's target and `ef` to the corresponding EF version. Run from the repository root with the PostgreSQL connection environment set. Use separate tool directories and model output per target.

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

## Tiering and PGO

[The tiering probe](../tests/tiering.sql) warms 100,000 scalar calls, pauses for 500 ms and times 500,000 calls. Each result was 125,000,750,000. The ReadyToRun build used .NET 11.0.0, PostgreSQL 19 and a fresh server for each environment setting. Three rounds alternated default, PGO off and tiering off.

| Server environment | Three timings in ms |
| --- | --- |
| Runtime defaults | 758.827, 450.934, 544.864 |
| `DOTNET_TieredPGO=0` | 274.293, 416.020, 1011.188 |
| `DOTNET_TieredCompilation=0` | 499.845, 744.738, 724.511 |

The ranges overlap. This small test under variable system load does not establish a consistent advantage for overriding [the runtime defaults](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/compilation). Keep them for both targets and repeat with a representative mixed workload before tuning.

## Trimming and NativeAOT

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

## Backend resources and validation

[resources.sql](../tests/resources.sql) calls a parameterized SPI scalar 10,000 times in one backend. It checks a sum of 500,500 per 1,000 calls and records the PID, working set, handle count, managed heap and cumulative allocations. The initial sample follows one warm-up call. Windows values come from [run 50897657094](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/50897657094). Linux values come from the local Release run at `ed70ff4`.

| Runtime | Initial working set, bytes | After 10,000 | Handles before → after |
| --- | ---: | ---: | ---: |
| Windows 10.0.16 | 140,505,088 | 148,652,032 | 714 → 714 |
| Windows 11.0.1 | 145,559,552 | 152,875,008 | 707 → 708 |
| Linux 10.0.16 | 168,734,720 | 177,991,680 | 94 → 94 |
| Linux 11.0.0 | 171,839,488 | 179,789,824 | 86 → 86 |

These samples include JIT, caches and garbage collection. They do not establish leak freedom or safe production thresholds. The local SQL drivers each reported `569 | 569` and passed the separate EF, cancellation, grant and resource assertions. A standalone xUnit 2.9.3 console run passed 436 tests on each runtime. The local VSTest host's loopback socket reached the environment proxy and timed out. [Run 50899231570](https://github.com/ShutenOishi/pldotnet-dev/actions/runs/50899231570) exercised the standard `dotnet test` path in all four jobs. Separate Linux startup checks with only .NET 10 or only .NET 11 installed under the selected runtime root returned `10.0.16` and `11.0.0` respectively with `PLDOTNET_RUNTIME` unset.
