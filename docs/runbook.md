# Conversion operations

Set up the `compose` function, `base` and `key` from the [Compose quick start](../README.md), then set
`job` to the UUID and define the request variables.

```sh
url="$base/v1/conversions"
auth="X-API-Key: $key"
```

Keep input, reports and credentials private. Use the correlation ID to search
Grafana at http://127.0.0.1:33000. Check HTTP problems by code, even when
different problems share a status. For a failed conversion inspect the job's
error code, line and column before replaying.

```sh
# Status and history
curl -sS -H "$auth" "$url/$job" | jq '{state,attempt,correlation_id,error}'
curl -sS -H "$auth" "$url?limit=20" | jq '.items[] | {id,state,attempt}'
# Access
compose run --rm -T api admin list
# Health and logs
curl -fsS "$base/healthz"
compose ps -a
compose logs --since 30m api worker housekeeper
compose exec -T postgres pg_isready -U parquet
compose logs --tail 50 seaweedfs
# Broker
compose exec -T rabbitmq rabbitmq-diagnostics alarms
compose exec -T rabbitmq rabbitmqctl list_queues name messages_ready messages_unacknowledged consumers
# Database
compose exec -T postgres psql -U parquet <<'SQL'
SELECT id,state,attempt,lease_until,queued_at FROM jobs
 WHERE state IN ('QUEUED','RUNNING') ORDER BY queued_at LIMIT 20;
SELECT error_code,count(*) FROM jobs WHERE finished_at > now()-interval '30 minutes'
 GROUP BY error_code;
SELECT id,job_id,available_at,last_error FROM outbox WHERE sent_at IS NULL ORDER BY id LIMIT 20;
SQL
```

A healthy Kestrel process returns `"ok"` even if dependencies are down.
Check the `migrate` exit status and the Postgres probe separately. A worker
can finish its active attempt during a broker restart. Check the lease before
assuming it has stalled. For `Download audit failed`, reconcile the request ID
and job with access logs. The client may already have received all bytes.

## Grafana alerts

Rules are provisioned in deploy/compose/alerts.yaml. Configure a contact point for paging.

| Rule | What to run and check |
|---|---|
| Oldest queued job over ten minutes | Run Database and Broker above. Compare due jobs with ready messages and consumers. Check worker health, disk and leases. Restore consumers and watch the oldest job advance. |
| Failure ratio rising above 5% (15 min) | Failed conversions exceed 5% of non-retry outcomes and the previous 15-minute ratio. Run Database, then Status and logs. Group by error code before deciding whether to repair infrastructure or contact the producer. |
| Dead letters present | Run Broker. Inspect the conversions.dead count. Malformed deliveries are rejected without a log line, so inspect them in that queue; use worker logs for repeated connection losses. Check the authoritative job state before intervention. Never blindly republish the queue. |
| Outbox stalled for over two minutes | Run Database, Broker and logs. Check due times, housekeeper connectivity, broker alarms and routes for missing confirms. Restore connectivity and watch unsent rows drain. Leave sent_at to the relay. |

## HTTP problems

Run Status for a known job or retry the relevant [README request](../README.md)
after the indicated correction. For 429 and 503 honor Retry-After in seconds.
Keep the original idempotency key for unchanged retries.

