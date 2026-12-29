#!/usr/bin/env bash
# Fills an empty database, puts load on the backend and prints the numbers. See docs/BENCHMARK.md.
# Set QUERIES=1 to also see where the database spent its time.
#   benchmarks/run.sh                      this checkout
#   benchmarks/run.sh <folder> [people]    another checkout's backend, and how many people at once
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
BENCH_BACKEND=$(cd "${1:-$here/../seal-hackathon-be}" && pwd)
cd "$here"
people=${2:-"100 200 400 800"}
BENCH_SECRET=$(openssl rand -hex 24)
BENCH_PASSWORD="Aa1!$(openssl rand -hex 12)"
export BENCH_BACKEND BENCH_SECRET BENCH_PASSWORD

# Named here, because COMPOSE_PROJECT_NAME would win over the file, and stop would remove that project.
compose() { docker compose --project-name seal-benchmark --progress quiet --file compose.yml "$@"; }
sql() { compose exec -T db psql --quiet --username seal --dbname seal "$@"; }
load() { compose run --rm --no-deps -T "$@" k6 run --quiet /load.js; }
stop() { compose --profile load down --volumes --remove-orphans --rmi local; }

trap stop EXIT
stop
compose up --detach --build
healthy() { compose exec -T db wget -qO /dev/null http://api:8080/health 2>/dev/null; }
for _ in $(seq 60); do healthy && break; sleep 1; done
healthy || { compose logs --tail 30 api; echo "The backend did not start."; exit 1; } >&2
sql < seed.sql

echo "One request at a time"
echo
sql --command 'select pg_stat_statements_reset()' > /dev/null
load
if [ -n "${QUERIES:-}" ]; then sql --pset border=0 < queries.sql; fi

echo
echo "People using the site at once"
echo
echo "| People | Requests in 40 s | Median ms | 95% within ms | 99% within ms | Failed |"
echo "|---:|---:|---:|---:|---:|---:|"
# A backend that has just started is several times slower until its code is compiled.
load --env MODE=people --env PEOPLE=100 > /dev/null
for number in $people; do
  load --env MODE=people --env PEOPLE="$number"
done
