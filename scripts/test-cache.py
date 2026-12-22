"""Authenticated cache smoke test for CI's fresh, isolated cluster only."""
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import subprocess
import sys

cache = Path(sys.argv[1]).resolve() / "pldotnet_cache"
if cache.exists():
    raise RuntimeError("cache tests require an unused cluster cache")


def run(sql, expected="", hit=False):
    p = subprocess.run(["psql", "-XwqAt", "-v", "ON_ERROR_STOP=1", "-c",
                        "SET client_min_messages=debug1; SET pldotnet.assembly_cache=on",
                        "-c", sql], text=True, capture_output=True)
    if p.returncode or p.stdout.strip() != expected or (
            hit is not None and ("authenticated assembly cache hit" in p.stderr) != hit):
        raise RuntimeError(f"unexpected cache result: {p.stdout} {p.stderr}")


definition = """SET check_function_bodies=off;
    CREATE OR REPLACE FUNCTION cache_probe(i integer) RETURNS integer STRICT
    LANGUAGE plcsharp AS 'return i + %d;';"""
query = "SELECT cache_probe(41)"
run(definition % 1)
with ThreadPoolExecutor(max_workers=2) as workers:
    list(workers.map(lambda _: run(query, "42", None), range(2)))
run(query, "42", True)
[entry] = cache.glob("*.bin")
original = entry.read_bytes()
entry.write_bytes(original[:20])
run(query, "42", False)
entry.write_bytes(original[:-1] + bytes([original[-1] ^ 1]))
run(query, "42", False)
run(query, "42", True)
# A correctly authenticated old image must also fail at the new location.
run(definition % 2)
entry.unlink()
run(query, "43", False)
[new] = cache.glob("*.bin")
new.write_bytes(original)
run(query, "43", False)
run(query, "43", True)
run("DROP FUNCTION cache_probe(integer)")
print("PASS concurrent publication, authenticated hits, tampering and source replacement")
