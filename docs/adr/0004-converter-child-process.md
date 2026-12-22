# 0004 · Converter child process

## Context

DuckDB uses native memory. A crash or a stuck conversion should leave
the worker able to manage its lease and record an outcome. Support needs
to reproduce a failed conversion.

## Decision

At claim, store the argument array in `jobs.command`. [Worker.cs](../../src/ParquetService/Worker.cs)
starts `parquet-service convert` directly in a private scratch directory.
Use relative paths, a JSON report, a 900-second child timeout and a
1,500-second overall budget. Kill the process tree on cancellation.

## Consequences

The host can renew while the child runs and reclaim native allocations
on exit. Both processes share the container limit. [Replay](../runbook.md#job-errors-and-replay)
needs retained input, writable disk and a compatible image. The runtime
includes a shell for inspection and the live converter probes.