| Code | HTTP | Meaning and action |
|---|---|---|
| `unauthenticated` | 401 | Missing or revoked key. Run Access and verify X-API-Key against the active client. |
| `not_found` | 404 | Unknown route or invisible job. Check Location, UUID and owner grants with History. |
| `method_not_allowed` | 405 | Wrong verb. Compare with `curl -fsS "$base/openapi.json" \| jq '.paths'`. |
| `invalid_option` | 400 | Check query names, duplicates, idempotency header and option syntax. Retry without options. Also possible during conversion for incompatible encoding or date patterns. |
| `invalid_page` | 400 | Run History with limit 1–100 and the returned UUID cursor. |
| `idempotency_key_reused` | 422 | Different options, filename or Content-Type (including parameters such as charset). Restore the original request or use a fresh key. |
| `body_too_large` | 413 | Compare the request size (for the README workbook, `wc -c < tests/ParquetService.Tests/openpyxl.xlsx`) against 734003200 bytes including any wrapper. Split the input. |
| `unsupported_media_type` | 415 | Verify Content-Type against the three upload examples. Remove multipart framing. |
| `unsupported_excel_format` | 415 | Legacy or binary workbook detected by MIME or later by content. Save as XLSX and resubmit. |
| `result_unavailable` | 409 | Job has no successful output. Run Status and wait or inspect the failure. |
| `result_expired` | 410 | Output retention elapsed. Check output_deleted_at and submit again with a fresh key. |
| `disconnected` | 400 | Upload interrupted. Check Kestrel’s 240 B/s minimum, proxy deadlines and resend the entire file. |
| `too_many_unfinished_jobs` | 429 | Client backlog full. Run History and wait for completions. |
| `rate_limited` | 429 | Read or submit bucket empty. Slow polling or submissions. |
| `service_busy` | 503 | Global backlog full. Run Database and Broker to check drainage. |
| `uploads_busy` | 503 | API process has no free upload slots. Reduce parallel transfers and check Health. |
| `storage_unavailable` | 503 | S3 operation failed. Run Health and check bucket, credentials and free space. |
| `database_unavailable` | 503 | Postgres operation failed. Run Health and Database, check migrations and connections. |
| `internal_error` | 500 | Unexpected exception. Run logs and escalate with correlation ID and time. For converter exit 3 inspect the private replay report. |

## Job errors and replay

For each code below run Status, then replay if diagnosis requires the original.
A converter input error ends the attempt immediately. Submit corrected bytes
with a new idempotency key. Storage and database failures above can also end a job after retries.

| Code | Meaning and action |
|---|---|
| `empty_file` | No nonempty rows. Check the selected sheet or export. |
| `csv_malformed` | Bad quoting or oversized field. Check the reported record and closing quotes. |
| `csv_field_count` | Width differs from header. Check for missing separators or unquoted delimiters. |
| `row_too_large` | Over 1,048,576 cell characters in a row. Check quoting and split long records. |
| `delimiter_suspected` | Single header looks separated. Try delimiter=tab or the actual separator. |
| `invalid_encoding` | Bytes fail decoding. Check source charset and set encoding accordingly. |
| `empty_column_names` | Fill blank header cells or set header=false. |
| `duplicate_column_names` | Rename repeated headers, including case variants. |
| `invalid_column_names` | Strip NUL characters from headers. |
| `unknown_columns` | Compare columns overrides with actual header names. |
| `value_does_not_fit` | Check the reported line and column against type, range and scale. Correct the source or override. |
| `json_invalid` | Verify one object with encoding and data strings plus optional filename. Check escapes and text/base64 mode. |
| `json_invalid_base64` | Check alphabet and padding. Regenerate from original CSV bytes. |
| `sheet_not_found` | Check exact workbook tab name or omit sheet. |
| `xlsx_cells_beyond_header` | Data extends past the header. Add missing column names or remove stray cells. |
| `xlsx_invalid` | Invalid workbook archive or XML. Open and re-export as XLSX. |
| `workbook_too_large` | Expanded archive exceeds the safety cap. Split sheets into smaller workbooks. |
| `conversion_timeout` | Child exceeded 15 minutes or the job exceeded 25 minutes. Check CPU and storage latency and split the file. |
| `converter_crashed` | Unexpected child exit or missing report. Check exit code, memory and scratch disk. Replay privately. |
| `attempts_exhausted` | Final lease expired. Check worker restarts and database reachability before requeue. |

Replay needs a recorded claim and retained input (one day after success,
seven after failure). Use a fresh writable directory on disk. This example
uses the worker's scratch mount and leaves the job unchanged.

```sh
compose run --rm --no-deps -e job="$job" -w /scratch --entrypoint sh worker
# Inside the disposable shell
parquet-service admin replay "$job"
echo "$?"
ls -l "$job"
cat "$job/report.json"
exit
```

Replay downloads input and executes jobs.command in the UUID directory.
Exit 0 creates output.parquet, 2 indicates input errors and 3 an internal
error. Exit 1 means replay itself failed (unknown job, expired input, existing
directory or S3 error). On Linux, a signal death returns
128 plus the signal number. For example, 137 means SIGKILL.
Check for an out-of-memory kill. A crash can leave no report. Inspect before exiting the shell.
After fixing an operational cause, dispatch a retained FAILED job again
from the host with `compose run --rm -T api admin requeue "$job"`.
Poll Status. Expired inputs require a new upload.
