# Parquet conversion service (.NET 10)

Turns one CSV, XLSX or JSON file into one Parquet file. It is a port of the Python service at
MaxRecursion/parquet-service. Read `docs/plan.md` first: it is the approved design, and its
"Progress" section says what is done and what is next.

## Commands
- `make tools` – pinned .NET SDK 10.0.405, kind, helm and kubectl into `.tools` (checksums verified)
- `make restore` – NuGet restore in locked mode from `packages.lock.json`
- `make lint` – `dotnet format --verify-no-changes` and a build with warnings as errors
- `make test` – unit tests, no infrastructure
- `make check` – lint + test
- Converter by hand: `.tools/dotnet/dotnet run --project src/ParquetService -- convert --input F --format csv|xlsx|json --output O --report R`

## Architecture rules (must always hold)
1. Postgres is the source of truth. A queue message holds a job id and trace headers, and only means "look at this job".
2. A state change and the message it causes are saved in the same transaction (transactional outbox).
3. Losing all RabbitMQ data loses no job.
4. No process holds a whole file in memory.

## Conventions
- Priorities: easy to debug, predictable, easy to extend, fast. Pick the simpler design and record why.
- Plain static methods; no interface or abstraction with a single implementation, except authentication and the format readers. Use the ASP.NET Core host's DI only for framework services.
- Behaviour must match the Python service exactly unless docs/plan.md §4 says otherwise. The git-ignored `.port/` folder holds the Python source and the port specs; it is reference material, never shipped or committed.
- About 5,000 lines of application code in `src/` (plan §4.3); report the real count in each Progress entry.
- Never log file contents, cell values or keys. Error messages never quote cell values.
- All user text that reaches DuckDB SQL goes through `Convert/Sql.cs` (`Ident`, `Literal`). Postgres statements use parameters only.
- DuckDB's casts are lenient; values are checked with regexes in `Convert/Types.cs` before any cast.
- Never report a check as passed unless it ran and passed; list the rest under "Not verified" in the plan.
- Each phase ends with passing checks and a commit.
