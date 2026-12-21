# Parquet conversion service on .NET 10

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
Use `docker-compose` if that is your installed Compose command.

```sh
docker compose -p parquet-net10 run --rm -T api admin COMMAND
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
- `requeue JOB` dispatches a failed job again if storage still has its input.

### Replay a job

Replay needs a recorded command and the original input. It runs the command
locally in a new private directory named after the job and leaves the job
unchanged. Use a disposable worker with disk-backed scratch. The command may
allow DuckDB half the worker's 4 GiB. Running it in the live API could exhaust
the API's 512 MiB, which also covers its memory-backed scratch.

For just the exit status, replace `JOB` with the job ID. Replay returns the
child's exit code, including 128 plus the signal number (137 for SIGKILL).

```sh
docker compose -p parquet-net10 run --rm --no-deps -T -w /scratch worker admin replay JOB
```

To inspect files, start a fresh worker shell instead. Replace `UUID` inside
the shell. The scratch files are removed when the container exits.

```sh
docker compose -p parquet-net10 run --rm --no-deps -w /scratch --entrypoint sh worker
job=UUID
parquet-service admin replay "$job"
echo "$?"
ls -l "$job"
cat "$job/report.json"
exit
```

## Future identity provider

Replace `ApiKeys` in `Api/Endpoints.cs` with an `IAuthenticator` implementation
that accepts bearer tokens. Verify the JWT signature using the provider's
trusted keys and check issuer, audience and validity period. Map the verified
issuer and subject to a local client. Keep the read debit, client limits and
`Principal` result so routes and grants continue to use local IDs.
