#!/usr/bin/env bash
# Build and test against a disposable PostgreSQL prefix as an unprivileged user.
set -euo pipefail
pg_major=19
if [[ $# == 1 && $1 == --help ]]; then
    echo "Usage: PLDOTNET_RUNTIME=10|11 $0 [--postgres-major 15|16|17|18|19]"
    exit 0
fi
if [[ $# != 0 ]]; then
    if [[ $# != 2 || $1 != --postgres-major ]]; then
        echo "Expected --postgres-major MAJOR" >&2
        exit 2
    fi
    pg_major=$2
fi
# Fixed PGDG source releases; the .sha256 next to each tarball publishes its hash.
case "$pg_major" in
    15) pg_version=15.20; pg_sha256=30e65cbbb771a39b553ed2df7e65622e65647aed55dbc19bd0fe853ff0a08442 ;;
    16) pg_version=16.16; pg_sha256=9d5cd8633043b75740d5d59749c6b7365e6aeb53c47098b1a5e80bb18f87881a ;;
    17) pg_version=17.12; pg_sha256=9cf136a703d8ee2f83465c43be4e9e8e7930c82b0bfba13be7e2537be769ac55 ;;
    18) pg_version=18.7; pg_sha256=441dfae4280cae3e0425e5f876f80559fb0731c140f1aae22b3e5a54d0411bfd ;;
    19) pg_version=19.0; pg_sha256=a89fd70efbad6a08c7dbed8d4872e3af30170d9e5ca9dc7906523be95b4e692d ;;
    *) echo "Unsupported PostgreSQL major: $pg_major" >&2; exit 2 ;;
esac
cd "$(dirname "$0")/.."
case "${PLDOTNET_RUNTIME:-}" in
    10|11) ;;
    *) echo "Set PLDOTNET_RUNTIME to 10 or 11" >&2; exit 2 ;;
esac
dotnet=$(command -v dotnet) || { echo "dotnet is required" >&2; exit 2; }
work=$(mktemp -d)
prefix=$work/pgsql
export PATH=$prefix/bin:$PATH PGHOST=$work PGPORT=55432 PGUSER=postgres PGDATABASE=postgres
export DOTNET_ROOT=$(dirname "$(realpath "$dotnet")")
mkdir -p logs
pg_archive="postgresql-$pg_version.tar.bz2"
curl -fsSL --retry 3 "https://ftp.postgresql.org/pub/source/v$pg_version/$pg_archive" -o "$work/$pg_archive"
printf '%s  %s\n' "$pg_sha256" "$work/$pg_archive" | sha256sum -c -
tar -C "$work" -xf "$work/$pg_archive"
(
    cd "$work/postgresql-$pg_version"
    ./configure --prefix="$prefix" --without-readline --with-libxml
    make -s -j"$(nproc)"
    make -s install
) >logs/postgres-build.log 2>&1
pg_config="$prefix/bin/pg_config"
test "$("$pg_config" --version)" = "PostgreSQL $pg_version"
"$pg_config" --version
make -j"$(nproc)" PG_CONFIG="$pg_config"
make pldotnet-install PG_CONFIG="$pg_config" DESTDIR="$work/stage"
stage=$work/stage$prefix
(cd "$stage" && zip -qr "$work/pldotnet-linux-x64.zip" .)
cp "$work/pldotnet-linux-x64.zip" logs/
python3 scripts/check-package.py "$work/pldotnet-linux-x64.zip" linux --pg-config "$pg_config"
unzip -q "$work/pldotnet-linux-x64.zip" -d "$prefix"
initdb -D "$work/data" -U postgres -A trust --no-locale -E UTF8
trap 'pg_ctl -D "$work/data" -m fast -w stop' EXIT
export PLDOTNET_CACHE_KEY=$(python3 -c 'import secrets; print(secrets.token_hex(32))')
pg_ctl -D "$work/data" -l "$PWD/logs/postgres.log" -o "-c listen_addresses='' -k $work -p $PGPORT" -w start
managed="$("$pg_config" --pkglibdir)/pldotnet-managed"
python3 scripts/verify.py "$managed" "$PLDOTNET_RUNTIME" --postgres-major "$pg_major" --xunit 2>&1 | tee logs/tests.log
python3 scripts/test-cache.py "$work/data"
# Keep the existing PG19 benchmark track separate from old-major correctness checks.
if [[ $pg_major == 19 ]]; then
    python3 scripts/benchmark.py "$managed" "$PLDOTNET_RUNTIME" 2>&1 | tee logs/benchmarks.log
fi
