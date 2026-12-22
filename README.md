# Convert a file to Parquet with .NET 10


Submit one CSV, XLSX or JSON-wrapped CSV. The API accepts the upload, then a worker
writes one Parquet file.

**New here? Start with [how to use it](docs/usage.md).**

See [architecture](docs/architecture.md), [decisions](docs/adr),
[operations](docs/runbook.md), [formats](docs/add-a-format.md),
[measurements](docs/benchmarks.md) and the [demo](docs/demo.md).

## Quick start

From the repository root, use Bash, Docker with Compose, make, curl, jq and
OpenSSL. The installer supports macOS arm64 and Linux x86-64. It verifies the
pinned SDK, kind, Helm and kubectl downloads. Restore uses the NuGet lock files.

```sh
make tools
make restore
```

Choose one local stack. Both use demo credentials and loopback HTTP.
Keep the terminal private and shell tracing off. Use the same shell for
the examples so the key stays in memory.

### Compose

```sh
compose() {
  if docker compose version >/dev/null 2>&1; then
    docker compose -p parquet-net10 "$@"
  else
    docker-compose -p parquet-net10 "$@"
  fi
}
make up
base=http://127.0.0.1:38000
key=$(compose run --rm -T api admin create demo)
```

Grafana is at http://127.0.0.1:33000. After the examples, `make down`
stops the stack. Named volumes persist, so reuse the saved key on restart.

### kind

The kind CI job needs a public repository's 4 vCPU / 16 GB runner or a larger runner.
For a private repository, change the kind job’s `runs-on` to a larger runner label.

`make cluster` stops Compose and installs the local chart and gateway.
Allow time for the first image pulls.

```sh
make cluster
base=http://127.0.0.1:38080
export KUBECONFIG="$PWD/.tools/kubeconfig" KUBECACHEDIR="$PWD/.tools/kube-cache"
key=$(.tools/bin/kubectl -n parquet exec deploy/api -- parquet-service admin create demo)
```

Run `make cluster-down` after the examples to delete the demo cluster.

## Integration guide

Open `$base/docs` for Swagger UI or `$base/openapi.json` for the schema.
Set the variables once, then
pick a request. Each sets `job` to its own ID. Send raw bytes without multipart framing.

```sh
url="$base/v1/conversions"
auth="X-API-Key: $key"

# CSV
job=$(printf 'id,amount\n1,3.50\n' | curl -fsS -H "$auth" -H 'Content-Type: text/csv' \
  -H 'X-Correlation-ID: batch-42' --data-binary @- "$url" | jq -er .id)

# XLSX (small test workbook)
job=$(curl -fsS -H "$auth" -H 'Expect: 100-continue' \
  -H 'Content-Type: application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' \
  --data-binary @tests/ParquetService.Tests/openpyxl.xlsx "$url" | jq -er .id)

# JSON (or set encoding to base64 and data to a base64 string of CSV bytes)
job=$(curl -fsS -H "$auth" -H 'Content-Type: application/json' \
  --data-binary '{"filename":"sample.csv","encoding":"text","data":"id,amount\n1,3.50\n"}' \
  "$url" | jq -er .id)
```

A successful POST returns 202 with a job ID and a relative `Location`.
The worker validates the file asynchronously. URL-encode query values.
Defaults are `header=true` and `types=infer`. Try `header=false` for generated
names, `types=text` to keep strings, or `columns` with a JSON object such as
`{"id":"VARCHAR"}` for overrides. Use `date_format` and `timestamp_format`
for strptime patterns, `sheet` for an exact XLSX tab name and `delimiter=tab`
for tab-separated CSV. For non-UTF-8 CSV bytes use `?encoding=windows-1252`. Omit this query
parameter for JSON text. Poll the returned Location and download on success.

```sh
while [ -n "$job" ]; do
  response=$(curl -fsS -H "$auth" "$url/$job") || break
  case $(printf '%s' "$response" | jq -r .state) in
    QUEUED|RUNNING) sleep 2 ;;
    SUCCEEDED) curl -fsS -H "$auth" "$url/$job/result" -o "parquet-net10-$job.parquet"; break ;;
    *) printf '%s\n' "$response" | jq .error; break ;;
  esac
done
```

