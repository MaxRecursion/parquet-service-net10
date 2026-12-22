# 0001 · RabbitMQ for dispatch

## Context

A Postgres queue with `SKIP LOCKED` could distribute work. Workers also
need push delivery, a backlog signal for autoscaling and independent
subscriptions to completed conversions.

## Decision

Use RabbitMQ.Client with durable quorum queues and a topic exchange.
[Messaging.cs](../../src/ParquetService/Messaging.cs) declares the topology.
Dispatch one job ID with trace headers to `conversions`. Publish terminal
events to `parquet.events`. Keep ownership, attempts and history in Postgres.

## Consequences

Workers can sleep between deliveries. [KEDA](../../deploy/helm/parquet-service/templates/scaling.yaml)
uses the RabbitMQ management API to count queued and unacknowledged work.
Operators maintain a broker. Consumers need conditional claims and subscribers
need a way to reconcile missed or duplicate events against job history.
