# 0005 · Streaming normalisation in .NET

## Context

Sampling for a dialect or type can miss a late value. The same field
error needs an original source location for CSV, wrapped CSV and XLSX.
This replaces the Python-specific implementation in decision 0005 because
the .NET image runs the converter without Python.

## Decision

C# readers yield the starting line and cell strings. Stream JSON data
through scratch files and read XLSX with `ZipArchive` and `XmlReader`.
[Normalise.Run](../../src/ParquetService/Convert/Normalise.cs) writes
`normalised.csv` in UTF-8. DuckDB reads a `BIGINT` line column and explicit
`VARCHAR` fields with dialect detection off.

## Consequences

An extra disk pass gives common quoting, header checks and precise
[override errors](0006-strict-type-rules.md). Size scratch for intermediate
files as well as input and output. Large headers and XLSX shared strings
can still dominate memory.
