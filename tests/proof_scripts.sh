#!/usr/bin/env bash
# Exercise the proof runner's failure paths without Docker or large inputs.
set -euo pipefail
cd "$(dirname "$0")/.."
scratch=$(mktemp -d "$PWD/.tools/tmp/parquet-net10-runner.XXXXXX")
trap 'find "$scratch" -depth -delete' EXIT
export DOTNET_ROOT="$scratch" COMPOSE="$scratch/compose"

cat > "$scratch/dotnet" <<'EOF'
#!/usr/bin/env bash
set -eu
echo "$PROOF_DATA" > "$DOTNET_ROOT/path"
echo "$1 ${CSV_MIB:-none}"
if [[ $1 == run ]]; then
    touch "$PROOF_DATA/large.csv"
elif [[ ${fail_test:-} ]]; then
    echo "csv 100 1 90 0.10 0.20 310000000 123456" > "$PROOF_DATA/results"
    exit 2
fi
EOF
cat > "$scratch/compose" <<'EOF'
#!/usr/bin/env bash
if [[ $3 == up ]]; then
    [[ $GRAFANA_PORT == 43000 && $OTLP_PORT == 44318 && $OTEL_EXPORTER_OTLP_ENDPOINT == http://otel-lgtm:4318 ]] || exit 4
    [[ " $* " == *" otel-lgtm "* ]] || exit 5
fi
if [[ $3 == down && ${fail_down:-} ]]; then exit 3; fi
EOF
chmod +x "$scratch/dotnet" "$scratch/compose"

unset CSV_MIB
for proof in telemetry rabbit_loss broken_line; do
    [[ $(bash scripts/integration.sh "$proof") == 'test none' ]]
done
[[ $(bash scripts/integration.sh kill_worker) == $'run 500\ntest 500' ]]
[[ $(CSV_MIB=32 bash scripts/integration.sh kill_worker) == $'run 32\ntest 32' ]]
code=0
fail_down=1 bash scripts/integration.sh kill_worker > /dev/null || code=$?
[[ $code == 3 && ! -e $(cat "$scratch/path") ]]
code=0
fail_test=1 bash scripts/integration.sh large > "$scratch/log" || code=$?
[[ $code == 2 && ! -e $(cat "$scratch/path") ]]
grep -qx 'csv 100 1 90 0.10 0.20 310000000 123456' "$scratch/log"
echo 'Proof size, cleanup and failure output checks passed'
