# 0002 · Transactional outbox

## Context

The service could crash after committing a job and before contacting
RabbitMQ. Publishing first could expose work that never commits.

## Decision

Use one Npgsql transaction for each job transition, its events and any
outgoing rows in `outbox`. [Housekeeper.RelayAsync](../../src/ParquetService/Housekeeper.cs)
locks batches of up to 100 due rows with `SKIP LOCKED`. Poll with a one-second
delay. Use mandatory routing and publisher confirms before setting `sent_at`.

## Consequences

Broker downtime delays dispatch while the API can still accept uploads
within capacity. A failed publish defers that row for five seconds and ends
the batch. A lost commit after confirmation can duplicate dispatch, so
[claims are conditional](0003-postgres-leases.md).
