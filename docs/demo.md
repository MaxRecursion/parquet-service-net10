# Ten minutes to show recovery and scaling

Start with a disposable setup and two Bash terminals at the repository root.
Follow the [quick start](../README.md#quick-start) for prerequisites. Allow
extra time for image pulls and setup before the talk. Check `df -h /` before
each large step. If space is tight, use the recorded output below.

## Rehearse before the talk

Start with Compose down and no `parquet-net10` cluster. Run proof 5 first.
It stops RabbitMQ and removes the broker volume in a disposable project
whose name starts with `parquet-net10-test-`. Wait for the proof and its cleanup to finish
successfully before starting kind. Keep shell tracing off.

```sh
set -eo pipefail
make tools
make restore
scripts/proof_rabbit_loss.sh 2>&1 | tee .tools/parquet-net10-broker.log
```

Start the cluster in terminal one. Traefik accepts requests at
`http://127.0.0.1:38080`. The proof runner creates a client for each run
and keeps the API key out of its output.

```sh
make cluster
```

In terminal two, use the repository kubeconfig and cache. Check for one
ready worker and no terminating workers. Start each proof on an idle cluster
with no queued or running jobs.

```sh
export KUBECONFIG="$PWD/.tools/kubeconfig" KUBECACHEDIR="$PWD/.tools/kube-cache"
.tools/bin/kubectl --context kind-parquet-net10 -n parquet get pods
```

Rehearse the two live commands below, one at a time. Wait for the worker
count to settle before repeating. The [proof runner](../scripts/proof_kind.cs)
uses freshly generated files and the Makefile removes its temporary directory
on exit. Inputs and results in object storage persist on the demo cluster.
The 128 MiB example reduces scratch use. The [recorded kind run](benchmarks.md#kubernetes-kind)
used 500 MiB. A small job can finish before the probe sees the converter.

## Live sequence

**0–1 min · Interrupt a conversion.** In terminal one run

```sh
CSV_MIB=128 make kind-proof PROOF=kill
```

Look for `converter active`. The proof checks the running child in the
worker pod, then force-deletes that pod. A successful POST has already put
the input in S3 and committed the job in Postgres.

**1–2 min · Find the replacement.** Repeat the pod listing in terminal two.
The new worker can accept other jobs while this job still has a lease.

**2–3 min · Show the ownership check.** In terminal two show the condition
on updates, then the recovery query.

```sh
grep 'private const string Running' src/ParquetService/Jobs.cs
sed -n '/static async Task RecoverAsync(/,/^    }/p' src/ParquetService/Jobs.cs
```

Renewal and finish check the current attempt. After the 90-second lease
expires, recovery schedules a retry with a 30-second backoff on the first
failure. A replacement pod alone cannot take ownership.

**3–4 min · Check the result.** Look for `SUCCEEDED 2` and `one result`.
The proof checks the row count and requires the result prefix to contain
only `attempt-2.parquet`. If delayed, use the recorded kill output below.

**4–5 min · Submit a burst.** Once idle, run this in terminal one. If
recovery is still running, use the scale recording instead.

```sh
make kind-proof PROOF=scale
```

Ten simultaneous CSV requests go through Traefik. Watch for `ready 1`
then `ready 4`. Each submission must get its own `Location`.

**5–6 min · Explain broker loss.** In terminal two show the recorded
Compose proof's assertions.

```sh
sed -n '/public async Task RabbitLoss()/,/^    }/p' tests/ParquetService.IntegrationTests/ProofTests.cs
```

The first dispatch was confirmed before the outage. The second upload
arrived while the broker was down. The relay can send the pending second
row when it is due and connectivity returns. The lost first message needs
a fresh dispatch after the queue empties and the one-minute safeguard passes.

**6–7 min · Show the rehearsal result.** Run
`grep 'Test run summary: Passed' .tools/parquet-net10-broker.log`.
The test requires both jobs to succeed on attempt 1 and at least two
confirmed dispatches for the first job. No worker had claimed it before
the wipe.

**7–8 min · Watch scale-down.** In terminal two run

```sh
.tools/bin/kubectl --context kind-parquet-net10 -n parquet get hpa
```

The RabbitMQ scaler includes unacknowledged work. A worker can be busy
even with no messages ready. The autoscaler stabilizes for 75 seconds and
removes at most one worker per minute.

**8–9 min · Count completions.** Look for `ready 1` again and ten distinct
`SUCCEEDED 1` lines. The runner checks each job after scale-down. If the
cluster is slow, label the fallback as a recording.

**9–10 min · Trace what survived.** Show the [architecture diagram](architecture.md)
or run `cat docs/architecture.md`. Postgres retains the job, attempt, events
and outbox. S3 holds the files. RabbitMQ can lose a dispatch without losing
the job.

## Recorded fallback and cleanup

These commands display the saved phase f output in [the plan](plan.md).
They require no running services.

```sh
sed -n '/^    kill (/,/^$/p' docs/plan.md
sed -n '/^    scale (/,/^$/p' docs/plan.md
```

After the live proofs finish, run `make cluster-down` to delete the
`parquet-net10` demo cluster, including after a failed rehearsal.
