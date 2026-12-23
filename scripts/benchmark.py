"""Report-only PostgreSQL benchmarks for an idle, disposable CI installation.

Run from the repository root with the same PG* environment as verify.py.
The selected ReadyToRun directory is temporarily exchanged with an IL publish.
"""
import argparse
from collections import defaultdict
import json
import os
from pathlib import Path
import platform
import shutil
from statistics import median
import subprocess
import time
import uuid


def psql(*args, options=""):
    return subprocess.check_output(
        ["psql", "-XwqAt", "-v", "ON_ERROR_STOP=1", *args], encoding="utf-8", timeout=300,
        env={**os.environ, "PGOPTIONS": (os.getenv("PGOPTIONS", "") + " " + options).strip()},
    ).strip()


def retry_file_operation(operation, *args):
    # A Windows backend can still have a DLL mapped just after psql disconnects.
    for attempt in range(60):
        try:
            return operation(*args)
        except PermissionError:
            if attempt == 59:
                raise
            time.sleep(0.5)


def cold(installed):
    # Use real publishes of both kinds, without changing the framework's JIT settings.
    # Inherit the installation ACL. A private temp directory can exclude the
    # restricted Windows token that pg_ctl uses to run the backend.
    scratch = installed.parent / f"bench-{uuid.uuid4().hex}"
    scratch.mkdir()
    il, saved = scratch / "il", scratch / "r2r"
    rid = "win-x64" if os.name == "nt" else "linux-x64"
    subprocess.run(["dotnet", "publish", "dotnet_src/PlDotNET.csproj", "-c", "Release",
                    "-f", installed.name, "-r", rid, "--no-self-contained", "-m:1",
                    "-p:PublishReadyToRun=false", "-o", scratch / "publish"], check=True)
    # Copy as installed files, without inheriting private NuGet cache modes.
    shutil.copytree(scratch / "publish", il, copy_function=shutil.copyfile)
    # The CTE forces evaluation before clock_timestamp(). Include planning, CLR
    # startup and Roslyn, excluding connection setup and client process startup.
    query = """WITH result AS MATERIALIZED (SELECT bench_scalar(41) AS value)
               SELECT value, extract(epoch FROM clock_timestamp() - statement_timestamp()) * 1000
               FROM result"""
    for r in range(1, 4):
        for image in (["r2r", "il"] if r % 2 else ["il", "r2r"]):
            if image == "il":
                retry_file_operation(installed.rename, saved)
            try:
                if image == "il":
                    retry_file_operation(il.rename, installed)
                print(f"Cold start {r}, {image}", flush=True)
                value, elapsed = psql("-c", query).split("|")
                if value != "42":
                    raise ValueError(f"Cold start returned {value}")
            finally:
                if image == "il":
                    if installed.exists():
                        retry_file_operation(installed.rename, il)
                    retry_file_operation(saved.rename, installed)
            yield sample("cold", image, r, 1, elapsed, None, value)
    # Renaming a directory can succeed while the last DLL is still locked.
    # The package is restored. A leftover scratch file is safe in this
    # disposable prefix and should not invalidate any measurements.
    try:
        retry_file_operation(shutil.rmtree, scratch)
    except PermissionError as error:
        print(f"Warning: could not remove {scratch} after retries: {error}")


def sample(workload, implementation, r, operations, elapsed, allocated, checksum):
    return dict(workload=workload, implementation=implementation, round=int(r),
                operations=int(operations), elapsed_ms=float(elapsed),
                bytes=int(allocated) if allocated else None, checksum=int(checksum))


def ef(installed):
    project = Path("tests/efbench")
    subprocess.run(["dotnet", "build", project, "-c", "Release", "-f", installed.name], check=True)
    dest = installed / "assemblies"
    dest.mkdir(exist_ok=True)
    shutil.copyfile(project / "bin/Release" / installed.name / "EfBench.dll", dest / "EfBench.dll")
    for r in range(1, 4):
        for compiled in ([False, True] if r % 2 else [True, False]):
            output = psql("-v", f"compiled={str(compiled).lower()}", "-f", project / "measure.sql")
            values = dict(pair.split("=") for pair in output.split())
            kind = "compiled" if compiled else "linq"
            yield sample("ef_first", kind, r, 1, values["first_ms"], None, 10)
            yield sample("ef_warm", kind, r, 500, values["warm500_ms"], values["warm_bytes"], values["sum"])


