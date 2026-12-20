using System.Text;
using DuckDB.NET.Data;

namespace ParquetService.Tests;

public sealed class FidelityTests : ConverterTests
{
    [Fact]
    public void LeadingZerosStayText()
    {
        Schema(Run("zip,n\n00123,0\n00456,0.5\n"), "zip:VARCHAR n:DOUBLE");
        var rows = Rows();
        Row(rows[0], "00123", 0d);
        Row(rows[1], "00456", 0.5);
    }

    [Fact]
    public void TwentyDigitNumbersStayText()
    {
        Schema(Run("id,other\n12345678901234567890,1.5\n42,99999999999999999999\n"), "id:VARCHAR other:VARCHAR");
        var rows = Rows();
        Row(rows[0], "12345678901234567890", "1.5");
        Row(rows[1], "42", "99999999999999999999");
    }

    [Fact]
    public void IsoDatesAndTimestamps()
    {
        Schema(Run("d,ts,tz\n2026-01-02,2026-01-02T03:04:05,2026-01-02T03:04:05Z\n" +
            "2026-12-31,2026-12-31 23:59:59.123456,2026-12-31T23:59:59+02:00\n"), "d:DATE ts:TIMESTAMP tz:TIMESTAMPTZ");
        var rows = Rows();
        Assert.Equal(new DateOnly(2026, 1, 2), rows[0][0]);
        Row(rows[1], new DateOnly(2026, 12, 31), new DateTime(2026, 12, 31, 23, 59, 59).AddMicroseconds(123456),
            new DateTime(2026, 12, 31, 21, 59, 59, DateTimeKind.Utc));
    }

    [Fact]
    public void InvalidIsoDateStaysText() => Schema(Run("d\n2026-02-30\n"), "d:VARCHAR");

    [Fact]
    public void AmbiguousDateStaysTextUnlessDateFormat()
    {
        Schema(Run("d\n01/02/2026\n"), "d:VARCHAR");
        Schema(Run("d\n01/02/2026\n", "--date-format", "%d/%m/%Y"), "d:DATE");
        Row(Assert.Single(Rows()), new DateOnly(2026, 2, 1));
    }

    [Fact]
    public void QuotedCommasAndNewlines()
    {
        Run("a,b\n\"x, y\",\"line1\nline2\"\n\"say \"\"hi\"\"\",\r\n");
        Assert.Collection(Rows(), r => Row(r, "x, y", "line1\nline2"), r => Row(r, "say \"hi\"", null));
    }

    [Fact]
    public void EmptyCellsAreNullInEveryType()
    {
        Schema(Run("i,f,d,s\n1,1.5,2026-01-01,x\n,,,\n3,,,\n"), "i:BIGINT f:DOUBLE d:DATE s:VARCHAR");
        Assert.Collection(Rows(), r => Row(r, 1L, 1.5, new DateOnly(2026, 1, 1), "x"), r => Row(r, 3L, null, null, null));
    }

    [Fact]
    public void AllEmptyColumnIsText() => Schema(Run("a,b\n1,\n2,\n"), "a:BIGINT b:VARCHAR");

    [Fact]
    public void Emoji()
    {
        Run("name,icon\nrocket,🚀\nfamily,👨‍👩‍👧\n");
        Assert.Collection(Rows(), r => Row(r, "rocket", "🚀"), r => Row(r, "family", "👨‍👩‍👧"));
    }

    [Fact]
    public void BomIsRemovedFromTheFirstHeader() => Schema(Run("\ufeffid,name\n1,a\n"), "id:BIGINT name:VARCHAR");

    [Fact]
    public void WrongEncodingFailsAndNamesTheParameter()
    {
        byte[] data = Encoding.Latin1.GetBytes("name,city\nZoë,Köln\n");
        var error = Error(RunBytes(data, "csv"), "invalid_encoding", 2);
        Assert.Contains("encoding=", error.GetProperty("hint").GetString());
        RunBytes(data, "csv", "--encoding", "windows-1252");
        Row(Assert.Single(Rows()), "Zoë", "Köln");
    }

