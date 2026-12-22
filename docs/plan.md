# Parquet conversion service on .NET 10: plan

Status: approved 2026-12-19. Port of the Python service at MaxRecursion/parquet-service, commit `4d52b4b`, which stays as it is. See Progress and Not verified at the end.

## 0. Decisions made before phase a (2026-12-19)

1. **Plan approved** as written below.
2. **Repository:** `MaxRecursion/parquet-service-net10`, public, local folder `~/parquet-service-net10`. The name `parquet-service-dotnet` was already taken by a separate, earlier attempt (a private, empty GitHub repository and an uncommitted local folder). That attempt is left untouched.
3. **Downloads approved:** .NET SDK 10.0.405 into `.tools/dotnet` (sha512 from Microsoft's `releases.json`), the locked NuGet packages, and the two .NET images.
4. **Who writes the code:** Codex (gpt-6.3-astra) writes each phase from a self-contained brief. Claude verifies every phase (reads the code and reruns every check) before committing and pushing it.
5. **Reference material** for the port lives in the git-ignored `.port/` folder: the Python source at `4d52b4b`, the three port specs (`spec-api.md`, `spec-lifecycle.md`, `spec-converter.md`, with exact SQL, regexes, codes and messages and their .NET notes), Python's text-codec table and the Python OpenAPI document. It is never committed or shipped.

## 1. What stays exactly the same

- **The HTTP contract:**
  - paths, methods, status codes and headers;
  - problem+json bodies: the same keys, the 19 codes, and the titles, details and hints word for word;
  - Retry-After rules and Idempotency-Key semantics;
  - every check runs before the first body read, so no `100 Continue` goes out before a rejection;
  - 16 MiB multipart parts to S3.
- **Postgres:**
  - the same tables and DDL;
  - every SQL statement copied verbatim;
  - advisory lock 714128;
  - the token-bucket statement;
  - lease 90 s, renewed every 30 s;
  - claim, finish, resend, retention and orphan sweeps;
  - job timeouts of 900 s and 1500 s.
- **RabbitMQ:**
  - quorum queue `conversions` with delivery limit 5 and DLQ `conversions.dead`;
  - topic exchange `parquet.events`;
  - the payload `{job_id}` with `x-correlation-id`, `traceparent` and `tracestate`;
  - the outbox relay with publisher confirms, mandatory publishing and `FOR UPDATE SKIP LOCKED`.
- **The converter:**
  - the pipeline and the type rules, with DuckDB patterns anchored using `\z` and ASCII digits. Type options accept Unicode decimal digits.
  - the DuckDB `SET` statements in the same order, and the same `read_csv` and `COPY` statements;
  - Parquet with zstd and the same KV_METADATA keys;
  - error codes and messages, and the report JSON.
- **Telemetry:** the eight metric names, span names and attributes, JSON log fields and the fixed messages. `deploy/compose` dashboards and alerts are reused unchanged.
- **Infrastructure, with the same pins:**
  - Postgres 18;
  - RabbitMQ 4.4.2;
  - SeaweedFS `weed mini`;
  - otel-lgtm 0.44.0;
  - Compose;
  - kind v0.33.0, Helm v4.3.3, kubectl v1.36.8;
  - KEDA;
  - Traefik v3.8.3 with Gateway API.
- **The four architecture rules and the ten proofs.**

## 2. What changes

| Python | .NET 10 |
|---|---|
| FastAPI + uvicorn | ASP.NET Core minimal API on Kestrel; the upload is read from `HttpRequest.BodyReader`, never bound |
| SQLAlchemy Core + psycopg 3 | Npgsql with `NpgsqlDataSource` and plain SQL (no ORM, no Dapper) |
| Alembic | numbered `migrations/NNNN_name.up.sql` / `.down.sql`, applied by `parquet-service migrate` under an advisory lock and recorded in `schema_migrations` |
| aio-pika | RabbitMQ.Client 7 (async API, confirm tracking) |
| boto3 | AWSSDK.S3 4 (path style, checksums `WHEN_REQUIRED`, explicit region and timeouts) |
| duckdb (Python) 2.0.1 | DuckDB.NET.Data.Full 2.0.1, which bundles the official DuckDB **v2.0.1** for linux-x64 and linux-arm64 |
| openpyxl + defusedxml | a hand-written streaming XLSX reader: `ZipArchive` + `XmlReader` with `DtdProcessing.Prohibit` and no resolver, and size-counting streams against zip bombs |
| Python's byte scanner for the JSON envelope | the same scanner in C#, decoding base64 incrementally. System.Text.Json can't stream one 700 MB string token, so it can't be used for `data` (rule 4) |
| Python's `csv` module | a small CSV state machine that reproduces the same error messages and source line numbers |
| opentelemetry-python | OpenTelemetry .NET SDK and OTLP exporter only. Explicit providers and service spans preserve Python's scope without Extensions.Hosting, Instrumentation.AspNetCore or Npgsql.OpenTelemetry |
| ruff + mypy --strict | `Nullable` on, `TreatWarningsAsErrors`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild`, `dotnet format --verify-no-changes` |
| uv.lock | Central Package Management with transitive pinning, `packages.lock.json`, `dotnet restore --locked-mode`, and `global.json` pinning SDK 10.0.405 with `rollForward: disable` |
| pytest | xunit.v3 on Microsoft Testing Platform; the unit tests and the Compose integration tests are both ported |
| Python proof scripts, `gen_data.py` | .NET 10 file-based apps (`dotnet run scripts/proof_kind.cs`) plus the existing bash scripts. The new repository needs no Python |
| `python:3.14.11-slim-trixie` | build image `dotnet/sdk:10.0.405-noble`; runtime image `dotnet/aspnet:10.0.16-noble` |

## 3. Versions (looked up 2026-12-19; exact pins)

| item | pin | note |
|---|---|---|
| .NET SDK | 10.0.405 (2026-12-08) | .NET 10 is LTS until 2028-11-14. .NET 11 is STS and ends the same day, so it has no advantage |
| .NET / ASP.NET Core runtime | 10.0.16 (2026-12-08) | a security release (23 CVEs, including ZIP entry-size validation, which matters for XLSX) |
| build image | `mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e` | cross-builds for each architecture with `--platform=$BUILDPLATFORM` and `dotnet publish -a $TARGETARCH`; Microsoft doesn't support .NET under QEMU |
| runtime image | `mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4` | Ubuntu 24.04 with a shell; see §4.1 |
| Npgsql | 10.0.4 | 11.0.0 would replace ASP.NET Core 10's own Microsoft.Extensions 10.x libraries with 11.0 versions |
| RabbitMQ.Client | 7.3.1 (2026-12-15) | 7.2.x is end of life, and 7.3.0 fixed amqps hostname checks |
| AWSSDK.S3, AWSSDK.Core | 4.1.100.2 (2026-12-18) | very new; fallback 4.1.4.4 / 4.1.4 if it misbehaves with SeaweedFS |
| DuckDB.NET.Data.Full, DuckDB.NET.Bindings.Full | 2.0.1 (2026-12-13) | bundles DuckDB v2.0.1; pins Apache.Arrow 23.0.0 |
| OpenTelemetry, OpenTelemetry.Exporter.OpenTelemetryProtocol | 1.22.0 | manual providers for three roles only. No OpenTelemetry.Extensions.Hosting, OpenTelemetry.Instrumentation.AspNetCore or Npgsql.OpenTelemetry because Python disables framework tracing and exports no database spans |
| System.Diagnostics.DiagnosticSource | 11.0.0 (transitive) | OpenTelemetry.Api requires it on net10.0, replacing the shared framework's 10.0 copy. No separate pin |
| Microsoft.AspNetCore.OpenApi | 10.0.16 | the `/openapi.json` document |
| Swashbuckle.AspNetCore.SwaggerUI | 11.0.1 | the `/docs` page, like FastAPI's; no dependencies |
| xunit.v3 | 4.0.4 | runs on Microsoft Testing Platform v2 (set in `global.json`) |
| actions/setup-dotnet | v6.1.0 @ `0f4a354dd5547a28c70b7853dbd95d5b67886e73` | pinned by SHA like the other actions |

nuget.org's vulnerability data (updated 2026-12-19) lists no advisory for any pinned version. Image digests can change when Microsoft rebuilds a tag; the Dockerfile pins the digest, so builds don't change silently.

## 4. Where I'm choosing for you or departing from the Python version

1. **Runtime image with a shell, not "chiseled".** `aspnet:10.0.16-noble-chiseled-extra` is smaller (73 vs 98 MB compressed) and has no shell or package manager. But the runbook and proofs run `sh`, `cat` and `/proc` probes inside containers, and "easy to debug" comes first. The image runs as uid 10001 on port 8000, overriding .NET's defaults of 1654 and 8080, so Helm and Compose need no new ports.
2. **One executable** `parquet-service` with subcommands `api | worker | housekeeper | admin | migrate | convert | healthcheck`:
   - The worker still runs the converter as a child process (`parquet-service convert …`). That keeps DuckDB's native memory out of the worker and lets a timeout kill it. `jobs.command` stores that command.
   - `healthcheck` replaces Compose's `python -c urllib…` probe.
   - `admin objects PREFIX` replaces the Python one-liners the kind proofs ran inside the pod.
     Use the S3 paginator to check every page for extra results. Print one key per line
     so spaces in keys are preserved. An empty listing prints nothing and exits 0.
     The command needs no database connection. Keep the Python usage line for argument errors.
3. **Code size.** I estimate about **5,000 lines of C#** in `src/`, against the brief's 2,500 aim (Python is at 2,723). Most of the growth is the hand-written CSV, JSON and XLSX readers and the Python compatibility pieces: the codec-name table, Python-style float text, `repr` quoting and casefolding. I will report the real number.
4. **Five Python bugs fixed.** Each has a test and a recorded reason.
   - Non-text codecs (`encoding=base64`, `rot13`, `hex` …) pass validation today and then crash the converter; they become `invalid_option`.
   - XLSX files with a chartsheet only, no worksheet, or broken structure report `xlsx_invalid` instead of `internal_error`.
   - A DOCTYPE anywhere in XLSX XML is rejected; defusedxml allowed one without entities.
   - Date and timestamp casts use the same ISO shape and validity checks as inference and validation, so custom-format values such as `2024-31-01` with `%Y-%d-%m` no longer crash COPY.
   - **C2.** Read the live queue depth because aio-pika's cached `message_count` can cause duplicate dispatches or prevent recovery of lost messages.
5. **Differences Kestrel and the .NET libraries force, kept small and documented:**
   - **XLSX-11.** Reject prepended data, bzip2/lzma/zstd entries and wrong EOCD entry counts or disk numbers as `xlsx_invalid` because ZipArchive cannot read them and Excel never writes them.
   - **XLSX-13.** On the selected worksheet without a dimension, report the first error in stream order because openpyxl's full preliminary parse would double the work. For other worksheets, read through the dimension or to the end if absent.
   - **XLSX validation scope.** .NET checks XML well-formedness, DTDs, CRCs and sizes as it reads the parts openpyxl parses, reading fully only what conversion needs. Openpyxl builds objects for `workbook.xml` (`calcPr`, `definedNames`), docProps fields, chartsheets and drawings, and all rich-text attributes. It also checks dimensions and parts in its own order. Some workbooks Python rejects or crashes on (`internal_error`) therefore convert in .NET, or fail with a different message. ZIP libraries also handle encryption flags and bad central-directory offsets differently.
   - **Command line and internal errors.** Rare argparse forms (`-=` tokens with spaces and some short-help forms) can change whether an option is accepted. Empty `--input`, directory inputs and invalid limit environment variables still exit 3 but may name a .NET exception. With empty `--output`, .NET reports an internal error (exit 3) where Python crashes without a report (exit 1). The worker always supplies valid paths, so these path cases affect manual use only.
   - **where-frames-uninformative.** Keep the six innermost frames with file names to show the failing application code. Omit messages and values to keep diagnostics safe.
   - **Encodings (user decision, 2026-12-19).** Support Python's 15 table-based multibyte codecs listed in Progress. Generate strict decode tables from CPython 3.14.11 to preserve exact mappings, error offsets and incremental decoding across 8,192-byte windows. Load each embedded table only on first use. The following 14 codecs still return `invalid_option`.
     - `iso2022_jp` uses stateful escape sequences to switch character sets.
     - `iso2022_jp_1` uses stateful escapes for additional Japanese character sets.
     - `iso2022_jp_2` uses stateful escapes for multiple languages.
     - `iso2022_jp_2004` uses stateful escapes for the 2004 Japanese repertoire.
     - `iso2022_jp_3` uses stateful escapes for JIS X 0213.
     - `iso2022_jp_ext` uses stateful escapes for extended character sets.
     - `iso2022_kr` uses stateful designation and shifts for Korean text.
     - `hz` uses stateful tilde escapes to switch between ASCII and Chinese text.
     - `utf-7` requires algorithmic decoding of shifted Base64 runs.
     - `idna` transforms domain labels and depends on domain-name rules.
     - `punycode` is an algorithmic encoding of a whole string.
     - `unicode-escape` interprets Python string-literal escapes.
     - `raw-unicode-escape` interprets Unicode escapes in Latin-1 data.
     - `undefined` deliberately fails to decode text.
   - Kestrel keeps its 240 B/s minimum upload rate (uvicorn has none) and treats a slower upload as a disconnect. The slow-upload proof sends 8 KiB/s.
   - After rejecting a request whose body hasn't been read, Kestrel waits up to 5 s for the rest of the body before closing; uvicorn closes at once. The client gets the response first either way.
   - Signal exits appear as 128+n (137 for SIGKILL). The README documents this for admin replay. The [runbook](runbook.md) covers signal exits too.
   - On an unexpected admin error, both CLIs exit 1. The .NET CLI prints only the exception type name to avoid exposing parameters. Python prints a traceback (spec-api §13).
   - Only `admin requeue`, `admin replay` and `admin objects` require `S3_ENDPOINT`. Python required it for all admin commands when importing the configuration.
   - `admin list` always prints UTC (`+00:00`). Psycopg uses the session `TimeZone`. Output is identical with the shipped UTC Postgres.
   - RabbitMQ.Client's confirm tracking adds an `x-dotnet-pub-seq-no` header to each message. The app ignores it, and a message still means only "look at this job". The relay injects its publish span itself because RabbitMQ.Client only injects when its publisher source has listeners.
   - **Broker restart (FS-3, FS-7, C7).** RabbitMQ.Client waits for the delivery handler to return.
     An active job finishes on its current attempt. The worker has no consumer until the job ends
     and recovery completes. Python's aio-pika cancels the job, reconnects sooner and finishes it
     on attempt 2 after lease expiry and backoff. A failed lease probe logs ERROR `TimeoutError`.
     Failed connection attempts log ERROR and WARNING `Library diagnostic` under `RabbitMQ.Client`.
     Library names, counts and timing differ, including one ERROR diagnostic for an obsolete ack.
   - Published messages carry no priority property where Python's aiormq sends priority 0. Quorum queues treat both as normal priority, so delivery order is unchanged.
   - A URL with a trailing slash gives 404 instead of Starlette's 307 redirect. Job ids are matched with a strict regex, not `{id:guid}`, which accepts braces.
   - **HTTP parsing and routing.** Kestrel and uvicorn are different HTTP servers. Matching their
     parsers would mean replacing Kestrel. Kestrel keeps `%2F` encoded, removes dot segments and
     rejects a final `%0A` at routing. Methods match case-insensitively. Unknown method tokens and
     some control bytes in header values reach the app. With chunked Transfer-Encoding and
     Content-Length, Kestrel uses chunking and closes the connection per RFC 9112. Parser 400s have
     empty bodies instead of uvicorn's plain text. A malformed chunk gives the `disconnected` problem.
     Both accept 65,535-byte targets and reject 65,536 bytes (.NET 414, Python 400). Headers are
     capped at 1,000 and 1 MiB total. Swagger UI and ReDoc use different HTML with different lengths.
     Swashbuckle also serves assets under `/docs/`, including `/docs/oauth2-redirect.html`.
   - `DATABASE_URL` uses `postgresql://` and accepts libpq query options mapped to Npgsql,
     including `sslmode`, `sslrootcert`, `application_name` and `connect_timeout`. Unsupported
     options fail startup without printing credentials.
   - An audit write can fail after Kestrel has sent a successful download. Keep the response and log
     `Download audit failed: <class>` with request ids so the missing event can be investigated.
     Keep the sanitised `DATABASE_URL` startup error so an unsupported libpq option is diagnosable
     without logging the connection string.
   - Kestrel's 30 MB default body limit is switched off, and the app enforces `MAX_UPLOAD_BYTES` itself.
   - Header bytes are decoded as Latin-1 as in Starlette, and the query string is parsed by a small parser that keeps duplicates, because `Request.Query` merges them.
6. **Kept exactly, where .NET differs by default:**
   - UUIDv7 job ids are generated monotonically (`Guid.CreateVersion7` is random within a millisecond), so history order matches.
   - Timestamps are written with microseconds.
   - API JSON field names stay snake_case and non-ASCII characters are not escaped.
     AMQP bodies use Python's `json.dumps` separators and ASCII escaping.
   - Problem titles are copied from Python ("Content Too Large", "Unprocessable Content").
   - Startup fails fast if Postgres is unreachable. All processes check pooled connections with
     `SELECT 1` on checkout, like Python's `pool_pre_ping`. After a restart they clear the stale
     pool and reconnect before issuing application SQL. An in-flight transaction is never replayed.
   - **XLSX memory.** Both readers retain the shared-string table, a known gap in rule 4. .NET UTF-16 strings use about 2.2× Python's memory for Latin-1 text. Building a very large cell takes about 4 bytes per character in .NET versus 2 in Python. `XLSX_MAX_UNCOMPRESSED_BYTES` bounds the expanded workbook. The 1,048,576-character data row limit applies after cells are read.
   - With `header=true`, the first nonempty CSV record stays in memory for name validation, SQL and the Parquet schema. Like Python, this can retain a file-sized header and multiple copies of its names. The data row character limit does not apply to headers.
7. **Shutdown and memory:**
   - The worker's host shutdown timeout is 1190 s; .NET's default of 30 s would cut off the 1200 s drain.
   - All processes use workstation, non-concurrent GC. The API's 300 MB limit (proof 3) is measured, not assumed.
8. **Telemetry details:**
   - The tracer provider is always built, so `jobs.traceparent` is set even when export is off.
   - Only the W3C trace-context propagator is used, OTLP goes over http/protobuf, and an empty endpoint means "off".
   - The request span is parented on the incoming trace context, because ASP.NET Core otherwise starts its own.
   - Subscribe only to `parquet_service.telemetry`. Python pinned FastAPI instrumentation
     but disabled it. ASP.NET Core instrumentation would duplicate the POST and expose HTTP
     metadata. Python emits no HTTP, S3, Postgres, RabbitMQ client or runtime instrumentation.
     Build providers directly for the three long-lived roles. Disable
     `System.Net.Http.EnableActivityPropagation` because HttpClient would otherwise send
     the current trace to S3 even without listeners. Boto3 sends none.
   - Use `Dns.GetHostName()` for the full nodename like Python's `os.uname()`. MachineName
     truncates at a dot. Omit service.version. The SDK supplies its own `telemetry.sdk.*`
     values and sends a numeric log severity alongside the text where Python sent only text.
     The logging provider uses .NET level names (`Information`, `Error`) as severity text
     and exposes no public setter for it. Stdout retains `INFO` and `ERROR`.
     Invalid tracestate and export failures go to EventSource in .NET, so they do not
     produce Python's OpenTelemetry logger lines with `Library diagnostic`.
   - Kestrel's request span includes result streaming because the middleware awaits the
     whole handler. Python ended at headers. A failure after headers aborts the response
     and retains the HTTP status log without marking the span as an error. An unhandled
     exception before headers marks the span as Error without details, then produces one
     diagnostic outside the span and the 500 problem. Library category and exception
     class names follow .NET. JSON stdout uses compact separators.
   - Finish duration and failure count are recorded before commit like Python, so a
     later rollback does not retract them. The passive probes remain independent per
     §4.4 so one failed probe cannot suppress the other's result.

9. **Kubernetes and kind proofs.**
   - Use cluster `parquet-net10`, context `kind-parquet-net10` and loopback port 38080
     to avoid Python's cluster and port 18080. The Compose guard checks this cluster's
     label. The chart uses `parquet-net10:0.1.0` or `parquet-net10:local` so a build
     cannot replace the Python image. Use the full path to kind for teardown because
     macOS make 3.81 can bypass the exported PATH for a simple recipe.
   - Verify SHA-256 before applying the Gateway API CRDs or installing either chart.
     Pinned URLs alone cannot detect changed downloads. Remove the temporary downloads
     on exit to keep tool state local and avoid stale files on retries.
   - The migration hook needs only `DATABASE_URL`. The .NET migrator has no Alembic
     configuration import requiring `S3_ENDPOINT`. The demo URL follows §4.5.
   - Use a BCL-only .NET 10 file-based app and the §4.2 command because neither
     the host nor the pods need Python. Match the first two converter arguments
     in `/proc` with the Compose proof's shell probe. Generate fresh CSVs and remove
     them with the file-based builds on exit to isolate runs and reclaim disk space.
     The worker already handles a delivery racing consumer cancellation (§4.7).

## 5. Risks

- **DuckDB.NET on linux-arm64 is untested upstream.** That Parquet support is built into the bundled library was read from DuckDB's build files, not run. The first check in phase a runs `SELECT extension_name, loaded FROM duckdb_extensions()` and a real `COPY … TO parquet` inside the image on this arm64 Mac; CI covers amd64.
- **Converter fidelity.** There are many small Python behaviours, such as float text (`1E3` → `1000.0`, which decides DOUBLE vs BIGINT), casefolding, `repr` quoting and codec aliases. Besides porting every Python test, I'll compare outputs during development: the Python converter (from the old repository, not shipped) and the .NET converter run on the same generated inputs, and the Parquet schema and rows must match.
- **API memory under 300 MB** with eight concurrent 16 MiB part buffers. It will be measured in phase c, with settings to change if it fails.
- **The very new AWSSDK and OpenTelemetry releases.** Fallback versions are named in §3.
- **Effort.** This is a full rewrite, larger than the original build.

## 6. File layout

```
global.json  Directory.Build.props  Directory.Packages.props  .editorconfig  Makefile  CLAUDE.md  AGENTS.md
src/ParquetService/          one project, one executable
  Program.cs                 subcommand dispatch
  Config.cs Telemetry.cs Problems.cs Db.cs Jobs.cs Storage.cs Messaging.cs Uuid7.cs
  Api/Endpoints.cs Api/Auth.cs Api/Limits.cs Api/QueryString.cs
  Worker.cs Housekeeper.cs Admin.cs Migrate.cs
  Convert/Command.cs Options.cs Errors.cs Sql.cs Normalise.cs Types.cs Parquet.cs Codecs.cs PyCompat.cs
  Convert/Readers/CsvReader.cs XlsxReader.cs JsonReader.cs
migrations/0001_initial.{up,down}.sql  0002_content_type.{up,down}.sql
tests/ParquetService.Tests/              unit tests (fidelity, formats-equal, JSON reader, runbook coverage)
tests/ParquetService.IntegrationTests/   Compose tests (API, lifecycle, limits, idempotency, failures, telemetry)
scripts/*.sh  scripts/*.cs (file-based apps)  scripts/install_tools.sh (adds the SDK)
deploy/compose  deploy/helm/parquet-service  deploy/local      copied and adjusted (command, healthcheck, env)
docs/plan.md architecture.md adr/ runbook.md add-a-format.md benchmarks.md demo.md
```

## 7. Proofs (unchanged list, new runners)

| # | proof | runnable as |
|---|---|---|
| 1 | CSV = XLSX = JSON | unit test `FormatsEqualTests` |
| 2 | the fidelity list | unit tests `FidelityTests`, one per item |
| 3 | 500 MB CSV, base64 JSON, ≥150 MB XLSX; time and peak memory; API under 300 MB | `scripts/proof_large.sh` (generates the files with `scripts/gen_data.cs`) |
| 4 | kill the worker mid-conversion | `scripts/proof_kill_worker.sh`, `make kind-proof PROOF=kill` |
| 5 | RabbitMQ stopped, then wiped | `scripts/proof_rabbit_loss.sh` |
| 6 | throttled upload over 90 s through the gateway | `make kind-proof PROOF=slow` |
| 7 | limits checked before the body | integration `LimitsTests`: raw sockets with `Expect: 100-continue`, asserting that no `100 Continue` is sent; `make kind-proof PROOF=limits` |
| 8 | Idempotency-Key | integration `IdempotencyTests` |
| 9 | broken CSV line | `scripts/proof_broken_line.sh` runs `FailureTests.BrokenLine` (attempt = 1, code, line) |
| 10 | 1 → 4 → 1 workers, nothing interrupted | `make kind-proof PROOF=scale` |

## 8. Phases

Each phase ends with passing checks, a commit, and a push, so hosted CI checks every phase. The repository is created at the end of phase a.

a. **Scaffold and converter.** SDK pin, strict build settings, locked restore, Makefile, CLAUDE.md, converter with all three readers, unit tests, and the output comparison against the Python converter. Checks: build with warnings as errors, `dotnet format --verify-no-changes`, unit tests, proofs 1 and 2, and the DuckDB extension and COPY check inside the arm64 image.
b. **API, Postgres, storage, migrator, Dockerfile, Compose.** Checks: integration tests for upload, abort, status and result; migrations up, down and up again.
c. **RabbitMQ, outbox, worker, housekeeper.** Checks: lifecycle tests and proofs 3, 4, 5 and 9.
d. **Keys, limits, idempotency, admin.** Checks: proofs 7 and 8.
e. **Logs, traces, metrics, dashboard and alerts.** Checks: one trace visible end to end, metrics queried from Prometheus, alert rules loaded.
f. **kind, Helm, gateway, KEDA.** Checks: `helm lint` and `template`, and on kind proofs 4, 6 and 10 plus the limits and SIGTERM checks.
g. **CI and documents.** CI runs build, format, unit, integration, image with Trivy, and kind. Documents are rewritten for .NET, ADRs updated, and benchmarks recorded. Checks: the first green hosted run of the whole workflow.

Anything I can't run goes under "Not verified", as before.

## Progress

- **Phase a: done** (2026-12-19). Added the pinned SDK and tools, solution, strict build settings,
  central versions and two lock files, Makefile, Dockerfile and xUnit v3 tests. The only subcommand
  is `parquet-service convert`. The stored command uses that prefix. Kept service version `0.1.0`.
  CSV, XLSX and JSON stream through a normalised CSV with source line numbers. DuckDB 2.0.1 checks
  types across all rows, writes ZSTD Parquet with the three metadata keys and verifies the row count.
  The XLSX shared-string table remains in memory as agreed in §4.6.
  - **Decisions.** Keep Python's case folds, number text, CSV errors and line numbers. Reject
    undefined code-page bytes even where .NET decodes them as controls. Ignore unused base64 pad
    bits as Python does. Debug output retains stack frames and omits exception messages, which
    can contain cell values. The extension test sets its local repository path inside the job folder
    before applying the production SET sequence because DuckDB enumerates that directory.
  - **§4.4 fixes.** Reject non-text codecs as `invalid_option` at validation. Map chartsheet-only,
    missing-worksheet and broken workbooks to `xlsx_invalid`. Prohibit DTDs throughout the workbook,
    including unused XML parts. Each decision has regression tests.
  - **Review fixes.** Of 36 findings, 33 were fixed in full. XLSX-11 now selects the last duplicate
    entry and XLSX-13 accepts alternative worksheet roots. Their remaining differences and
    `where-frames-uninformative` are in §4.5. Peak RSS in MiB (.NET / Python) was 90.22 / 729.41
    on `commas.csv` (64 MiB) and 59.80 / 248.78 on `xcells.csv` (32 MiB). The reports agreed on
    zero rows and 16,777,217 fields respectively. Measured with `wait4().ru_maxrss` after
    `/usr/bin/time -l` could not read `kern.clockrate`. There are 1,884 application lines of C# under
    `src/`, excluding embedded resources and the SDK's 44 generated lines (1,864 bytes in `obj/`).
    The codec generator emits data only, with zero generated lines of C#.
  - **Streaming.** CSV continues counting and validating excess fields after discarding their values.
    With `header=false`, the first data record stops retaining cells above 1,048,576 characters or
    fields. Headers use the name checks in §4.6. XLSX sums unsigned ZIP64 sizes before opening parts,
    then checks CRC-32 on consumed parts. A matching CRC permits overstated sizes even with a data
    descriptor. Workbook properties and worksheet relationships get a full XML parse. The theme gets
    a raw CRC check. The reader scans even unused XML prologs for DTDs.
  - **Encodings.** Regenerate codec names, single-byte mappings and Unicode tables with
    `.tools/compare/bin/python scripts/generate_tables.py` (Python 3.14.11, Unicode 16.0).
    Invariant globalization and full casefold, uppercase and decimal digit tables remove host ICU
    dependencies. Golden digests cover every Unicode scalar. All 256 byte values are tested for each
    of 72 single-byte codecs, including the 29 restored in review. Another 101 samples exercise nine
    multibyte codecs through Python's incremental text reader.
  - **Multibyte tables (user decision, 2026-12-19).** Added `big5`, `big5hkscs`, `cp932`, `cp949`,
    `cp950`, `euc_jp`, `euc_jis_2004`, `euc_jisx0213`, `euc_kr`, `gb2312`, `gbk`, `johab`, `shift_jis`,
    `shift_jis_2004` and `shift_jisx0213` with Python's aliases. The 14 exclusions are in §4.5.
    Run `.tools/compare/bin/python scripts/gen_codec_tables.py` with CPython 3.14.11 to regenerate
    the 435,029 bytes of embedded tables and 499,240 bytes of compressed test data. Two runs
    produced byte-identical files. The decoder retains a table position and a pending byte count
    across windows, including Japanese three-byte units and eight-byte EUC-KR Hangul. All 15
    tables together use 3,334,144 bytes of array data if loaded. The 30,720 fixed-seed samples
    (2,048 per codec) check strict output or the first error offset both in one block and byte by
    byte. A separate check concatenated every valid entry per codec (217,451 units in total)
    and read each stream through `Codecs.Open`. All 15 outputs matched Python. Seven codecs
    also have CSV and base64 JSON tests that read back Parquet rows and check line numbers
    and messages for bad input.
  - **Initial checks.** `make tools` verified download checksums on macOS arm64. Locked
    `make restore` and `make check` passed, including format verification, zero build warnings,
    proofs 1 and 2, both inline and shared strings, 300,001-row inference and a 300 MiB base64
    envelope under a 96 MiB managed heap limit. All 211 tests passed on macOS arm64.
  - **First review comparison.** `scripts/compare_python.sh` recreates the review cases, runs the read-only
    reference at `4d52b4b` and compares exit codes, reports, stderr, schema, rows, compression
    and KV metadata. Timings and version values are excluded. Of 671 cases, 621 matched and
    50 had only planned differences. All cases for the 15 added codecs matched, including
    all 71 canonical and alias spellings in the reference table. There were no unexplained
    mismatches. The 50 differences comprise 14 unsupported text codecs, seven non-text codecs,
    12 workbook cases under §4.4, seven ZIP limitations, four worksheet error-order cases
    and six source-frame differences.
  - **First review image.** `make build` produced `parquet-net10:local` for linux/arm64 (121,496,526 bytes).
    Locked NuGet restore succeeded inside Docker with enhanced retries and no host package cache.
    `scripts/compare_python.sh --container` verified uid/gid 10001, writable `/scratch`, port 8000,
    CSV/XLSX schema, rows, ZSTD and KV metadata, DuckDB's loaded parquet and ICU extensions and
    a real COPY with extension autoinstall and autoload disabled. All 211 tests passed against
    the published app offline with a 256-task container limit. An earlier unrestricted run
    was OOM-killed during review.

  - **Second review** (2026-12-20). Resolved all 22 findings with regressions. Fixed ZIP64
    accounting, XML streaming, workbook validation, CLI and decoder error order, DuckDB errors
    and temporal casts. CSV now scans decoded blocks and drops over-budget data cells. Added
    an openpyxl proof workbook and checks for the installer, NuGet feeds and Python cache ignores.
    Locked restore, format and build passed with zero warnings. All 268 tests passed on macOS
    arm64 and offline in the rebuilt linux/arm64 image (121,500,951 bytes). Python checked 120
    XLSX fixtures including intentional failures. Of 764 comparison cases, 705 matched and 59
    differed only under §4. There are 2,077 C# lines in `src/`, excluding SDK output.

    Peak RSS in MiB from `os.wait4` on macOS arm64, with .NET published in Release.

    | Input | .NET | Python |
    |---|---:|---:|
    | 256 MiB before an unused XML root | 101.0 | 69.7 |
    | 256 MiB before the selected worksheet root | 101.1 | 70.1 |
    | 256 MiB after the selected worksheet root | 101.2 | 70.0 |
    | First data record, 16 / 64 / 128 MB, `header=false` | 65.8 / 65.7 / 65.5 | 97.8 / 251.5 / 458.6 |
    | Header, 16 / 64 / 128 MB, `header=true` (§4.6) | 734.6 / 2,107.0 / 2,590.0 | 575.2 / 1,639.1 / 2,315.8 |

    CSV timings in seconds show `read_s` / `total_s` from `dotnet publish -c Release` and
    Python 3.14.11. The rejected record has no timings, so its figures are wall time.
    The 50 MB baseline uses a warm rerun after the first .NET process spent 2.53 s in total.
    The mixed files use the review generator with seed 1. The 500 MiB run inferred types over
    4,477,726 rows. All final measurements were within the 1.5× read and 1.2× total targets.

    | CSV | Release before | Python before | Release after | Python after |
    |---|---:|---:|---:|---:|
    | 50 MB long cells | 0.495 / 0.589 | 0.462 / 0.526 | 0.221 / 0.411 | 0.442 / 0.505 |
    | 200 MB long cells | 1.513 / 1.745 | 1.749 / 2.084 | 0.955 / 1.225 | 1.825 / 2.023 |
    | 200 MiB mixed, `types=text` | 1.884 / 2.448 | 3.040 / 3.608 | 1.363 / 1.943 | 3.152 / 3.735 |
    | 500 MiB mixed, inferred | 4.348 / 24.019 | 7.412 / 27.162 | 3.277 / 23.245 | 7.606 / 27.066 |
    | Oversized first record (200 fields), wall | 1.32 | 0.72 | 0.12 | 0.73 |

  - **Final check.** Rejected XML references outside the root and removed the implicit XLSX column cap. Documented the other 15 findings on validation, CLI errors, memory and speed.
    All 273 tests passed locally and in the image. Python comparison gave 708 matches, 59 planned differences and 0 mismatches. `src/` has 2,090 C# lines excluding SDK output.

- **Phase b: done** (2026-12-20). Added `api`, `migrate` and `healthcheck`, the read-only
  image, Compose and push/PR jobs for checks and integration. The API listens on 8000.
  `make up` publishes the API, Postgres and SeaweedFS on loopback ports 38000, 35432 and
  38333. API keys are looked up by SHA-256, with two active slots per client. Read grants
  cover status, history and result downloads. There are 2,988 C# lines in `src/` excluding
  SDK output.
  - **Receipt.** Authenticate and validate media, options and declared size before starting
    multipart upload. Only then read `BodyReader`. One reusable 16 MiB buffer feeds S3 and
    the running digest. Abort with an independent cancellation token on failure. After S3
    completes, lock 714128 protects the short transaction for the job, unsent dispatch and
    received event. Leave the input on a database error because the commit may have succeeded.
    Audit a download only after writing the full result. No consumers run in this phase.
  - **Decisions.** Both Alembic revisions ship as SQL files. Migration session lock 714129
    spans separate transactions for each revision in `schema_migrations`. Use `migrate down 0`
    for an empty application schema. One Npgsql data source uses a pool of up to 15 connections
    and a 30 s connection timeout. Disable GSS encryption negotiation because the password-based deployment
    lacks libgssapi and probing it wrote native diagnostics outside the JSON logger. Phase c
    added the shared checkout check in §4.6, including for the first request after a restart.
  - **HTTP and storage.** Keep the API's 30 s shutdown timeout and the minimum body data
    rate in §4.5. The slim host needs the inline regex policy registered explicitly. Generate
    OpenAPI from the routes and describe the unbound upload body separately. Emit the Python
    document's 3.1.0 version in place of the library's 3.1.1. Use signed, fixed-length S3
    parts with checksums only when required. AWSSDK 4.1.100.2 worked without a downgrade.
    The client allows four retries and 5 s to connect. Its 30 s timeout applies to the HTTP
    request, unlike botocore's per-read timeout.
  - **Checks.** On macOS arm64, `make tools`, locked `make restore` and `make check` passed.
    Format verification and the build were clean, with zero warnings. All 285 unit tests passed,
    including phase a's 273. The SQL matches both Alembic revisions. Compose config passed.
    The workflow YAML parsed and all seven run steps and the integration script passed `bash -n`.
  - **Integration.** `make integration` passed all 28 cases in a random Compose project on
    45432, 48333 and 48000 with a 17 MiB cap. This covered real multipart upload and abort,
    receipt rollback, visibility, cursors, real Parquet download and audit, problems, correlation,
    probes, docs and OpenAPI. Raw sockets with `Expect: 100-continue` got 401, 413, 415 or 400
    as the first response. The throwaway database passed schema checks after up, repeat up,
    down to 0001, down to zero and up again. The EXIT trap removed test volumes on failure
    during development and on success.
  - **Smoke.** `make up` passed on arm64 Colima. With a directly seeded key, curl returned
    202 for a small CSV and status showed QUEUED at attempt 0. SQL showed one matching unsent
    dispatch. Health, docs, OpenAPI, JSON log fields and omission of the test key and cell
    passed. Checked uid 10001, read-only /app, writable /tmp and /scratch and exit 1 on
    unreachable Postgres. `make down` passed. The retained image is `parquet-net10:local`.
  - **Deferred tests.** Phase c adds `test_lifecycle.py`, `test_failures.py` and proofs 3–5
    and 9. Phase d adds the remaining `test_limits.py` cases, `test_idempotency.py`,
    and `test_admin.py`. The Idempotency-Key parameter is already in the OpenAPI contract.
    Phase e adds the trace assertions in `test_multipart_and_receipt` and the telemetry proof. Until then trace
    columns are NULL and the only dispatch header is x-correlation-id. Phase f covers
    kind. Phase d review added the example and description assertions from `test_documented_errors`
    and `test_integration_guide`. Phase g adds the runbook checks.
  - **Review fixes.** Of 18 findings, 13 were fixed in full. F5 and F6 were fixed for docs
    routes, OpenAPI and target length. Their remaining differences and three routing findings
    are in §4.5. HEAD follows Python (200 for the four documentation routes, 405 for health
    and conversion routes). Locked restore, format, build, 288 unit tests and 40 integration
    tests passed. Direct script invocation also passed. Both migrated schema dumps matched
    after excluding migration bookkeeping and random dump guards. Of 428 HTTP cases, 381
    matched and 47 differed. The OpenAPI document omitted five operation descriptions
    and 41 example fields. Phase d review fixed those omissions. The other differences
    are covered by §§3 and 4.4–4.5. `src/` has 3,203 C# lines
    excluding SDK output.

- **Phase c: done** (2026-12-20). Added `worker` and `housekeeper`, RabbitMQ.Client
  7.3.1 and the pinned RabbitMQ 4.4.2 management image. Compose binds AMQP and
  management to loopback 35673 and 35672. The isolated integration stack uses
  45673 and 45672. There are 3,863 C# lines under `src/` excluding SDK output.
  - **Delivery.** Both roles declare the quorum queues, delivery limit 5, dead-letter
    route and durable seven-day completion queue. Retry initial connections every
    5 s and use automatic connection and topology recovery after that. Replace
    closed channels separately. Independent passive channels check ready counts
    within 5 s. Only the main queue's count gates resend. The relay locks up
    to 100 due rows with `FOR UPDATE OF outbox SKIP LOCKED`. It awaits mandatory
    confirms with a 10 s timeout, defers a failed row 5 s and stops the batch.
    RabbitMQ.Client 7.3.1 reports a return as `PublishReturnException`. The relay
    stores only the class name. Confirm tracking can add the header in §4.5.
  - **State.** Postgres guards claims by state and due time and fences renewal and
    finish by attempt. Each claim records the exact `parquet-service convert` argv
    and started event. Each finish saves the outcome, events and dispatch together.
    Retry delays are 30 and 60 s. Malformed notifications are rejected without
    requeue. Valid notifications are acknowledged even after unexpected errors.
    The independent 1 s relay, 15 s lease recovery and 600 s maintenance loops
    buffer locked rows before issuing further SQL on the same connection. Recovery
    resends even after history was purged. Maintenance uses the application clock
    for retention, orphan objects, unfinished multipart uploads and sent history.
  - **Worker.** One delivery at a time, with a 90 s lease renewed every 30 s.
    Download to private disk scratch and stream results through the existing
    multipart uploader to an attempt-specific key. Start each child in its own
    directory and discard stderr. Only the 900 s child and 1500 s job deadlines
    cause `conversion_timeout`. SDK timeouts and launch failures are retryable
    storage faults. SIGTERM stops intake and drains independently of the job
    budget. The host allows 1190 s within Compose's 1200 s grace.
  - **Checks.** Locked `make restore` and `make check` passed on macOS arm64 with
    clean formatting, zero warnings and 290 unit tests. The cold linux/arm64
    Docker build passed with `--no-cache` from a fresh copy of tracked and new
    source files, excluding ignored files. Compose config and shell syntax passed.
    `make integration` passed all 43 API and lifecycle tests before starting
    consumers, then all four worker and broker tests. This includes all five
    Python cases plus real dead-letter and mandatory-return checks. Proof 9 failed
    the malformed CSV on attempt 1 with `csv_field_count` at line 3 and no cell
    value in the error.
  - **Compose proofs.** Proof 4 killed the worker during a 96 MiB conversion.
    After lease expiry and backoff, attempt 2 succeeded with 98,303 rows, the
    expected six events and just `attempt-2.parquet` in S3. Proof 5 stopped and
    wiped RabbitMQ. Both jobs succeeded on attempt 1 and the lost dispatch was
    sent again. A separate Compose check started both roles before RabbitMQ,
    paused a live converter and sent the worker SIGTERM. Its lease renewed while
    draining. It finished 140,000 rows on attempt 1, exited 0 and left the next
    job QUEUED at attempt 0.
  - **Reduced proof 3.** To conserve disk, used a 30 MiB CSV, its base64 JSON
    envelope and a 16,000-row XLSX. All succeeded on attempt 1. The maximum API
    peak was 74,670,080 bytes. See [benchmarks](benchmarks.md) for timings and
    cumulative cgroup peaks. The .NET 10 file-based generator and its data run
    in a disposable directory under `.tools/tmp`.
  - **Deferred tests.** No phase c integration cases remain. Phase d covers
    limits, idempotency and admin replay/requeue. Trace assertions, metrics and
    the telemetry proof stay in phase e. Only stored trace headers are forwarded
    for now. The kind checks and runbook coverage stay in phases f and g.

  - **Review fixes.** Fixed FS-1–FS-5, FS-7, C1, C3, C5–C7 and TPC-1–TPC-4 for the Compose stack.
    For FS-6/C4, each publish gets a UUID4 hex `message_id` and omits priority as agreed in §4.5.
    Sections 4.4–4.6 explain C2, recovery, logging and AMQP priority. TPC-5 stays in phase e.
    Locked restore and `make check` (292 unit tests and proof script checks) passed.
    The resend test waits for earlier jobs and dispatches to finish before stopping the worker.
    Two consecutive `make integration` runs passed all 53 tests with the exact one-message
    purge assertion. s5a matched Python's 10 rejections. s7b–s7d recovered one consumer
    and finished on attempt 1. s8a–s8d finished
    on attempts 1, 1, 1 and 3, with one dispatch per attempt and no orphan results.
    Proofs 4, 5 and 9 passed. Proof 4 used the full 500 MiB default and RAM-backed
    SeaweedFS storage. Reduced proof 3 passed with a peak of 72,269,824 API bytes.
    `src/` has 3,978 C# lines excluding SDK output.

- **Phase d: done** (2026-12-21). Added `parquet-service admin`, limits and idempotency.
  The README covers Expect, keys and a future JWT authenticator. The phase b schema
  already has the two key slots, grants, buckets, unique client/key pair and full
  Content-Type column. No migration or new package was needed. There are 4,240 C#
  lines in `src/` excluding SDK output.
  - **Admission.** Authenticate, check media and parse options before checking the
    first Idempotency-Key. Compare printable Latin-1 keys per client and compare
    options by JSON value so jsonb key order cannot affect the result. A matching
    request returns the current job before size, capacity, rate or storage checks.
    Otherwise check declared size, client and global unfinished counts, then take
    a local semaphore slot without waiting. Debit the submit bucket inside the slot.
    Authentication charges every authenticated GET, including errors. Each Postgres
    debit has its own transaction so rejection preserves the balance and refill time.
  - **Receipt.** Under transaction lock 714128, repeat replay before capacity.
    On a race loss or a known rejection, delete only that request's input before
    releasing the slot. Leave the object for the orphan sweep on an ambiguous
    database failure because the transaction may have committed.
  - **Admin.** Lock the client row when choosing the lowest free slot. Store the
    SHA-256 digest and print the 43-character base64url secret only after commit.
    Each secret encodes 32 random bytes.
    Accept Unicode decimal limits using the existing digit table. Requeue retains
    the attempt and holds the row lock through the storage check so a missing
    input rolls back the update, event and dispatch. Replay streams the input into
    a private job directory and runs the recorded argument list with inherited
    standard streams. Signal exits follow §4.5. Unexpected failures use the CLI's
    exception type alone to avoid exposing parameters. `admin objects PREFIX` (§4.2)
    comes with the phase f kind proofs.
  - **Checks.** Locked `make restore` and `make check` passed on macOS arm64 with
    clean formatting, zero build warnings, 299 unit tests and the proof runner checks.
    Compose config and integration script syntax passed. After a fresh image build,
    `make integration` passed the migration round trip, 57 tests before consumers
    started and 10 worker and broker tests. These include rollback of the event
    and dispatch on an S3 404 and replay exit 137 for a child killed by SIGKILL.
    A separate fresh stack passed all eight limits and five idempotency cases.
  - **Proof 7.** Direct Kestrel sockets with `Expect: 100-continue` received 401,
    415, 400, 413, both 429s, both capacity and slot 503s, 422 or a replayed 202
    first. Eight accepted sockets received 100 and held their slots. Rejections
    returned Retry-After 5 for capacity and slots, and 1–60 for the one-token
    budgets. Rejected debits left both bucket rows unchanged.
  - **Proof 8.** Oversized replay returned the original Location before 100.
    Four uploads held mid-body with one key and one unfinished job allowed
    returned the same id with three replay headers. One input, job, received
    event and dispatch remained. Separate races verified cleanup on 422 and 429.
    A forced event insert failure rolled back the job and dispatch and left the input.
  - **Compose proofs.** With `CSV_MIB=128`, proof 4 passed after killing the worker.
    Attempt 2 produced 131,071 rows, all six expected events and one result.
    Proof 5 passed after wiping RabbitMQ. Both jobs succeeded on attempt 1 and
    the lost dispatch was resent. Proof 9 passed with `csv_field_count` on line 3
    at attempt 1 and no private cell in the error.
  - **Smoke.** `make up`, create, list, use, rotate, revoke, grant, ungrant, limits,
    replay, requeue and `make down` passed on arm64 Colima. Replay produced Parquet
    for a valid job and exited 2 for a malformed one. Requeue ran the latter again
    on attempt 2. A second API process with unreachable storage replayed an oversized
    request and shared both depleted budgets. With one slot and a global cap of one,
    a held upload blocked only its own process. A job on the other process filled
    capacity, giving `service_busy` before the slot check and again at receipt.
  - **Review fixes.** Locked `make restore`, `make check` (304 unit tests and the
    proof runner checks) and `make build` passed. `make integration` passed the
    migration round trip, 61 tests before consumers started and 10 worker and
    broker tests. There are 4,327 C# lines in `src/` excluding SDK output.
    - **FS-1.** Finish S3 initiation independently of request cancellation so the
      abort path has the upload ID. Cancelling during initiation in the unit test
      caused one abort. 600 live hang-ups left zero unfinished uploads or orphans.
    - **FS-2.** Grow the buffer as bytes arrive, up to 16 MiB, then reuse it.
      Unit tests checked capacity and reuse across parts. With 64 slots and a
      512 MiB limit, 48 held requests each received 100 then 202. The API used
      43.24 MiB while held. The README gives the worst-case part buffer budget.
    - **FS-3.** Set Npgsql's command timeout to zero to match psycopg. Keep the
      30 s connect timeout. A receipt still waiting after 35 s returned 202 on
      release. The live 45 s lock test left one job, one input and no orphan.
    - **DF-1 (RB11).** Restored operation descriptions and examples, generating
      problem examples from the same catalogue as runtime responses. The live
      document matched `.port/openapi-python.json` field for field. All 347
      differential cases ran with 265 identical, zero hard differences and
      none missing. Seven cases showed the admin error output covered by §4.5.
    - **Admission and receipt.** Checked the full 422 status line and two
      `uploads_busy` responses with an unchanged submit balance and refill time.
      Two completed requests with one key waited on lock 714128 in `pg_locks`
      and produced one job and one replay. Filling global capacity after 100
      returned 503 with Retry-After 5 and left the input listing unchanged.
    - **Admin.** Recorded error output, storage configuration and UTC timestamps
      in §4.5. Tested the README commands on Colima with `docker-compose`.
      One-off API containers handled keys, grants, limits and requeue. Both
      replay examples exited 0 on a small CSV. The worker shell showed disk-backed
      scratch, a 4 GiB limit, Parquet output and a successful report.
  - **Claude's check** (2026-12-21, after the review fixes). Locked restore and
    `make check` (304 unit tests), `make integration` (61 + 10), proof 4 at the full
    500 MiB, proofs 5 and 9, the 347-case differential against the Python stack (265
    identical, 0 hard differences, the rest under §4 and the phase b trace deferral),
    and the three review scenarios: 600 hang-ups during upload start left no
    unfinished upload, 48 held uploads with 64 slots all got 100 then 202, and an
    upload waiting 44 s on lock 714128 got 202 with no orphan. Nothing was left running.

- **Phase e: done** (2026-12-21). Added correlated JSON logs, W3C spans, the eight
  metrics and optional OTLP over HTTP/protobuf. There are 4,537 C# lines under
  `src/` excluding SDK output. Compose starts the pinned otel-lgtm 0.44.0 image
  with a 2 GiB limit, anonymous Viewer access and loopback ports 33000 and 34318.
  The dashboard, provider and alert files matched Python byte for byte with `cmp`.
  - **Locks.** Regenerated all three locks with `restore --force-evaluate`.
    All gained `OpenTelemetry`, `OpenTelemetry.Exporter.OpenTelemetryProtocol`,
    `OpenTelemetry.Api` and `OpenTelemetry.Api.ProviderBuilderExtensions` at 1.22.0
    and `System.Diagnostics.DiagnosticSource` 11.0.0. The last is required by
    OpenTelemetry.Api for net10.0 and replaces the shared framework's 10.0 copy.
    Only the first two are direct dependencies. Both test locks also gained
    the following 10.0.0 entries supplied to the app by ASP.NET Core, with no
    extra pins. They are `Microsoft.Extensions.Configuration`,
    `Microsoft.Extensions.Configuration.Abstractions`, `Microsoft.Extensions.Configuration.Binder`,
    `Microsoft.Extensions.Configuration.EnvironmentVariables`, `Microsoft.Extensions.DependencyInjection`,
    `Microsoft.Extensions.Diagnostics.Abstractions`, `Microsoft.Extensions.Logging`,
    `Microsoft.Extensions.Logging.Configuration`, `Microsoft.Extensions.Options`,
    `Microsoft.Extensions.Options.ConfigurationExtensions` and `Microsoft.Extensions.Primitives`.
  - **Scope.** Build and dispose providers directly in api, worker and housekeeper.
    Omitted OpenTelemetry.Extensions.Hosting, OpenTelemetry.Instrumentation.AspNetCore
    and Npgsql.OpenTelemetry to keep Python's explicit span boundaries and avoid
    duplicate requests and database telemetry. Disable HttpClient activity propagation
    so S3 never receives a trace header from the active span. See §4.8 for SDK and
    streaming differences. The tracer stays on without export. Dispatch uses the
    current span or the stored job context for recovery and admin requeue.
    Each publish ends at confirmation before the outbox update. The worker's
    convert span ends before ack. Only service messages go to Loki.
  - **Measurements.** Record input size only on creation, wait after claim, and
    duration and failures inside the finish transaction. Every 15 s the housekeeper
    records a successful dead-letter probe, runs recovery, then queries state totals
    and the oldest queued job and unsent dispatch. The SDK exports cumulative
    metrics every 5 s. Unitless instruments keep Python's names and bucket bounds.
  - **Checks.** Locked `make restore` and `make check` passed on macOS arm64 with
    clean formatting, zero warnings, 313 unit tests and the proof runner checks.
    Compose config, shell syntax and the linux/arm64 image build passed.
    `make integration` passed the migration round trip, 61 pre-consumer and 10
    worker and broker cases with export off. Multipart receipt stored a new span
    in the caller's trace and the exact three dispatch headers.
  - **Proofs with export on.** All proof stacks used Grafana on 43000 and OTLP
    on 44318. Proof 4 killed the worker during the default 500 MiB conversion.
    Attempt 2 produced 511,999 rows, six events in order and only `attempt-2.parquet`.
    Proof 5 wiped RabbitMQ, recovered the lost dispatch and finished both jobs
    on attempt 1. Proof 9 rejected the CSV on attempt 1 with `csv_field_count` at line 3
    and omitted the private value. All three scripts passed.
  - **Telemetry proof.** `make proof PROOF=telemetry` passed. The successful CSV
    retained `vendor=proof` and `proof` in the completion headers. Every API and
    worker stdout line parsed as JSON without the key or cell. The first matching
    rows had the correct client, correlation and span ids. Tempo showed exactly
    one POST, dispatch publish, convert and completion publish in parent order.
    Loki found both services by trace id. After a second CSV failed, Prometheus
    listed all 14 parquet names and returned queue wait and conversion counts
    and oldest unsent age. Grafana returned the dashboard and four rule uids.
  - **Full-size proof 3 and TPC-5.** Before the run `df -h ~` showed 16 GiB free
    and `docker system df` showed 35.69 GB of images. With export on and otel-lgtm
    up, `make proof PROOF=large` passed at the defaults. CSV and its base64 JSON
    each yielded 511,999 rows and the 164,475,496-byte XLSX yielded 85,000.
    All succeeded on attempt 1. The maximum API peak was 141,844,480 bytes,
    below 300,000,000. See [benchmarks](benchmarks.md) for both scales and
    the repeat measurements.
  - **Manual Compose check.** `make up` and `admin create demo` passed with the
    standalone `docker-compose` client. A valid CSV succeeded and a broken CSV
    failed with `csv_field_count`, both on attempt 1. For trace
    `23d43fde11bf4132be985f129392ab75`, the Tempo response gave these linked
    spans, in parent order. All had the three id attributes.

    | Service | Name | parentSpanId | spanId |
    | --- | --- | --- | --- |
    | api | POST /v1/conversions | `Q2T9Nn7R8tM=` | `YR3rEgQYO44=` |
    | housekeeper | publish | `YR3rEgQYO44=` | `1j8GjtnNBCU=` |
    | worker | convert | `1j8GjtnNBCU=` | `hFhPmwcAN78=` |
    | housekeeper | publish | `hFhPmwcAN78=` | `NCvQr3DG7/s=` |

    The two curl queries returned these Prometheus names and queue wait bucket `le` values.

    ```text
    ["parquet_conversion_seconds_bucket","parquet_conversion_seconds_count","parquet_conversion_seconds_sum",
     "parquet_dead_letters","parquet_failures_total","parquet_input_bytes_bucket","parquet_input_bytes_count",
     "parquet_input_bytes_sum","parquet_jobs","parquet_oldest_queued_job_seconds","parquet_outbox_oldest_unsent_seconds",
     "parquet_queue_wait_seconds_bucket","parquet_queue_wait_seconds_count","parquet_queue_wait_seconds_sum"]
    ["0","5","10","25","50","75","100","250","500","750","1000","2500","5000","7500","10000","+Inf"]
    ```

    Grafana returned `"Parquet conversions"` and
    `["parquet-dead","parquet-failures","parquet-outbox","parquet-queue"]`.
    The otel-lgtm container started at `2026-12-21T02:15:46.128913442Z`.
    All four rules in `"Conversions"` showed `"interval":60` for the group and
    `"health":"ok","lastEvaluation":"2026-12-21T02:17:00Z","state":"inactive"`.
    `docker-compose -p parquet-net10 down -v` removed the stack and volumes.

- **Phase f: done** (2026-12-22). Ported the single-node kind setup, demo backing
  services, Helm chart and five gateway proofs. There are 4,549 C# lines under
  `src/` excluding SDK output. See §§4.2, 4.5 and 4.9 for the CLI, deployment
  and proof differences. The worker's existing cancellation guard and 1190 s
  shutdown timeout fit the chart's 1200 s grace. The API keeps its HTTP readiness
  probe so checks do not start another runtime in the pod. NetworkPolicies deny
  traffic by default. Only Traefik can reach the two API replicas on 8000.
  - **Local checks.** `make tools`, locked `make restore`, `make check` and
    `bash -n scripts/cluster.sh` passed on macOS arm64. Formatting was clean,
    the build had zero warnings and all 313 unit tests and proof runner checks
    passed. `make integration` passed the migration round trip, 62 tests before
    starting consumers and 10 worker and broker tests. The admin cases verified
    exact stdout for a finished conversion, empty output and exit 0 for an unused
    prefix, and the existing usage line and exit 1 for missing or extra arguments.
  - **Chart comparison.** With both `values.yaml` and `values-local.yaml`,
    Helm 4.3.3 lint reported `0 chart(s) failed` and template succeeded. Both
    renders differed from Python only in four image references and removal of
    the Alembic comment and migration hook's `S3_ENDPOINT`. The only local manifest
    changes were the host port and removal of `+psycopg` from the database URL.
  - **Cluster.** On arm64 Colima with no existing cluster, `make cluster` took
    216.27 s. Both install and upgrade completed the migration Job. Helm history
    showed revision 2 deployed. All four backing and four application pods were
    Ready with zero restarts. In the KEDA namespace, `kubectl describe` showed
    one operator restart, last state Terminated, reason Completed, exit 0.
    Its previous log reported a planned exit after refreshing certificate secrets.
    The Compose guard refused to start with the cluster up. An unknown proof
    (`bogus`) exited 2 from make and left no proof directory.
  - **Kind proofs.** Each ran once with one Running worker, none terminating
    and zero QUEUED or RUNNING jobs at the start. All five exited 0 and removed
    their temporary directories. No application or backing pod restarted or
    was OOM-killed. Proof 4 and SIGTERM each produced 511,999 rows and only the
    successful attempt's Parquet object. Proof 6 passed with Kestrel's minimum
    rate unchanged. Proof 10 returned ten distinct Locations and scaled down
    one worker at a time. Proof 7 observed both final responses before 100.
    See [benchmarks](benchmarks.md#kubernetes-kind) for inputs and timing boundaries.

    <details>
    <summary>Proof output and total time per make invocation</summary>

    ```text
    kill (156.12 s)
    converter active pod/worker-794c97bc46-f7flv
    pod "worker-794c97bc46-f7flv" force deleted from parquet namespace
    01a29c49-21ce-70ec-b8ab-91cf57a20655 SUCCEEDED 2 None
    one result 141.8 s after deletion

    slow (100.74 s)
    202 96.2 seconds
    01a29c4b-7606-759f-aa3e-a1fd57522fe6 SUCCEEDED 1 None

    scale (230.13 s)
    0.0 s ready 1
    18.4 s ready 4
    107.7 s ready 3
    166.3 s ready 2
    227.9 s ready 1
    01a29c4d-004c-739a-91f6-86a9eba9b9b3 SUCCEEDED 1 None
    01a29c4d-00b6-7514-8113-99194c848b69 SUCCEEDED 1 None
    01a29c4d-004c-739a-91f6-86a8c1c9c940 SUCCEEDED 1 None
    01a29c4d-0011-77c9-a5fd-8bc6b8eb7abc SUCCEEDED 1 None
    01a29c4d-004c-739a-91f6-86aaa6a0aec2 SUCCEEDED 1 None
    01a29c4d-0017-73f7-8ad0-9c2916f8bdf1 SUCCEEDED 1 None
    01a29c4d-000a-7161-b2e1-4ff3d29c311d SUCCEEDED 1 None
    01a29c4d-00b6-7514-8113-9918e05187b2 SUCCEEDED 1 None
    01a29c4d-0062-71b4-867c-74b72950c3bf SUCCEEDED 1 None
    01a29c4d-0006-7049-acd2-c4242712c8c7 SUCCEEDED 1 None

    term (22.781 s)
    converter active pod/worker-794c97bc46-kjg9s
    pod "worker-794c97bc46-kjg9s" deleted from parquet namespace
    01a29c50-93f9-703e-bdb9-72d1258da189 SUCCEEDED 1 None
    one result 11.2 s after deletion

    limits (2.567 s)
    734003201 HTTP/1.1 413 Request Entity Too Large
    1024 HTTP/1.1 429 Too Many Requests
    ```

    </details>

  - **Smoke and isolation.** Through Traefik, health returned `"ok"`. The smoke
    client's two-line CSV went from QUEUED to SUCCEEDED on poll 2. The API's
    TCP connection to RabbitMQ timed out with exit 124. SeaweedFS to API timed
    out and anonymous bucket listing returned 403. `make cluster-down` removed
    the node and its volume. Docker's cluster label filter and `kind get clusters`
    were empty. The retained application image is `parquet-net10:local`.

- **Phase g: done** (2026-12-22). CI and documentation are implemented.
  Hosted run 50990944592 on `6a8cdb7` (2026-12-22) passed check, integration,
  image and kind, which is the §8 phase g check. There are 4,549 C# lines
  under `src/` excluding SDK output.
  - **CI.** Commit `6a8cdb7` kept check and integration, added cancellation
    of superseded runs on the same ref, and added image and kind jobs. All
    actions are pinned by SHA. The image job fails on fixable HIGH or
    CRITICAL vulnerabilities in `parquet-net10:local`. The 60-minute kind
    job uses the repository kubeconfig, masks the key, submits a CSV through
    Traefik at `http://127.0.0.1:38080`, polls for success and always requests
    teardown. The kill and term proofs now derive the expected rows from
    `CSV_MIB`, retaining the 500 MiB default.
  - **Documents.** The [README](../README.md) covers both stacks, all three
    uploads, polling, limits and administration. The [runbook](runbook.md)
    covers problems, conversion errors, alerts and private replay.
    Added the [architecture](architecture.md), [format guide](add-a-format.md)
    and [ten-minute demo](demo.md). Kept all eleven [decisions](adr/).
    ADR 0005 explains why C# now performs normalisation. ADR 0010 uses the
    port's source budget. The [benchmarks](benchmarks.md) retain only this
    port's measurements and distinguish observed times from configured limits.
  - **Document checks.** `RunbookTests` uses the pinned SDK's Roslyn assemblies
    to find explicit and target-typed `ConversionError` constructions, including
    conditional codes. It checks those rows, HTTP codes and statuses from
    `Problems.Catalogue` and every rule title in `deploy/compose/alerts.yaml`.
    `ApiTests.IntegrationGuide` also checks the total operation count, a single
    security scheme per protected operation and nonempty success content.
  - **First local pass.** On macOS arm64, `make tools`, locked `make restore`,
    `make build` and `scripts/proof_rabbit_loss.sh` passed. Both proof jobs
    succeeded on attempt 1. The SHA-256-verified Trivy 0.70.0 binary returned
    zero for the arm64 image with the workflow's vulnerability filter.
    No package override was needed. The classic builder failed to cross-build.
    Buildx produced a linux/amd64 image. Disk space fell below 4 GiB during
    the scan, so work stopped after cleanup. Claude fixed the two xUnit1051
    diagnostics in the new tests and reported a passing `make check`
    (315 tests) before pushing `6a8cdb7`.
  - **Documentation pass.** Checked the commands and references against the
    source, Makefile, workflow and manifests. Ran the demo's local source
    excerpts, broker log check and phase f playback commands. Checked local
    Markdown links and shell block syntax. The separate single-process
    `dotnet build --no-restore -warnaserror -m:1 -p:UseSharedCompilation=false`
    succeeded with zero warnings. The in-process xUnit runner passed all
    314 selected tests, including both runbook checks. The proof runner
    checks in `bash tests/proof_scripts.sh` passed with their test doubles.

## Not verified

- **Phase g local check.** The documentation pass could not independently
  reproduce Claude's `make check`. The sandbox denied the Roslyn build
  host's local socket bind during `dotnet format --verify-no-changes --no-restore`
  (permission denied, exit 134). Make stopped before build and `make test`.
  The separate unit run excluded `JsonReaderTests.LargeEnvelopeFitsInLimitedManagedHeap`.
  Its 300 MiB input and decoded scratch files would risk the 4 GiB reserve
  with only 4.3 GiB free.
- **Phase g on amd64.** Hosted run 50990944592 built the image, passed the
  Trivy scan and converted a CSV through Traefik on linux/amd64. It also ran
  the integration suite, `make cluster` and `make cluster-down`. The kind
  proofs and the demo were not run there.
- **Outside every proof.** Production S3, an external identity provider and
  sustained load were not tried; tests use local services and demo credentials.
  The kind job was not tried on a private repository's 2 vCPU / 7 GB runner.
  No paging contact point was configured or tested.
- **Phase g local commands.** The documentation pass was offline and excluded
  Docker, Compose, kind, image builds and Trivy. Earlier results above apply
  only to the versions and runs described. The following commands and flows
  were checked against source but were not run in this pass.
  - **Setup and CI.** `make tools`, `make restore`, `make build`, the Trivy
    action, `make integration` and `env -u COMPOSE -u DOTNET_ROOT scripts/integration.sh`.
    The strengthened live OpenAPI assertions have no local phase g result.
  - **README.** `make up`, `make down`, both Compose client variants and the
    kind `kubectl exec` key creation. The CSV, XLSX and JSON curl submissions,
    polling, result download, history pagination, docs and schema retrieval
    were not exercised on either stack. This includes the `jq` pipelines.
    The `compose run` examples for `admin create`, `list`, `rotate`, `revoke`,
    `grant`, `ungrant`, `limits`, `objects`, `requeue` and both worker replay
    forms were not run.
  - **Runbook.** The status, history, health and OpenAPI curl queries,
    `compose ps -a`, both `compose logs` commands, `pg_isready`,
    `rabbitmq-diagnostics alarms`, `rabbitmqctl list_queues` and the three
    `psql` queries were not run. Neither were the worker shell's
    `parquet-service admin replay "$job"`, `echo "$?"`, `ls -l "$job"`,
    `cat "$job/report.json"` and `exit`, or the host's list and requeue
    operations.
  - **Compose proofs.** No rerun of `scripts/proof_rabbit_loss.sh` with log
    capture, `scripts/proof_large.sh` (including `make proof PROOF=large`
    and `CSV_MIB=30 XLSX_ROWS=16000`) or `scripts/proof_kill_worker.sh`
    (default and `CSV_MIB=96`).
  - **Kind.** `make cluster`, the workflow's health, key creation, CSV POST
    and status loop, `kubectl get pods`, `kubectl get hpa`, `make kind-proof`
    with `PROOF=kill` (default and `CSV_MIB=128`), `term`, `slow`, `limits`
    and `scale`, and `make cluster-down` were not run. The smaller demo
    workload has no kind timing or live converter detection result.
  - **Extension example.** The TSV registration, test body, SQL upgrade and
    downgrade, new media type and end-to-end submission are proposed changes.
    The existing test suite covers the current three formats.

- Phase e had no independent adversarial review: the review agents stopped on a usage
  limit. Claude reran `make check` (313 tests), `make integration` (61 + 10), proofs 3
  (full size; API peak at most 144,093,184 bytes), 4, 5, 9 and telemetry, and the
  347-case API differential (337 identical, 0 hard differences), and read the diff
  against the Python telemetry code.
  Claude then ran one scenario on the Python and .NET stacks (2026-12-22): requests,
  rows, traces and stdout matched after normalising ids and times. .NET sent no metric
  exemplars, unlike Python; setting the trace-based exemplar filter fixed that. The
  other differences seen are those in §4.8.
- The production resource sizes were linted and rendered only. The kind proofs
  used local sizes on arm64. They did not measure memory peaks or output sizes.
  The S3 listing checks covered zero and one object, without forcing a second page.
- Phase d exercised Expect directly against Kestrel. The four-way race used
  one API process. The two-process checks covered
  shared buckets, replay, capacity and independent slots. No lost commit reply
  or storage delete failure was injected.
- The four Grafana rules loaded and evaluated successfully. They were never
  forced to fire. Proof 3 measured sequential uploads. Peak memory with eight concurrent full-size uploads remains unverified.
- The 900 s and 1500 s deadlines and the full 1190 s shutdown window were
  not exercised to expiry. Live S3 timeouts and aged multipart and orphan cleanup
  were not tested in this pass. The UUID tests cover key parsing without aging objects.
- The AMQP checks used plain loopback connections, with no broker TLS test.
- Hosted Actions ran the check and integration jobs from phase b, and image and
  kind from phase g; they do not run the proofs.
  The review checked connection option mapping and connected with `sslmode=disable`. It did
  not exercise a TLS-enabled database or certificate validation.

- **Known XLSX limitation.** Bytewise CRC checks and XML scanning made Release about 2× slower than Python on worksheets padded with hundreds of MiB of whitespace in review. Ordinary workbooks were 2–4× faster.
- The local native image check used arm64 Colima. Only macOS arm64 had a
  real local tool installation. The Linux arm64 failure path
  was tested with simulated `uname` and an already installed SDK stub.
- The sandbox denied the clock-rate query needed for RSS output from `/usr/bin/time -l`.
  Peak RSS comes from `os.wait4` on macOS and can undercount compressed memory. Timings are
  single-machine measurements, not guarantees for other hosts.
- Python did not finish a separate headerless probe with one nonempty cell and 1,048,576
  empty cells in 180 seconds. The comparison uses the review's populated wide record, which
  exceeds the character budget, and checks both empty and duplicate names with headers enabled.
- The JSON nesting boundary was measured for the Python CLI on macOS arm64. Python's C stack
  capacity can vary by platform. Very high DuckDB thread counts depend on host resource limits.
- The generator checks all one- and two-byte inputs and enumerates the longer units. Testing
  arbitrary concatenations and chunk boundaries is sample-based. Exhaustive parity for every
  Unicode sequence and malformed workbook remains unverified.
