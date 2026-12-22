# 0010 · Application size

## Context

The original 2,500-line aim assumed existing readers could supply the
required behavior. Matching source locations, strict decoding and workbook
validation in .NET needs dedicated parsers and compatibility code.

## Decision

Use the port's approximate 5,000-line budget in [the plan](../plan.md)
§4.3. Keep SQL, reader state, shutdown handling, safe logging and explicit
telemetry visible. Count C# under `src/` excluding SDK build output.
Generated character tables are embedded data.

## Consequences

Phase g remains at 4,549 application lines. The document checks live in
the test projects. Reviewers can trace a claim, renewal and finish in
[Jobs.cs](../../src/ParquetService/Jobs.cs) without following an extra
persistence layer.