    [Fact]
    public void ExcelDateCells()
    {
        var book = Xlsx.Book(Xlsx.Row("day", "moment", "midnight_ts") +
            Xlsx.Row(new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5), new DateTime(2026, 1, 3)) +
            Xlsx.Row(new DateOnly(2026, 2, 3), new DateTime(2026, 2, 3, 4, 5, 6), new DateTime(2026, 1, 4, 12, 0, 0)));
        Schema(RunBytes(book, "xlsx"), "day:DATE moment:TIMESTAMP midnight_ts:TIMESTAMP");
        Row(Rows()[0], new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5), new DateTime(2026, 1, 3));
    }

    [Fact]
    public void NumericUntilRow300000ThenNa()
    {
        using (var file = File.CreateText(Input))
        {
            file.WriteLine("id,value");
            for (int i = 1; i <= 300000; i++) file.WriteLine($"{i},{i * 3}");
            file.WriteLine("300001,N/A");
        }
        var report = RunFile("csv");
        Assert.Equal(300001, report.GetProperty("rows").GetInt32());
        Schema(report, "id:BIGINT value:VARCHAR");
        Row(Assert.Single(Rows("SELECT * FROM read_parquet({file}) OFFSET 300000")), 300001L, "N/A");
    }

    [Fact]
    public void TypesTextKeepsEverythingText() => Schema(Run("a,b\n1,2026-01-01\n", "--types", "text"), "a:VARCHAR b:VARCHAR");

    [Fact]
    public void BooleansAreStrict() => Schema(Run("a,b\ntrue,yes\nFALSE,no\n"), "a:BOOLEAN b:VARCHAR");

    [Fact]
    public void DoublesRejectInfNanAndLeadingZeros() => Schema(Run("a,b,c\ninf,NaN,01.5\n"), "a:VARCHAR b:VARCHAR c:VARCHAR");

    [Fact]
    public void MixedOffsetsStayText() => Schema(Run("t\n2026-01-02T03:04:05Z\n2026-01-02T03:04:05\n"), "t:VARCHAR");

    [Fact]
    public void ColumnOverride()
    {
        Schema(Run("id,amount\n007,12.50\n8,3\n", "--columns", """{"id":"VARCHAR","AMOUNT":"decimal(18, 2)"}"""),
            "id:VARCHAR amount:DECIMAL(18,2)");
        Assert.Collection(Rows(), r => Row(r, "007", 12.50m), r => Row(r, "8", 3.00m));
    }

    [Fact]
    public void OverrideValueThatDoesNotFitFailsWithLineAndColumn()
    {
        var e = Error(Run("id,amount\n1,1.5\n2,\n3,1.234\n4,oops\n", "--columns", """{"amount":"DECIMAL(18,2)"}"""),
            "value_does_not_fit", 4);
        Assert.Equal("amount", e.GetProperty("column").GetString());
    }

    [Fact]
    public void OverrideBigintRejectsFractions() =>
        Error(Run("n\n1\n1.5\n", "--columns", """{"n":"BIGINT"}"""), "value_does_not_fit", 3);

    [Fact]
    public void OverrideUnknownColumn() => Error(Run("a\n1\n", "--columns", """{"b":"BIGINT"}"""), "unknown_columns");

    [Fact]
    public void DuplicateColumnNamesAreListed()
    {
        var e = Error(Run("id,name,ID\n1,a,2\n"), "duplicate_column_names", 1);
        Assert.Contains("'id', 'ID'", e.GetProperty("message").GetString());
    }

    [Fact]
    public void EmptyColumnNamesAreListed() =>
        Assert.Contains("2, 4", Error(Run("id,,name,\n1,2,3,4\n"), "empty_column_names", 1).GetProperty("message").GetString());

    [Theory]
    [InlineData(";", ";")]
    [InlineData("\t", "tab")]
    public void OneColumnWithOtherSeparatorSuggestsDelimiter(string sep, string option)
    {
        string data = $"id{sep}name\n1{sep}a\n";
        Assert.Contains("delimiter=" + option, Error(Run(data), "delimiter_suspected", 1).GetProperty("hint").GetString());
        Run(data, "--delimiter", option);
        Row(Assert.Single(Rows()), 1L, "a");
    }

    [Fact]
    public void BrokenQuoteFailsWithLine() => Error(Run("a,b\n1,ok\n2,\"never closed\n3,x\n"), "csv_malformed", 3);

    [Fact]
    public void WrongFieldCountFailsWithLine() => Error(Run("a,b\n1,2\n3,4,5\n"), "csv_field_count", 3);

    [Fact]
    public void LineNumbersCountEmbeddedNewlines() => Error(Run("a,b\n\"x\ny\nz\",1\n1,2,3\n"), "csv_field_count", 5);

    [Fact]
    public void HeaderFalseNamesColumns()
    {
        Schema(Run("1,a\n2,b\n", "--header", "false"), "column_1:BIGINT column_2:VARCHAR");
        Assert.Equal(2, Rows().Count);
    }

    [Fact]
    public void BlankLinesAreSkipped()
    {
        Run("\na\n1\n\n2\n");
        Assert.Collection(Rows(), r => Row(r, 1L), r => Row(r, 2L));
    }

    [Fact]
    public void XlsIsRejectedWithSaveAsHint()
    {
        var e = Error(RunBytes([0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1, .. new byte[100]], "xlsx"), "unsupported_excel_format");
        Assert.Contains("Save As", e.GetProperty("hint").GetString());
    }

    [Fact]
    public void XlsbIsRejected() =>
        Error(RunBytes(Xlsx.Zip(new() { ["xl/workbook.bin"] = "x" }), "xlsx"), "unsupported_excel_format");

    [Fact]
    public void WorkbookOverUncompressedCapIsRejected()
    {
        const string key = "XLSX_MAX_UNCOMPRESSED_BYTES";
        string? original = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "1000");
            Error(RunBytes(Xlsx.Book(Xlsx.Row("a")), "xlsx"), "workbook_too_large");
        }
        finally { Environment.SetEnvironmentVariable(key, original); }
    }

    [Fact]
    public void XlsxValuesAndSheetChoice()
    {
        var book = Xlsx.Book(Xlsx.Row("zip", "n", "f", "flag", "big", null) +
            Xlsx.Row("00123", 7, 0.1, true, "12345678901234567890") + Xlsx.Row(null, 8, 2.5, false, "1"), true);
        Schema(RunBytes(book, "xlsx", "--sheet", "Data"), "zip:VARCHAR n:BIGINT f:DOUBLE flag:BOOLEAN big:VARCHAR");
        Row(Rows()[0], "00123", 7L, 0.1, true, "12345678901234567890");
        Error(RunBytes(book, "xlsx", "--sheet", "Nope"), "sheet_not_found");
    }

    [Fact]
    public void XlsxCellsBeyondHeaderFail() =>
        Error(RunBytes(Xlsx.Book(Xlsx.Row("a", "b") + Xlsx.Row(1, 2, 3)), "xlsx"), "xlsx_cells_beyond_header", 2);

    [Fact]
    public void ParquetHasZstdAndKeyValueMetadata()
    {
        Run("a\n1\n", "--job-id", "J", "--source-sha256", "S");
        Assert.Collection(Rows("SELECT decode(key), decode(value) FROM parquet_kv_metadata({file}) ORDER BY 1"),
            r => Row(r, "job_id", "J"), r => Row(r, "service_version", "0.1.0"), r => Row(r, "source_sha256", "S"));
        Row(Assert.Single(Rows("SELECT DISTINCT compression FROM parquet_metadata({file})")), "ZSTD");
    }

    [Fact]
    public void DuckDbCannotTouchFilesOutsideTheJobFolder()
    {
        string job = Directory.CreateDirectory(Path.Combine(Folder, "job")).FullName;
        File.WriteAllText(Input, "a\n1\n");
        using var con = Parquet.Connect(job, "256MiB", 1);
        var ex = Assert.Throws<DuckDBException>(() => Parquet.Execute(con, $"SELECT * FROM read_csv({Sql.Literal(Input)})"));
        Assert.Contains("Permission", ex.Message);
        Assert.Throws<DuckDBException>(() => Parquet.Execute(con, "SET enable_external_access = true"));
        Assert.Throws<DuckDBException>(() => Parquet.Execute(con, "INSTALL httpfs"));
    }

    [Fact]
    public void SqlInjectionInNamesAndFormatsIsInert()
    {
        Schema(Run("\"a'); DROP TABLE x; --\",\"b\"\"c\"\n1,2\n"), "a'); DROP TABLE x; --:BIGINT b\"c:BIGINT");
        Run("d\n01/02/2026\n", "--date-format", "%d/%m/%Y'); SELECT 1; --");
    }
}
