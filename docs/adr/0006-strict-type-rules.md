# 0006 · Strict type rules

## Context

A successful DuckDB cast can lose information. A fractional number can
round to an integer, a decimal can lose scale, a timestamp can lose its
offset and a numeric identifier can lose leading zeros.

## Decision

Reject duplicate header names after case folding. In
[Types.cs](../../src/ParquetService/Convert/Types.cs), check spelling,
range, finiteness and scale as appropriate before writing typed values.
Use the same ISO validity checks for custom date and timestamp casts as
for validation. Quote user text with `Sql.Ident` and `Sql.Literal`.

## Consequences

Inference checks all rows. A column of zero-padded identifiers stays
text by default. A bad explicit override fails with `value_does_not_fit`
and the first offending line and column, without quoting the value.
