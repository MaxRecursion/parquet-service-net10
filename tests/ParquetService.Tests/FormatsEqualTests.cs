using System.Text;
using System.Xml.Linq;

namespace ParquetService.Tests;

public sealed class FormatsEqualTests : ConverterTests
{
    private const string Csv = "id,zip,amount,day,moment,flag,note,big\r\n" +
        "1,00123,1.5,2026-01-02,2026-01-02 03:04:05,true,\"a, b\",12345678901234567890\r\n" +
        "2,00456,-0.25,2026-02-03,2026-02-03 04:05:06,false,\"say \"\"hi\"\"\nbye\",1\r\n" +
        "3,,,,,,😀 émoji,\r\n4,0,1e-05,1999-12-31,1999-12-31 23:59:59,true,,42\r\n";

    private static byte[] Envelope(string encoding)
    {
        string data = encoding == "text" ? Csv : System.Convert.ToBase64String(Encoding.UTF8.GetBytes(Csv));
        string body = Command.Dumps(new { data, encoding, filename = "t.csv" });
        return Encoding.UTF8.GetBytes(body.Replace("/", "\\/", StringComparison.Ordinal).Replace("+", "\\u002B", StringComparison.Ordinal));
    }

    [Fact]
    public void CsvXlsxAndJsonGiveIdenticalParquet()
    {
        const string expected = "id:BIGINT zip:VARCHAR amount:DOUBLE day:DATE moment:TIMESTAMP flag:BOOLEAN note:VARCHAR big:VARCHAR";
        Schema(Run(Csv), expected);
        var reference = Rows();
        var parts = Xlsx.Parts(Xlsx.Row("id", "zip", "amount", "day", "moment", "flag", "note", "big") +
            Xlsx.Row(1, "00123", 1.5, new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5), true, "a, b", "12345678901234567890") +
            Xlsx.Row(2, "00456", -0.25, new DateOnly(2026, 2, 3), new DateTime(2026, 2, 3, 4, 5, 6), false, "say \"hi\"\nbye", "1") +
            Xlsx.Row(3, null, null, null, null, null, "😀 émoji", null) +
            Xlsx.Row(4, "0", 1e-05, new DateOnly(1999, 12, 31), new DateTime(1999, 12, 31, 23, 59, 59), true, null, "42"));
        byte[] book = Xlsx.Zip(parts);
        var sheet = XElement.Parse(parts[Xlsx.Sheet]);
        XNamespace ns = sheet.Name.Namespace;
        var strings = new XElement(ns + "sst");
        foreach (var cell in sheet.Descendants(ns + "c").Where(c => (string?)c.Attribute("t") == "inlineStr"))
        {
            var inline = cell.Element(ns + "is")!;
            cell.SetAttributeValue("t", "s");
            inline.ReplaceWith(new XElement(ns + "v", strings.Elements().Count()));
            inline.Name = ns + "si";
            strings.Add(inline);
        }
        parts[Xlsx.Sheet] = sheet.ToString();
        parts["xl/sharedStrings.xml"] = strings.ToString();
        foreach (var (format, data) in new[] { ("xlsx", Xlsx.RealBook), ("xlsx", book), ("xlsx", Xlsx.Zip(parts)), ("json", Envelope("base64")), ("json", Envelope("text")) })
        {
            Schema(RunBytes(data, format), expected);
            Assert.Equal(reference, Rows());
        }
    }

    [Fact]
    public void ExtensionlessWorkerInput() => Schema(RunBytes(Xlsx.Book(Xlsx.Row("id") + Xlsx.Row(1)), "xlsx"), "id:BIGINT");
}
