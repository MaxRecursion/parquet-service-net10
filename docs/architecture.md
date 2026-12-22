# From upload to Parquet

For a new upload, HTTP 202 means the input is stored and the job committed.
The client can follow the returned `Location` even while RabbitMQ is offline.
A successful job points to one Parquet object. The API checks the caller's
access again before streaming that object back.

```mermaid
flowchart LR
  C[Client] -->|submit, poll, download| A[ASP.NET Core API]
  A -->|multipart input| S[(S3)]
  S -->|result stream| A
  A -->|receipt, history, grants| P[(Postgres)]
  P -->|due outbox rows| H[Housekeeper]
  H -->|confirm, recover, resend| P
  H -->|expire and sweep| S
  H -->|mandatory publish| R[RabbitMQ]
  R -->|conversions| W[Worker]
  W -->|claim, renew, finish| P
  W <-->|input and result| S
  W <-->|private scratch files| D[Converter child]
  R -->|parquet.events| E[Subscribers]
```

[Program.cs](../src/ParquetService/Program.cs) selects a role in one .NET 10
image. The long-running roles are `api`, `worker` and `housekeeper`. The worker
starts `parquet-service convert` for each claim. The same executable handles
migrations, administration and the Compose health check.

## Four rules

1. **Postgres owns job state.** A dispatch carries a `job_id`, correlation ID
   and trace context. A worker must claim the row before it can act.
2. **State and outgoing messages commit together.** The transaction that
   changes a job also inserts any resulting message into `outbox`.
3. **Losing RabbitMQ loses no job.** The service can rebuild the topology,
   retry pending publications, redispatch queued work and recover expired leases.
4. **Stream files.** The API and worker reuse upload buffers. The converter
   iterates records and uses disk for intermediate files. Two memory risks
   remain. The CSV header can be as large as the input, and the XLSX reader
   retains shared strings. `XLSX_MAX_UNCOMPRESSED_BYTES` caps the expanded
   workbook at 3 GiB by default. See [the port limits](plan.md) §4.6.

## Receipt

Kestrel listens on port 8000. [Endpoints.cs](../src/ParquetService/Api/Endpoints.cs)
authenticates `POST /v1/conversions`, checks the media type and query options,
then checks for an idempotent replay. A matching client, idempotency key and request
metadata return the existing job without comparing file bytes. For a new
job the API checks declared size, client and global capacity, an upload
slot and the submit budget before reading the body. Slots are local to one
process. Postgres shares both rate buckets and backlog counts across replicas.

[Storage.cs](../src/ParquetService/Storage.cs) reads `HttpRequest.BodyReader`,
enforces the byte limit as data arrives, computes SHA-256 and sends up to
16 MiB per S3 part to `inputs/{id}`. It attempts to abort an unfinished upload
on error. Only after S3 completes does `Jobs.CreateAsync` take transaction
lock 714128, repeat the replay and capacity checks, and commit the `QUEUED`
row, dispatch and `received` event. A losing replay or known rejection
deletes the extra input. If the commit result is uncertain, the API leaves
the object for reconciliation.

## Which attempt can finish?

```mermaid
stateDiagram-v2
  [*] --> QUEUED: receipt
  QUEUED --> RUNNING: claim when due
  RUNNING --> SUCCEEDED: verified output uploaded
  RUNNING --> QUEUED: transient fault or expired lease with retries left
  RUNNING --> FAILED: bad input, crash, timeout or exhausted retries
  FAILED --> QUEUED: admin requeue with retained input
```

[Jobs.cs](../src/ParquetService/Jobs.cs) makes the claim a conditional update.
It increments `attempt`, records the worker, sets a 90-second lease and saves
the exact argument list in `jobs.command` in the same transaction as `started`.
The worker renews every 30 seconds. Both renewal and finish require the same
job ID, attempt number and `RUNNING` state.

[Worker.cs](../src/ParquetService/Worker.cs) downloads the input into a private
directory under `/scratch`. The child has 900 seconds and the whole job has
1,500 seconds. The worker reads `report.json` and uploads `output.parquet` to
`results/{id}/attempt-{attempt}.parquet`. A late attempt cannot overwrite a
newer result or change its database row. The worker removes a rejected
attempt's output when it knows the finish lost the race.

A retryable fault or lease expiry on attempt 1 or 2 schedules a new dispatch
after 30 or 60 seconds respectively. Both `queued_at` and the outbox due time
enforce the delay. Attempt 3 ends automatic retries. Manual requeue preserves
the attempt count and requires a retained input. Private replay leaves state
unchanged. See the [runbook](runbook.md#job-errors-and-replay).

## Conversion on disk

The [reader](add-a-format.md) yields source line numbers and strings from
CSV, XLSX or JSON-wrapped CSV. `Normalise.Run` checks headers and row widths,
skips empty records and writes a fixed UTF-8 dialect with a line column.
DuckDB reads explicit string columns with empty fields as nulls.
`Types.Decide` validates overrides and tests inference candidates across all
rows. `Parquet.Write` writes Zstandard-compressed Parquet with `job_id`,
`source_sha256` and `service_version` metadata. The child reads back the row
count before reporting success. DuckDB's file access is restricted to the
job directory and automatic extension installation and loading are disabled.

## Delivery and recovery

[Housekeeper.cs](../src/ParquetService/Housekeeper.cs) runs three independent
loops. The delays below apply between passes.

| Delay | Work |
| --- | --- |
| 1 second | Lock up to 100 due outbox rows with `FOR UPDATE OF outbox SKIP LOCKED`. Publish with mandatory routing and publisher confirms. Set `sent_at` only on confirmation. On failure defer the row five seconds and end the batch. |
| 15 seconds | Recover expired leases. If a live probe finds zero ready messages in `conversions`, redispatch queued jobs with neither an unsent row nor a send in the last minute. A failed probe does not authorize resend. |
| 10 minutes | Expire successful inputs after one day, failed inputs and results after seven days. Sweep unreferenced objects older than an hour, abort multipart uploads older than a day and purge sent outbox rows older than a week. Keep the append-only `job_events` history. |

A crash after confirmation but before commit can duplicate a message.
[Messaging.cs](../src/ParquetService/Messaging.cs) routes dispatches through
the default exchange to the durable quorum queue `conversions` with prefetch
one and delivery limit five. The worker acknowledges valid duplicates even
when no claim is possible. The worker rejects malformed messages without
requeue. RabbitMQ sends these and deliveries that exceed the limit to
`conversions.dead` via the default exchange.

Terminal transitions publish `conversion.succeeded` or `conversion.failed`
on the durable topic exchange `parquet.events`. The quorum queue
`conversions.events` binds `conversion.*` with a seven-day message TTL.
Subscribers should bind their own queues, tolerate duplicates and reconcile
against API history after a broker wipe. The resend loop repairs queued
work only. It does not recreate lost completion events.

## Deployment and tracing

Compose exposes the API at `http://127.0.0.1:38000`. On kind, Traefik routes
`http://127.0.0.1:38080` to two API replicas. The [Helm chart](../deploy/helm/parquet-service)
runs migrations before install and upgrade. KEDA scales workers from one to
four. On SIGTERM the worker stops intake and drains the active delivery.
The host allows 1,190 seconds within the 1,200-second termination grace period.

Follow `correlation_id` and `trace_id` from the request through dispatch
`publish`, worker `convert` and completion `publish`. Setting
`OTEL_EXPORTER_OTLP_ENDPOINT` enables HTTP/protobuf export of spans, service
logs and eight metrics. With export off, the service still propagates W3C
trace context. See the [demo](demo.md), [measurements](benchmarks.md) and
[decision records](adr/).
