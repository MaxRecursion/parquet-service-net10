# 0011 · Safe diagnostics

## Context

Raw exception text, library diagnostics and request URLs can contain
credentials or private input. A native conversion error can include the
offending cell.

## Decision

[Log.cs](../../src/ParquetService/Log.cs) writes structured identifiers
and controlled messages. Replace framework diagnostics with `Library diagnostic`.
Use exception type names for operational failures. Discard converter stderr
in the worker. Keep up to six source frames for an internal converter error
in the private report.

## Consequences

Operators can follow correlation and trace IDs across services. Only
service logs are exported over OTLP. Keep correlation IDs free of secrets.
For deeper investigation use [private replay](../runbook.md#job-errors-and-replay)
while the input is retained. Keep reports and input out of shared logs.
