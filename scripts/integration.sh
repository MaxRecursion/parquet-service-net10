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
export MAX_UNFINISHED_JOBS=200 UPLOAD_SLOTS=8
export AMQP_PORT=45673 MGMT_PORT=45672 AMQP_URL=amqp://parquet:local-mq-only@127.0.0.1:45673/
export AWS_ACCESS_KEY_ID=parquet-local AWS_SECRET_ACCESS_KEY=local-storage-only
export DATABASE_URL="postgresql://parquet:local-db-only@127.0.0.1:$DB_PORT/parquet"
export S3_ENDPOINT="http://127.0.0.1:$S3_PORT"

compose() { "${compose_command[@]}" -p "$COMPOSE_PROJECT_NAME" "$@"; }
cleanup() {
    if [[ -n $proof_dir ]]; then
        if [[ -f "$proof_dir/results" ]]; then cat "$proof_dir/results"; fi
        find "$proof_dir" -depth -delete
    fi
    compose down -v
}
export COMPOSE PROOF_ROOT="$PWD"
proof_dir=
trap cleanup EXIT
if [[ $# -gt 0 ]]; then
    export MAX_UPLOAD_BYTES=734003200
    export GRAFANA_PORT=43000 OTLP_PORT=44318 OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-lgtm:4318
    proof_dir=$(mktemp -d "$TMPDIR/parquet-net10-proof.XXXXXX")
    export PROOF_DATA="$proof_dir"
    if [[ "$1" == broken_line ]]; then
        compose up -d --no-build --wait api worker housekeeper otel-lgtm
        "$DOTNET_ROOT/dotnet" test --project tests/ParquetService.IntegrationTests --no-restore --minimum-expected-tests 1 -- \
            --filter-method "*FailureTests.BrokenLine"
        exit 0
    fi
    case "$1" in
        telemetry) method=Telemetry ;;
        rabbit_loss) method=RabbitLoss ;;
        kill_worker) method=KillWorker; export CSV_MIB=${CSV_MIB:-500} ;;
        large) method=Large; export CSV_MIB=${CSV_MIB:-500} XLSX_ROWS=${XLSX_ROWS:-85000} ;;
        *) echo "Unknown proof" >&2; exit 1 ;;
    esac
    if [[ "$1" == large || "$1" == kill_worker ]]; then
        # The SDK places file-based app builds in the OS local application data directory.
        mkdir -p "$proof_dir/Library/Application Support" "$proof_dir/.local/share"
        CFFIXED_USER_HOME="$proof_dir" HOME="$proof_dir" XDG_DATA_HOME="$proof_dir/.local/share" \
            "$DOTNET_ROOT/dotnet" run --no-cache -p:UseSharedCompilation=false --file scripts/gen_data.cs -- "$1"
    fi
    compose up -d --no-build --wait api worker housekeeper otel-lgtm
    "$DOTNET_ROOT/dotnet" test --project tests/ParquetService.IntegrationTests --no-restore --minimum-expected-tests 1 -- \
        --explicit only --filter-method "*ProofTests.$method"
    exit 0
fi
export OTEL_EXPORTER_OTLP_ENDPOINT=""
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

"$DOTNET_ROOT/dotnet" test --project tests/ParquetService.IntegrationTests --no-restore -- --filter-not-class "*FailureTests" --filter-not-class "*ProofTests"

# Assert a single request log even when the response could not be written or completed.
logs=$(docker logs "$api_id" 2>&1)
check_http_log() {
    local lines
    echo "Checking HTTP $2 log for $1"
    lines=$(grep -F "\"correlation_id\":\"$1\"" <<< "$logs" | grep -F '"msg":"HTTP ')
    [[ "$lines" != *$'\n'* && "$lines" == *"\"msg\":\"HTTP $2\""* ]]
}
check_http_log upload-disconnect 400
check_http_log truncated-result 200
check_http_log audit-failure 200
echo "Checking audit error log"
grep -F '"msg":"Download audit failed: PostgresException"' <<< "$logs" | grep -q '"correlation_id":"audit-failure"'

# Bad configuration must fail both roles, even when the host handles a background fault.
for role in worker housekeeper; do
    code=0
    compose run --rm --no-deps -T --entrypoint timeout -e AMQP_URL=amqp://rabbitmq:badport/ \
        "$role" 15 parquet-service "$role" || code=$?
    echo "$role startup failure exit $code"
    [[ $code == 1 ]]
done
compose up -d --no-build --wait worker housekeeper
"$DOTNET_ROOT/dotnet" test --project tests/ParquetService.IntegrationTests --no-restore -- --filter-class "*FailureTests"