def startup():
    """Time a single SQL invocation in a fresh backend, plus any work moved earlier."""
    warmup = psql("-c", """SELECT to_regprocedure(
        'pldotnet.plcsharp_warmup(regprocedure[])') IS NOT NULL""") == "t"
    cache = warmup and bool(os.getenv("PLDOTNET_CACHE_KEY"))
    enable_cache = "-c pldotnet.assembly_cache=on"
    setup = """CREATE TEMP TABLE items ("Id" integer PRIMARY KEY, "Amount" integer);
               INSERT INTO items SELECT i,i FROM generate_series(1,10) i"""
    # CREATE and cache population happen in other backends. The baseline
    # uses the same fixture DLL, with no dependency on the warmup API.
    psql("-c", """CREATE FUNCTION bench_first(i int) RETURNS int STRICT LANGUAGE plcsharp
                  AS 'EfBench.dll:Bench.Run!First'""")
    if cache:
        psql("-c", "SET pldotnet.assembly_cache=on", "-c", setup,
             "-c", "SELECT bench_scalar(41), bench_first(1)")

    def timed(expression):
        return f"""WITH result AS MATERIALIZED (SELECT {expression} AS v)
                   SELECT v, extract(epoch FROM clock_timestamp() - statement_timestamp()) * 1000
                   FROM result"""

    def prepare(signature):
        return f"pldotnet.plcsharp_warmup(ARRAY['public.{signature}'::regprocedure])"

    # (label, SQL to run before the measured call, expected result, PGOPTIONS)
    scalar = []
    first = [("r2r", None, None, "")]
    if warmup:
        scalar += [("sql", prepare("bench_scalar(int)"), "1", ""),
                   ("session", None, None, "-c session_preload_libraries=pldotnet "
                    "-c pldotnet.warmup=public.bench_scalar(int)")]
        first += [("sql", prepare("bench_first(int)"), "1", ""),
                  ("model", "bench_first(0)", "0", ""),
                  ("query", "bench_first(2)", "9", "")]
    if cache:
        scalar.append(("cache", None, None, enable_cache))
        first.append(("cache", None, None, enable_cache))
    for workload, cases, call, expected in [
            ("scalar_start", scalar, "bench_scalar(41)", "42"),
            ("ef_start", first, "bench_first(1)", "10")]:
        for r in range(1, 4):
            for label, before, check, options in cases if r % 2 else reversed(cases):
                args = []
                if workload == "ef_start":
                    args += ["-c", setup]
                if before:
                    args += ["-c", timed(before)]
                if label == "session":
                    # Includes authentication and the client round trip to
                    # issue the first statement, unlike timed SQL warmup.
                    args += ["-c", """SELECT 1, extract(epoch FROM statement_timestamp() - backend_start) * 1000
                                      FROM pg_stat_activity WHERE pid = pg_backend_pid()"""]
                    check = "1"
                rows = psql(*args, "-c", timed(call), options=options).splitlines()
                if check:
                    value, elapsed = rows.pop(0).split("|")
                    if value != check:
                        raise ValueError(f"{workload} {label} setup returned {value}")
                    yield sample(workload + "_setup", label, r, 1, elapsed, None, value)
                value, elapsed = rows.pop().split("|")
                if value != expected or rows:
                    raise ValueError(f"{workload} {label} returned {value}")
                yield sample(workload, label, r, 1, elapsed, None, value)


def summarize(samples):
    groups = defaultdict(list)
    for row in samples:
        groups[row["workload"], row["implementation"]].append(row)
    medians = {}
    for (name, kind), rows in groups.items():
        ms = median(row["elapsed_ms"] for row in rows)
        n = rows[0]["operations"]
        allocated = [row["bytes"] / n for row in rows if row["bytes"] is not None]
        medians.setdefault(name, {})[kind] = dict(
            rounds=len(rows), operations=n, ms=ms, ops_s=1000 * n / ms if ms else None,
            bytes_op=median(allocated) if allocated else None)
    for variants in medians.values():
        if "csharp" in variants:
            for ref in ("plpgsql", "sql"):
                ms = variants[ref]["ms"]
                variants["csharp"][f"vs_{ref}"] = variants["csharp"]["ms"] / ms if ms else None
    return medians


