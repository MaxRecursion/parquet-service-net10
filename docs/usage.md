# How to use the Parquet conversion service

You send one CSV, XLSX or JSON-wrapped CSV file. You get back one Parquet file.
This guide covers everyday use. The [README](../README.md) has the full
reference and the [runbook](runbook.md) covers problems.

## 1. Before you start

You need macOS on Apple silicon or Linux on x86-64, with Bash, Docker with
Compose, make, curl, jq and OpenSSL. The stack listens on this machine only
and uses demo passwords, so do not expose it to a network.

```sh
git clone https://github.com/MaxRecursion/parquet-service-net10.git
cd parquet-service-net10
make tools
make restore
```

`make tools` installs the pinned .NET SDK, kind, Helm and kubectl inside the
repository. Nothing is installed system-wide.

## 2. Start the service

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
curl -fsS "$base/healthz"
```

| What | Where |
|---|---|
| API | http://127.0.0.1:38000 |
| Interactive API page | http://127.0.0.1:38000/docs |
| Dashboards (Grafana) | http://127.0.0.1:33000 |

## 3. Get an API key

```sh
key=$(compose run --rm -T api admin create demo)
auth="X-API-Key: $key"
url="$base/v1/conversions"
```

The key is shown once. The service stores only a hash of it, so save it in a
password manager if you want to use it again. A client can have two active keys. If `create`
says to revoke one first, use `list` and `revoke` (section 8).

## 4. Convert a file

Three steps: upload, wait, download. Replace `data.csv` with your file.

```sh
job=$(curl -fsS -H "$auth" -H 'Content-Type: text/csv' -H 'Expect: 100-continue' \
  --data-binary @data.csv "$url" | jq -er .id)

while :; do
  state=$(curl -fsS -H "$auth" "$url/$job" | jq -er .state) || break
  case $state in QUEUED|RUNNING) sleep 2 ;; *) break ;; esac
done
echo "$state"

curl -fsS -H "$auth" "$url/$job/result" -o data.parquet
```

Send the file as the raw request body, not as a form upload. For other
formats change the `Content-Type`:

| File | Content-Type |
|---|---|
| CSV | `text/csv` |
| Excel `.xlsx` | `application/vnd.openxmlformats-officedocument.spreadsheetml.sheet` |
| JSON wrapper | `application/json` |

The JSON wrapper looks like this. Use `"encoding":"base64"` to send the CSV
bytes as base64.

```json
{"filename": "sample.csv", "encoding": "text", "data": "id,amount\n1,3.50\n"}
```

Old `.xls` workbooks are not accepted. Save them as `.xlsx` first.

## 5. Change how a file is read

Add options to the upload address, for example `"$url?delimiter=tab&types=text"`.

| Option | Use it when |
|---|---|
| `header=false` | The first row is data. Column names are generated. |
| `types=text` | Every column should stay a string. |
| `columns={"id":"VARCHAR"}` | Some columns need a set type. URL-encode the value. |
| `date_format`, `timestamp_format` | Dates use a custom strptime pattern. |
| `sheet=NAME` | The workbook has several tabs. |
| `delimiter=tab` | The CSV is tab-separated. |
| `encoding=windows-1252` | The CSV bytes are not UTF-8. |

## 6. When a conversion fails

```sh
curl -sS -H "$auth" "$url/$job" | jq '{state, error}'
```

The error gives a code, and often a line, a column and a hint. It never quotes
your data. Fix the file and upload it again. The
[runbook](runbook.md#job-errors-and-replay) lists every code with the action
to take.

## 7. Limits

| Limit | Default |
|---|---|
| Upload size | 700 MiB (734,003,200 bytes) |
| Uploads per minute, per client | 10 |
| Status and download requests per minute, per client | 120 |
| Unfinished jobs per client | 20 |
| Unfinished jobs across the service | 200 |
| Result kept for | 7 days |

A `429` or `503` reply has a `Retry-After` header: wait that many seconds. To
retry an upload safely, send the same `Idempotency-Key` header and options each
time. You get the original job back instead of a second one.

## 8. Manage clients

```sh
compose run --rm -T api admin list
```

| Command after `admin` | What it does |
|---|---|
| `create CLIENT` | Issues a key, creating the client if needed. |
| `rotate CLIENT` | Issues a second key so you can switch without downtime. |
| `revoke KEY_ID` | Turns a key off. `list` shows the IDs. |
| `limits CLIENT SUBMIT READ MAX` | Changes a client's limits. |
| `grant READER OWNER`, `ungrant READER OWNER` | Lets one client see another's jobs. |
| `requeue JOB` | Runs a failed job again while its input is still stored. |

`replay` and `objects` are covered in the [README](../README.md#administration).

## 9. Stop or reset

```sh
make down
```

Your jobs, files and keys are kept in Docker volumes and return with
`make up`.

## 10. Run it on Kubernetes instead

`make cluster` builds a local kind cluster with a gateway and autoscaling, and
serves the API at http://127.0.0.1:38080. It stops Compose first. Create a key
with:

```sh
export KUBECONFIG="$PWD/.tools/kubeconfig"
key=$(.tools/bin/kubectl -n parquet exec deploy/api -- parquet-service admin create demo)
```

Sections 4 to 7 then work with `base=http://127.0.0.1:38080`. Remove the
cluster with `make cluster-down`.
