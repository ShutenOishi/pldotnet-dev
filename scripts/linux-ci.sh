#!/usr/bin/env bash
# Build and test against a disposable PG19 prefix as an unprivileged user.
set -euo pipefail
cd "$(dirname "$0")/.."
: "${PLDOTNET_RUNTIME:?set PLDOTNET_RUNTIME to 10 or 11}"
work=$(mktemp -d)
prefix=$work/pgsql
export PATH=$prefix/bin:$PATH PGHOST=$work PGPORT=55432 PGUSER=postgres PGDATABASE=postgres
export DOTNET_ROOT=$(dirname "$(realpath "$(command -v dotnet)")")
mkdir -p logs
curl -fsSL --retry 3 https://ftp.postgresql.org/pub/source/v19.0/postgresql-19.0.tar.bz2 -o "$work/pg.tar.bz2"
echo "a89fd70efbad6a08c7dbed8d4872e3af30170d9e5ca9dc7906523be95b4e692d  $work/pg.tar.bz2" | sha256sum -c -
tar -C "$work" -xf "$work/pg.tar.bz2"
(
    cd "$work/postgresql-19.0"
    ./configure --prefix="$prefix" --without-readline --with-libxml
    make -s -j"$(nproc)"
    make -s install
) >logs/postgres-build.log 2>&1
make -j"$(nproc)"
make pldotnet-install DESTDIR="$work/stage"
stage=$work/stage$prefix
(cd "$stage" && zip -qr "$work/pldotnet-linux-x64.zip" .)
cp "$work/pldotnet-linux-x64.zip" logs/
python3 scripts/check-package.py "$work/pldotnet-linux-x64.zip" linux
unzip -q "$work/pldotnet-linux-x64.zip" -d "$prefix"
initdb -D "$work/data" -U postgres -A trust --no-locale -E UTF8
trap 'pg_ctl -D "$work/data" -m fast -w stop' EXIT
export PLDOTNET_CACHE_KEY=$(python3 -c 'import secrets; print(secrets.token_hex(32))')
pg_ctl -D "$work/data" -l "$PWD/logs/postgres.log" -o "-c listen_addresses='' -k $work -p $PGPORT" -w start
python3 scripts/verify.py "$(pg_config --pkglibdir)/pldotnet-managed" "$PLDOTNET_RUNTIME" --xunit 2>&1 | tee logs/tests.log
python3 scripts/test-cache.py "$work/data"
python3 scripts/benchmark.py "$(pg_config --pkglibdir)/pldotnet-managed" "$PLDOTNET_RUNTIME" 2>&1 | tee logs/benchmarks.log
