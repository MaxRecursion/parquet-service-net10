#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
if [[ -z ${COMPOSE:-} ]]; then
    if docker compose version >/dev/null 2>&1; then COMPOSE="docker compose"; else COMPOSE=docker-compose; fi
fi
read -ra compose_command <<< "$COMPOSE"
export DOTNET_ROOT="${DOTNET_ROOT:-$PWD/.tools/dotnet}"
export DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-$PWD/.tools/dotnet-home}"
export NUGET_PACKAGES="${NUGET_PACKAGES:-$PWD/.tools/nuget}"
export TMPDIR="$PWD/.tools/tmp"

export COMPOSE_PROJECT_NAME="parquet-net10-test-$(openssl rand -hex 6)"
export DB_PORT=45432 S3_PORT=48333 API_PORT=48000 MAX_UPLOAD_BYTES=17825792
export AWS_ACCESS_KEY_ID=parquet-local AWS_SECRET_ACCESS_KEY=local-storage-only
export DATABASE_URL="postgresql://parquet:local-db-only@127.0.0.1:$DB_PORT/parquet"
export S3_ENDPOINT="http://127.0.0.1:$S3_PORT"

compose() { "${compose_command[@]}" -p "$COMPOSE_PROJECT_NAME" "$@"; }
trap 'compose down -v' EXIT
compose up -d --no-build --wait api
api_id=$(compose ps -q api)
# Even the health check should leave stdout and stderr empty at startup.
[[ -z $(docker logs "$api_id" 2>&1) ]]
compose exec -T postgres createdb -U parquet migrations_test

migrate() {
    compose run --rm --no-deps -T -e DATABASE_URL='postgresql://parquet:local-db-only@postgres/migrations_test?sslmode=disable&application_name=migrations&connect_timeout=5' migrate migrate "$@"
}

check_schema() {
    local actual
    actual=$(compose exec -T postgres psql -XAt -U parquet -d migrations_test -v ON_ERROR_STOP=1 <<'SQL'
SELECT coalesce(string_agg(version, ',' ORDER BY version), '0'),
       (SELECT count(*) FROM pg_tables WHERE schemaname='public' AND tablename <> 'schema_migrations'),
       EXISTS (SELECT FROM information_schema.columns WHERE table_name='jobs' AND column_name='content_type'),
       EXISTS (SELECT FROM pg_proc WHERE oid=to_regprocedure('immutable_history()')
               AND md5(prosrc)='ebd8172f5de9e8f25580c2eacfb8df6e'),
       to_regclass('active_key_slot') IS NOT NULL
FROM schema_migrations;
SQL
)
    echo "Migration state $actual"
    [[ "$actual" == "$1" ]]
}

migrate up
check_schema '0001,0002|7|t|t|t'
migrate up
check_schema '0001,0002|7|t|t|t'
migrate down 0001
check_schema '0001|7|f|t|t'
migrate down 0
check_schema '0|0|f|f|f'
migrate up
check_schema '0001,0002|7|t|t|t'

"$DOTNET_ROOT/dotnet" test --project tests/ParquetService.IntegrationTests --no-restore

# Assert a single request log even when the response could not be written or completed.
logs=$(docker logs "$api_id" 2>&1)
check_http_log() {
    local lines
    lines=$(grep -F "\"correlation_id\":\"$1\"" <<< "$logs" | grep -F '"msg":"HTTP ')
    [[ "$lines" != *$'\n'* && "$lines" == *"\"msg\":\"HTTP $2\""* ]]
}
check_http_log upload-disconnect 400
check_http_log truncated-result 200
check_http_log audit-failure 200
grep -F '"msg":"Download audit failed: PostgresException"' <<< "$logs" | grep -q '"correlation_id":"audit-failure"'
