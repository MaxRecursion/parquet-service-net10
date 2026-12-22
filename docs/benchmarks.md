# Conversion measurements

These runs used .NET 10 on Apple Silicon with Docker via Colima (6 CPUs,
12 GiB). The full-size run kept the API below 300 MB with each format
uploaded separately. These observations describe one machine. Concurrent
full-size uploads and production resource settings remain unmeasured.

The [plan](plan.md) records the runs in phases c, e and f. From the repository
root, use the [quick start](../README.md#quick-start) prerequisites and
check disk space before generating data. Finish Compose proofs before
starting kind. Each Compose proof uses its own temporary project.

## Compose · proof 3 (full size)

On 2026-12-21, `make proof PROOF=large` ran at the defaults with OTLP enabled
and otel-lgtm running. The API limit was 512 MiB and the worker limit was 4 GiB.
All three jobs succeeded on attempt 1. The maximum API peak was 141,844,480
bytes, below the 300,000,000-byte bound. The phase e review repeated the
full-size proof and reported an API peak of at most 144,093,184 bytes.
The table shows the original run only.

| Input | Input bytes | Rows | Output bytes | Upload to 202 (s) | Upload to success (s) | API peak (bytes) | Worker peak (bytes) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| CSV | 524,288,000 | 511,999 | 393,561,981 | 3.03 | 10.87 | 104,390,656 | 1,860,612,096 |
| Base64 JSON | 699,050,722 | 511,999 | 393,561,981 | 4.21 | 15.17 | 141,537,280 | 1,860,612,096 |
| XLSX | 164,475,496 | 85,000 | 164,120,208 | 0.77 | 6.95 | 141,844,480 | 1,860,612,096 |

Each upload ran after the previous job completed. Peaks are cumulative across
the three jobs, so the worker peak set by CSV also appears in the next two rows.

## Compose · proof 3 (reduced scale)

On 2026-12-20 the Compose API had a 512 MiB limit and the worker had 4 GiB.
Telemetry export was off pending phase e.
One upload ran at a time, in the order shown. Each succeeded on attempt 1.
The API stayed below 300,000,000 bytes at this scale. Disk space limited this first
run to the smaller inputs.

| Input | Input bytes | Rows | Output bytes | Upload to 202 (s) | Upload to success (s) | API peak (bytes) | Worker peak (bytes) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| CSV | 31,457,280 | 30,719 | 23,617,353 | 0.51 | 2.04 | 60,530,688 | 273,903,616 |
| Base64 JSON | 41,943,094 | 30,719 | 23,617,353 | 0.26 | 1.27 | 67,387,392 | 353,759,232 |
| XLSX | 30,960,823 | 16,000 | 30,902,431 | 0.19 | 2.72 | 74,670,080 | 408,907,776 |

The phase c review repeated the reduced run. API peaks were 61,902,848 bytes for CSV,
68,128,768 for JSON and 72,269,824 for XLSX. All three jobs succeeded on attempt 1
with the same row and byte counts as above.

## Reproducing proof 3

Run `CSV_MIB=30 XLSX_ROWS=16000 scripts/proof_large.sh` to repeat the
reduced workload with export now on. With no overrides, `scripts/proof_large.sh`
generates a 500 MiB CSV, a base64 JSON envelope around the same CSV and
an 85,000-row XLSX of at least 150 MiB. The XLSX uses inline strings. Workbooks with large shared string tables can use more memory.

[ProofTests.Large](../tests/ParquetService.IntegrationTests/ProofTests.cs)
starts its stopwatch before upload. The first reading includes parsing the
202 response, checking the input length and deleting the local input.
Time to success includes queueing, conversion, result upload and polling
every half second. Peaks are cumulative cgroup v2
`memory.peak` readings per container, including page cache and child processes.
Later readings can reflect earlier jobs. The proof runner removes the
temporary data and volumes on exit. No benchmark inputs are tracked.

## Compose · recovery

On 2026-12-20 proof 4 (`scripts/proof_kill_worker.sh`) killed the worker
with SIGKILL while its converter was processing a 100,663,296-byte CSV.
This reduced run used 96 MiB. Repeat with `CSV_MIB=96 scripts/proof_kill_worker.sh`.
The default is 500 MiB.
Attempt 2 succeeded with 98,303 rows and exactly one result object.

The review reran proof 4 at the 500 MiB default. Attempt 2 produced 511,999 rows,
the expected six events and only `attempt-2.parquet`. To fit the available disk,
the run used a 1,500 MiB tmpfs volume for SeaweedFS and raised its memory limit
to 2 GiB. Worker scratch storage and the worker memory limit stayed unchanged.

Proof 5 (`scripts/proof_rabbit_loss.sh`) stopped RabbitMQ and deleted its
volume. Both five-byte CSV jobs succeeded on attempt 1. The first job had
a confirmed dispatch before the wipe and received another. The second
was accepted during downtime. Phase e repeated both recovery proofs with
OTLP enabled and the default CSV size for proof 4. Phase g repeated proof 5.
The recovery runs recorded outcomes. Per-job timings, output sizes and
memory peaks were not measured.

## Kubernetes (kind)

On 2026-12-22, `make cluster` took 216.27 s on arm64 Colima with 6 CPUs and
12 GiB. The single kind v0.33.0 node ran Kubernetes v1.36.4. The local Helm
values give each worker 750m CPU and 1 GiB of memory. These runs used the
.NET 10 image and Traefik v3.8.3 at `http://127.0.0.1:38080`. Memory peaks
and output sizes were not measured on kind.

Run `make cluster`, then pick one command below. Start each run with one
Running worker, none terminating and no QUEUED or RUNNING jobs. Finish
with `make cluster-down`. The [kind runner](../scripts/proof_kind.cs)
times deletion from just before the delete request through terminal status,
row-count verification and the S3 listing. The slow upload time ends at the
HTTP response. Proof 7 checks response order only.

Each case ran once in phase f. The [demo](demo.md) uses a smaller kill
input, for which there is no kind measurement. No independent fresh-cluster
rerun or alternative scale-down window was measured here.

| Proof | Command | Observed result |
| --- | --- | --- |
| 4 | `make kind-proof PROOF=kill` | Force-deleted the worker during conversion of a 500 MiB CSV. Attempt 2 succeeded with 511,999 rows. Only `attempt-2.parquet` existed 141.8 s after deletion. |
| SIGTERM | `make kind-proof PROOF=term` | Deleted the worker normally with the converter active on the same workload. Attempt 1 succeeded with 511,999 rows. Only `attempt-1.parquet` existed 11.2 s after deletion. |
| 6 | `make kind-proof PROOF=slow` | Sent 786,435 bytes at about 8 KiB/s. HTTP 202 arrived after 96.2 s. Attempt 1 succeeded with 393,216 rows. |
| 7 | `make kind-proof PROOF=limits` | With `Expect: 100-continue` and no body sent, the first responses were 413 for 734,003,201 declared bytes and 429 for 1,024 bytes after using the one submission per minute. Neither was preceded by 100. Early rejection through a proxy remains best effort. |

Proof 10 (`make kind-proof PROOF=scale`) submitted ten 25,165,910-byte CSV
files concurrently. All ten requests returned 202 with distinct Locations. Every job succeeded on
attempt 1 with 262,144 rows. KEDA 2.21.2 counts unacknowledged messages.
The [HPA policy](../deploy/helm/parquet-service/templates/scaling.yaml)
stabilizes scale-down for 75 s and removes at most one pod per 60 s.
This keeps a short burst from reversing the scale-up inside the first
60-second policy window.
The runner sampled ready workers every three seconds, so these times show
when it first observed each count.

| Elapsed (s) | 0.0 | 18.4 | 107.7 | 166.3 | 227.9 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Ready workers | 1 | 4 | 3 | 2 | 1 |
