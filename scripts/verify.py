"""Exercise a fresh disposable PostgreSQL database via libpq's PG* environment."""
from pathlib import Path
import argparse
import os
import re
import shutil
import subprocess

root = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("managed", type=Path, help="installed pldotnet-managed directory")
parser.add_argument("runtime", choices=["10", "11"])
parser.add_argument("--postgres-major", type=int, choices=range(15, 20), default=19,
                    help="expected PostgreSQL major (15-18 are experimental)")
parser.add_argument("--xunit", action="store_true", help="also run the client tests in a new database")
args = parser.parse_args()
os.chdir(root)
os.environ["PGCLIENTENCODING"] = "UTF8"
# SPIIncTimestamptz compares a UTC instant with a timestamp without time zone.
os.environ["PGTZ"] = "UTC"
tfm = f"net{args.runtime}.0"
fixture = Path("tests/csharp/DotNetTestProject")
subprocess.run(["dotnet", "build", fixture, "-c", "Release", "-f", tfm], check=True)
allowlist = args.managed / tfm / "assemblies"
allowlist.mkdir(exist_ok=True)
shutil.copyfile(fixture / "bin/Release" / tfm / "CSharpTest.dll", allowlist / "CSharpTest.dll")

def psql(*extra):
    subprocess.run(["psql", "-X", "-w", "-q", "-v", "ON_ERROR_STOP=1",
                    "-v", f"runtime={args.runtime}", "-v", f"major={args.postgres_major}", *extra], check=True)

def check_warmup(script, expected, **environment):
    result = subprocess.run(["psql", "-Xwq", "-v", "ON_ERROR_STOP=1", "-v", "VERBOSITY=verbose",
                             "-f", script], stderr=subprocess.PIPE, encoding="utf-8",
                            env={**os.environ, **environment})
    print(result.stderr, end="")
    result.check_returncode()
    # Check each SQLSTATE and signature together. Missing and denied OIDs
    # must remain numeric even if the corresponding name is visible.
    warnings = re.findall(r"(\w{5}): PL/C# warmup skipped function OID \d+(?: \((.*)\))?: ",
                          result.stderr)
    for state, signature in expected:
        names = [name for code, name in warnings if code == state]
        if not names or any(name != signature for name in names):
            raise RuntimeError(f"{script}: expected {state} with signature {signature!r}, got {names}")

psql("-c", """BEGIN;
    CREATE EXTENSION pldotnet VERSION '0.9';
    ALTER EXTENSION pldotnet UPDATE TO '0.10';
    ALTER EXTENSION pldotnet UPDATE TO '0.11';
    ALTER EXTENSION pldotnet UPDATE TO '0.12';
    DO $$ BEGIN
        IF (SELECT extversion FROM pg_extension WHERE extname = 'pldotnet') <> '0.12'
           OR to_regprocedure('pldotnet.plcsharp_warmup(regprocedure[])') IS NULL
           OR to_regprocedure('pldotnet.plcsharp_warmup_all(regnamespace)') IS NULL
           OR (SELECT lanpltrusted FROM pg_language WHERE lanname = 'plcsharp') THEN
            RAISE EXCEPTION 'extension upgrade failed';
        END IF;
    END $$;
    ROLLBACK""")
psql("-f", "tests/smoke.sql")
psql("-f", "check-install.sql")
psql("-c", """SET check_function_bodies = off;
    CREATE SCHEMA "warm;up";
    CREATE FUNCTION warm_invalid() RETURNS integer LANGUAGE plcsharp AS 'invalid C#';
    CREATE FUNCTION "warm;up".warm_throw() RETURNS integer LANGUAGE plcsharp AS 'throw new Exception("never warm by invoking");'""")
targets = (r'public.smoke_add(int,int)\ ;public.missing();public.warm_invalid()'
           + ';' * 65 + r'\ "warm;up".warm_throw()\ ')
check_warmup("tests/warmup.sql",
             [("42883", ""), ("42809", "pg_catalog.now()"), ("54000", "public.smoke_versions()")],
             PGOPTIONS="-c session_preload_libraries=pldotnet "
                       f"-c pldotnet.max_cached_functions=2 -c pldotnet.warmup={targets}")
check_warmup("tests/warmup-all.sql", [("42P13", "warm_group.bad()")])
psql("-f", "tests/efcore.sql")
psql("-f", "tests/robustness.sql")
psql("-f", "tests/spiplans.sql")
psql("-f", "tests/queries.sql")
psql("-f", "tests/batches.sql")
check_warmup("tests/privileges.sql", [("42501", "")])
psql("-f", "tests/resources.sql")
results_table = """CREATE TABLE automated_test_results
                   (id serial PRIMARY KEY, feature text, test_name text, result boolean)"""
psql("-c", results_table)
for path in sorted(Path("tests/csharp").glob("*.sql")):
    print(f"Running {path}", flush=True)
    psql("-f", path)
psql("-c", """
    SELECT * FROM automated_test_results WHERE result IS NOT TRUE;
    SELECT count(*) FILTER (WHERE result) AS passed, count(*) AS total FROM automated_test_results;
    DO $$
    BEGIN
        IF (SELECT count(*) FROM automated_test_results) < 569 OR
           EXISTS (SELECT FROM automated_test_results WHERE result IS NOT TRUE) THEN
            RAISE EXCEPTION 'failed or missing regression checks';
        END IF;
    END $$;
""")

if args.xunit:
    # These tests are ordinary Npgsql clients of the disposable, trust-auth
    # cluster. Their functions overlap the SQL suite, so use a fresh database.
    db = "pldotnet_xunit"
    psql("-c", f"CREATE DATABASE {db}")
    psql("-d", db, "-c", f"CREATE EXTENSION pldotnet; {results_table}")
    client = (f"Host={os.environ['PGHOST']};Port={os.environ['PGPORT']};"
              f"Database={db};Username={os.environ['PGUSER']}")
    subprocess.run(["dotnet", "test", "tests/xUnit", "-c", "Release", "-f", tfm],
                   env={**os.environ, "DATABASE_CONNECTION_STRING": client}, check=True)
    psql("-d", db, "-c", """
        DO $$
        BEGIN
            IF (SELECT count(*) FROM automated_test_results) < 426 OR
               EXISTS (SELECT FROM automated_test_results WHERE result IS NOT TRUE) THEN
                RAISE EXCEPTION 'failed or missing xUnit database checks';
            END IF;
        END $$;
    """)
