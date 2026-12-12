#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."

# Isolatable for the same reason the benchmark is: scripts/smoke-test.sh uses the default ports and
# the cleanup below is `down -v`, so running this while a publish is in flight destroys it.
#   INTEGRATION_ISOLATED=1  ->  docker-compose.bench.yml on 9100/8223
COMPOSE_FILE="docker-compose.test.yml"
CH_CONTAINER="nealytics-clickhouse-test"
CH_PORT=9000
CH_HTTP_PORT=8123

if [ "${INTEGRATION_ISOLATED:-0}" = "1" ]; then
  COMPOSE_FILE="docker-compose.bench.yml"
  CH_CONTAINER="nealytics-clickhouse-bench"
  CH_PORT=9100
  CH_HTTP_PORT=8223
fi

KEEP_UP="${KEEP_CLICKHOUSE:-0}"

cleanup() {
  if [ "$KEEP_UP" != "1" ]; then
    docker compose -f "$COMPOSE_FILE" down -v >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

echo "Starting ClickHouse (docker compose -f $COMPOSE_FILE)..."
docker compose -f "$COMPOSE_FILE" up -d

echo "Waiting for ClickHouse to become healthy..."
for i in $(seq 1 60); do
  status="$(docker inspect -f '{{.State.Health.Status}}' "$CH_CONTAINER" 2>/dev/null || echo starting)"
  if [ "$status" = "healthy" ]; then
    echo "ClickHouse ready after ${i}s"
    break
  fi
  sleep 1
done

# The image runs clickhouse-init.sql on a temporary server that only listens inside the container,
# and the health check can pass against that one. Connections from the host are then cut when it
# restarts, so wait until the host itself sees the initialised table.
for i in $(seq 1 60); do
  if [ "$(curl -s "http://127.0.0.1:${CH_HTTP_PORT}/?query=EXISTS%20TABLE%20nealytics_core.global_events" 2>/dev/null)" = "1" ]; then
    break
  fi
  sleep 1
done

export TelemetryEngine__ClickHouseConnectionString="Host=127.0.0.1;Port=${CH_PORT};Database=nealytics_core;User=default;Password=;"
export NEALYTICS_TEST_CLICKHOUSE_HTTP_PORT="${CH_HTTP_PORT}"
export TelemetryEngine__JwtSymmetricKey="local-integration-test-key-at-least-32-bytes!!"
export TelemetryEngine__AllowedProjectKeys="test-key-1,test-key-2"

echo "Running integration tests..."
docker build --file tests/Fixtures/S3/Dockerfile --tag nealytics-s3-fixture:9e49d5e .
dotnet test tests/Nealytics.Engine.Tests.Integration --filter 'Category!=PerformanceMeasurement' "$@"
