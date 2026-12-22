# Add a format using TSV as an example

For tab-separated input today, send `text/csv` to
`POST /v1/conversions?delimiter=tab`. The following change would give TSV
its own media type and stored format. It is a worked example for a future
extension. The current release accepts `csv`, `xlsx` and `json`.

## 1. Register a streaming reader

The `Reader` delegate in [Normalise.cs](../src/ParquetService/Convert/Normalise.cs)
takes the input path, parsed `Options` and a scratch directory. Yield one
`(long Line, string[] Cells)` at a time, including the header. Preserve the
source line where each record starts, including after quoted newlines.
The worker saves the input without an extension. Select the reader by
format and leave header checks, empty rows and type inference to the
shared pipeline.

TSV can use [CsvReader.Read](../src/ParquetService/Convert/Readers/CsvReader.cs)
directly. Add this entry to `ReadersByFormat` in
[Command.cs](../src/ParquetService/Convert/Command.cs) and include `tsv` in
`Command.Usage`.

```csharp
["tsv"] = (input, opts, scratch) =>
    CsvReader.Read(input, opts with { Delimiter = "\t" }, scratch),
```

In [Options.cs](../src/ParquetService/Convert/Options.cs), extend `Options.Formats`
and the unknown-format hint in `Options.Parse`. Allow `encoding`, keep `sheet`
exclusive to XLSX and reject any explicit `delimiter` for TSV with
`invalid_option`. Update the applicability hints separately for each option.

Apply the tab **inside the reader**. Setting it in the options returned by
`Parse` would make `AsJson` persist a non-default delimiter. `Jobs.ClaimAsync`
parses those saved options again, and `ToArgs` builds the child's flags.
That path would reject the very job the API accepted.

## 2. Prove line numbers and output

In [FormatsEqualTests.cs](../tests/ParquetService.Tests/FormatsEqualTests.cs),
add a fact using the inherited [converter helpers](../tests/ParquetService.Tests/ConverterTests.cs).
The following is the body of the test after registering TSV.

```csharp
const string input = "id\tname\n1\t\"a\nb\"\n2\tc\n";
Schema(RunBytes(Encoding.UTF8.GetBytes(input), "tsv"), "id:BIGINT name:VARCHAR");
Assert.Collection(Rows(),
    row => Row(row, 1L, "a\nb"),
    row => Row(row, 2L, "c"));

const string broken = "id\tname\n1\t\"a\nb\"\n2\n";
Error(RunBytes(Encoding.UTF8.GetBytes(broken), "tsv"), "csv_field_count", 4);
```

The second data record starts on physical line 4. Add a rejection case for
`--delimiter` and a non-UTF-8 case with `--encoding`. Run `make check`.
For a format that needs its own parser, use `ConversionError` with literal
codes, safe messages and source positions. Document any new codes in the
[runbook](runbook.md) for [RunbookTests](../tests/ParquetService.Tests/RunbookTests.cs).

## 3. Extend the database constraint

The format check comes from [0001_initial.up.sql](../migrations/0001_initial.up.sql).
Keep existing migrations intact. Add the next numbered up/down SQL pair
under [migrations](../migrations/), following
[0002_content_type.up.sql](../migrations/0002_content_type.up.sql) and
[0002_content_type.down.sql](../migrations/0002_content_type.down.sql).
[Migrate.cs](../src/ParquetService/Migrate.cs) uses the first four digits
as the revision, discovers the files in order and commits each separately.

Use this upgrade for revision 0003.

```sql
ALTER TABLE jobs
    DROP CONSTRAINT jobs_format_check,
    ADD CONSTRAINT jobs_format_check CHECK (format IN ('csv', 'xlsx', 'json', 'tsv'));
```

For downgrade, restore the original three-value check. Let validation block
the downgrade while any TSV job remains, including completed history. In
[scripts/integration.sh](../scripts/integration.sh) update all three latest
`check_schema` expectations to `0001,0002,0003|7|t|t|t`. Check the downgrade
to 0002 on the disposable database as well. Keep the existing checks for
0001, zero and the repeated upgrade.

## 4. Expose the HTTP contract

- Add `"text/tab-separated-values" => "tsv"` in `Endpoints.Preflight`
  in [Endpoints.cs](../src/ParquetService/Api/Endpoints.cs).
- In [Docs.cs](../src/ParquetService/Api/Docs.cs), update the submission
  description in `Description` and add the media type to `Upload` with
  `Schema = Text("binary")` and `Example = "id\tname\n1\tAda\n"`.
  Update the `unsupported_media_type` hint in [Problems.cs](../src/ParquetService/Problems.cs),
  its runbook row and the [integration guide](../README.md#integration-guide).
- In [ApiTests.cs](../tests/ParquetService.IntegrationTests/ApiTests.cs), add
  `[InlineData("text/tab-separated-values", "tsv", "text/tab-separated-values")]`
  to `ContentIsOpaque`. In `IntegrationGuide` assert four request media types
  and include TSV in the binary schema checks. Exercise HTTP 400 for an
  explicit TSV delimiter.

Run `make integration` with kind down. The opaque upload test checks receipt
and the database constraint. For the full path, repeat the README submission
with the new media type and tab-separated bytes, poll to success and inspect
the result. Deploy the migration and compatible workers before enabling
the new upload type on any API replica.
