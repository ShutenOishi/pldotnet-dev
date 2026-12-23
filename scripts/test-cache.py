"""Authenticated cache smoke test for CI's fresh, isolated cluster only."""
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import os
import stat
import subprocess
import sys

cache = Path(sys.argv[1]).resolve() / "pldotnet_cache"
if cache.exists():
    raise RuntimeError("cache tests require an unused cluster cache")


def run(sql, expected="", hit=False):
    p = subprocess.run(["psql", "-XwqAt", "-v", "ON_ERROR_STOP=1", "-c",
                        "SET client_min_messages=debug1; SET pldotnet.assembly_cache=on",
                        "-c", sql], text=True, capture_output=True, timeout=90)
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
# Every corrupt entry must be a miss and heal on the next compile. Include
# the size guards on both sides of the payload and the 32-byte tag.
for damaged in (original[:20], original[:32], bytes(1024 * 1024 + 33),
                bytes([original[0] ^ 1]) + original[1:],
                original[:-1] + bytes([original[-1] ^ 1])):
    entry.write_bytes(damaged)
    run(query, "42", False)
    run(query, "42", True)

# Two fresh backends racing to replace a truncated slot must leave one
# complete, reusable image. Either process may observe the other's repair.
entry.write_bytes(original[:31])
with ThreadPoolExecutor(max_workers=2) as workers:
    list(workers.map(lambda _: run(query, "42", None), range(2)))
run(query, "42", True)
if list(cache.iterdir()) != [entry]:
    raise RuntimeError("concurrent repair left extra files")

if os.name == "posix":
    if stat.S_IMODE(cache.stat().st_mode) != 0o700 or stat.S_IMODE(entry.stat().st_mode) != 0o600:
        raise RuntimeError("unexpected cache permissions")
    cache.chmod(0o750)
    try:
        run(query, "42", False)
    finally:
        cache.chmod(0o700)
    run(query, "42", True)

    # A readable but over-permissive image must be replaced with a private
    # file. A leftover FIFO must never wait for a writer in the backend.
    entry.chmod(0o644)
    run(query, "42", False)
    if stat.S_IMODE(entry.stat().st_mode) != 0o600:
        raise RuntimeError("cache repair did not restore private permissions")
    run(query, "42", True)
    entry.unlink()
    os.mkfifo(entry, mode=0o600)
    run(query, "42", False)
    if not stat.S_ISREG(entry.stat().st_mode):
        raise RuntimeError("cache repair did not replace the FIFO")
    run(query, "42", True)

    # Even a valid slot behind a symlink must be skipped. Publish over
    # the link itself, leaving its target unchanged.
    target = entry.rename(cache / "link-target")
    saved = target.read_bytes()
    entry.symlink_to(target.name)
    run(query, "42", False)
    if entry.is_symlink() or target.read_bytes() != saved:
        raise RuntimeError("unexpected cache link handling")
    target.unlink()
    run(query, "42", True)

# A directory in place of the slot prevents publication even as the owner.
# Roslyn must still work and the failed rename must leave no temporary file.
entry.unlink()
entry.mkdir()
try:
    run(query, "42", False)
    if list(cache.glob(entry.name + ".*")):
        raise RuntimeError("failed cache publication left a temporary file")
finally:
    entry.rmdir()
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
# Same OID and source, but a different generated signature and NULL map.
run("ALTER FUNCTION cache_probe(integer) CALLED ON NULL INPUT")
run("SELECT cache_probe(41), cache_probe(NULL) IS NULL", "43|t", False)
run("SELECT cache_probe(41), cache_probe(NULL) IS NULL", "43|t", True)
run("DROP FUNCTION cache_probe(integer)")
print("PASS concurrent publication and repair, authenticated hits, damaged slots, failed rename and definition changes")