Send an optional `X-Correlation-ID` (1–128 printable ASCII characters) to
find a request in logs, problems and the submitted job. The API generates a
replacement for missing or invalid IDs. Use a non-secret identifier.

List your own and granted jobs with `GET /v1/conversions?limit=20`.
Pass `next_cursor` as `cursor` until it is null. Results expire after seven
days. On a failed job, inspect `error.code`, `line`, `column` and `hint`.
HTTP failures use `application/problem+json`. See the [runbook](docs/runbook.md)
for actions by code.

## Access and upload limits

Send the client secret in `X-API-Key`. For large uploads to `POST /v1/conversions`,
send `Content-Length` and `Expect: 100-continue`. Wait for HTTP 100 before sending
the file. If the server sends a final response first, skip the upload. A proxy
may start forwarding the body after a timeout. The API also counts bytes as it
reads, including for chunked requests.

Use one `Idempotency-Key` per logical submission, scoped to the client. Choose
1–255 printable Latin-1 characters. On retry, keep the options, filename and
`Content-Type` including its parameters unchanged. A match returns 202 with the
current job, its original `Location`, `Idempotent-Replayed: true` and
`Connection: close`. A mismatch returns 422. The API skips body comparison,
so choose a new key when the data changes.

On 429 or 503, wait the number of seconds in `Retry-After`. The API defaults
to 734003200 bytes per upload (`MAX_UPLOAD_BYTES`), 200 unfinished jobs across
the service (`MAX_UNFINISHED_JOBS`) and 8 simultaneous uploads per API process
(`UPLOAD_SLOTS`). Each upload buffer grows as bytes arrive and is reused for
the next part. Budget enough API memory for `UPLOAD_SLOTS × 16 MiB` plus
the runtime and other request handling.

## Administration

Run `parquet-service admin` followed by a command below in the service environment.
With `make up` running, use a private terminal and replace `COMMAND` with
one of the commands in this list. Replay uses a separate worker, described below.
Use the `compose` function from the quick start.

```sh
compose run --rm -T api admin COMMAND
```

- `create CLIENT` creates the client if needed and issues a key. Save the secret
  securely when it prints. Only its SHA-256 digest is stored.
- `list` shows key IDs, clients, creation times and revocation times. Record the
  old ID, run `rotate CLIENT`, deploy the new secret and run `revoke OLD_KEY_ID`.
  Both keys work during rotation. Each client has two active slots.
- `grant READER OWNER` lets the reader view the owner's history, jobs and
  results. `ungrant READER OWNER` removes that access.
- `limits CLIENT SUBMIT READ MAX` takes positive integers. Defaults are 10
  submissions and 120 reads per minute, with 20 unfinished jobs. The two
  Postgres token buckets start full and refill continuously across API replicas.
- `objects PREFIX` lists every matching object key, one per line.
- `requeue JOB` dispatches a failed job again if storage still has its input.

### Replay a job

Replay needs a recorded command and the original input. It runs the command
locally in a new private directory named after the job and leaves the job
unchanged. Use a disposable worker with disk-backed scratch. The command may
allow DuckDB half the worker's 4 GiB. Running it in the live API could exhaust
the API's 512 MiB, which also covers its memory-backed scratch.

For just the exit status, set `job` to the job ID. Replay returns the
child's exit code, including 128 plus the signal number (137 for SIGKILL).

```sh
compose run --rm --no-deps -T -w /scratch worker admin replay "$job"
```

To inspect files, start a fresh worker shell instead. Pass the job ID into
the shell. The scratch files are removed when the container exits.

```sh
compose run --rm --no-deps -e job="$job" -w /scratch --entrypoint sh worker
parquet-service admin replay "$job"
echo "$?"
ls -l "$job"
cat "$job/report.json"
exit
```

## Future identity provider

Replace `ApiKeys` in `src/ParquetService/Api/Endpoints.cs` with an `IAuthenticator` implementation
that accepts bearer tokens. Verify the JWT signature using the provider's
trusted keys and check issuer, audience and validity period. Map the verified
issuer and subject to a local client. Keep the read debit, client limits and
`Principal` result so routes and grants continue to use local IDs.
