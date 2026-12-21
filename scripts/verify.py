"""Exercise a fresh disposable PG19 database via libpq's PG* environment."""
from pathlib import Path
import argparse
import os
import shutil
import subprocess

root = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("managed", type=Path, help="installed pldotnet-managed directory")
parser.add_argument("runtime", choices=["10", "11"])
args = parser.parse_args()
os.chdir(root)
os.environ["PGCLIENTENCODING"] = "UTF8"
tfm = f"net{args.runtime}.0"
fixture = Path("tests/csharp/DotNetTestProject")
subprocess.run(["dotnet", "build", fixture, "-c", "Release", "-f", tfm], check=True)
allowlist = args.managed / tfm / "assemblies"
allowlist.mkdir(exist_ok=True)
shutil.copyfile(fixture / "bin/Release" / tfm / "CSharpTest.dll", allowlist / "CSharpTest.dll")

def psql(*extra):
    subprocess.run(["psql", "-X", "-w", "-q", "-v", "ON_ERROR_STOP=1",
                    "-v", f"runtime={args.runtime}", *extra], check=True)

psql("-c", """BEGIN;
    CREATE EXTENSION pldotnet VERSION '0.9';
    ALTER EXTENSION pldotnet UPDATE TO '0.10';
    DO $$ BEGIN
        IF (SELECT extversion FROM pg_extension WHERE extname = 'pldotnet') <> '0.10'
           OR (SELECT lanpltrusted FROM pg_language WHERE lanname = 'plcsharp') THEN
            RAISE EXCEPTION 'extension upgrade failed';
        END IF;
    END $$;
    ROLLBACK""")
psql("-f", "tests/smoke.sql")
psql("-f", "tests/efcore.sql")
psql("-f", "tests/robustness.sql")
psql("-f", "tests/resources.sql")
psql("-c", """CREATE TABLE automated_test_results
              (id serial PRIMARY KEY, feature text, test_name text, result boolean)""")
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
