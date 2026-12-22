# 0003 · Postgres leases

## Context

A redelivery can arrive while the first worker is still converting.
Conversely, a worker and its unacknowledged message can both disappear.

## Decision

[Jobs.ClaimAsync](../../src/ParquetService/Jobs.cs) claims only a due
`QUEUED` row and increments its attempt. Give the worker a 90-second lease.
Renew every 30 seconds. Only a matching `RUNNING` attempt may renew or
finish. Have `Jobs.RecoverAsync` lock expired rows and use the same retry
path as transient failures.

## Consequences

A replacement may wait for the lease, a recovery pass and backoff. A stale
worker can still upload, so each attempt gets its own S3 key. The database
selects the winning key. The worker and orphan sweep clean up unused files.