def markdown(info, medians):
    yield f"### {info['os']} / PostgreSQL {info['postgres']} / .NET {info['runtime']}"
    yield ""
    yield "Shared runner medians. Ratios divide PL/C# elapsed time by the reference. Above 1 favors the reference."
    yield "Operations count calls, SRF rows or EF queries. Bytes cover managed allocations on the calling thread."
    yield ""
    yield "| Workload | Variant | Rounds | Ops | Median ms | Ops/s | B/op | vs PL/pgSQL | vs SQL |"
    yield "|---|---|---:|---:|---:|---:|---:|---:|---:|"
    for name, variants in medians.items():
        for kind, row in variants.items():
            def fmt(key, digits):
                return f"{row[key]:,.{digits}f}" if row.get(key) is not None else "–"
            yield (f"| {name} | {kind} | {row['rounds']} | {row['operations']} | {fmt('ms', 3)} | "
                   f"{fmt('ops_s', 2)} | {fmt('bytes_op', 4)} | {fmt('vs_plpgsql', 2)} | {fmt('vs_sql', 2)} |")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("managed", type=Path, help="disposable ReadyToRun pldotnet-managed directory")
    parser.add_argument("runtime", choices=["10", "11"])
    args = parser.parse_args()
    installed = args.managed.resolve() / f"net{args.runtime}.0"
    os.environ["PGCLIENTENCODING"] = "UTF8"
    psql("-c", "CREATE DATABASE pldotnet_bench")
    os.environ["PGDATABASE"] = "pldotnet_bench"
    try:
        psql("-c", "CREATE EXTENSION pldotnet", "-f", "tests/performance/scalars.sql")
        version = psql("-c", """CREATE FUNCTION bench_version() RETURNS text LANGUAGE plcsharp
                              AS $$return Environment.Version.ToString();$$;
                              SELECT bench_version()""")
        if not version.startswith(args.runtime + "."):
            raise ValueError(f"Unexpected runtime {version}")
        info = dict(os=platform.system(), platform=platform.platform(), runtime=version,
                    postgres=psql("-c", "SHOW server_version"), sha=os.getenv("GITHUB_SHA"),
                    run_id=os.getenv("GITHUB_RUN_ID"), run_attempt=os.getenv("GITHUB_RUN_ATTEMPT"))
        samples = list(cold(installed))
        for fixture in ("warm.sql", "scalar-rows.sql", "ef-context.sql", "ef-save.sql", "ef-reader.sql"):
            output = psql("-f", Path("tests/performance") / fixture)
            samples.extend(sample(*line.split("|")) for line in output.splitlines())
        output = psql("-v", "interleaved=1", "-f", "tests/performance/ef-save.sql")
        samples.extend(sample(*line.split("|")) for line in output.splitlines())
        # Only revisions with SpiDb.Rent ship the optional context fixture.
        if Path("tests/performance/ef-pool.sql").is_file():
            output = psql("-v", "pool=1", "-f", "tests/performance/ef-context.sql")
            samples.extend(sample(*line.split("|")) for line in output.splitlines())
        samples.extend(ef(installed))
        samples.extend(startup())
    finally:
        del os.environ["PGDATABASE"]
        psql("-d", "postgres", "-c", "DROP DATABASE pldotnet_bench")
    medians = summarize(samples)
    logs = Path("logs")
    logs.mkdir(exist_ok=True)
    results = dict(environment=info, medians=medians, samples=samples)
    (logs / "benchmarks.json").write_text(json.dumps(results, indent=2) + "\n", encoding="utf-8")
    report = "\n".join(markdown(info, medians)) + "\n"
    print(report)
    (logs / "benchmarks.md").write_text(report, encoding="utf-8")
    if "GITHUB_STEP_SUMMARY" in os.environ:
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
            summary.write(report)


if __name__ == "__main__":
    main()
