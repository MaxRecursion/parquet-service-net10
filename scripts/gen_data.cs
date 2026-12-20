#:property PublishAot=false
#:property AssemblyName=ParquetNet10Data
#:property RestorePackagesWithLockFile=false
// .NET 10 file-based app. All proof data lives in the script's disposable directory.
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

var directory = Environment.GetEnvironmentVariable("PROOF_DATA") ?? throw new InvalidOperationException("Missing PROOF_DATA.");
int mib = int.Parse(Environment.GetEnvironmentVariable("CSV_MIB")!, CultureInfo.InvariantCulture);
string csv = Path.Join(directory, "large.csv");
var rng = new Random(42);
byte[] bytes = new byte[762];
using (var writer = new StreamWriter(csv, false, new UTF8Encoding(false)))
{
    writer.Write("id," + new string('p', 1020) + "\n");
    for (int i = 1; i < mib * 1024; i++)
    {
        rng.NextBytes(bytes);
        writer.Write($"{i:D6},{Convert.ToBase64String(bytes)}\n");
    }
}
if (new FileInfo(csv).Length != (long)mib << 20) throw new InvalidDataException();
if (args is ["kill_worker"]) return;

string json = Path.Join(directory, "large.json");
using (var input = File.OpenRead(csv))
using (var output = File.Create(json))
{
    output.Write("{\"filename\":\"large.csv\",\"encoding\":\"base64\",\"data\":\""u8);
    byte[] chunk = new byte[3 << 18];
    while (input.ReadAtLeast(chunk, chunk.Length, false) is int n && n > 0)
        output.Write(Encoding.ASCII.GetBytes(Convert.ToBase64String(chunk, 0, n)));
    output.Write("\"}"u8);
}
if (new FileInfo(json).Length >= 700 << 20) throw new InvalidDataException();

int rows = int.Parse(Environment.GetEnvironmentVariable("XLSX_ROWS")!, CultureInfo.InvariantCulture);
string xlsx = Path.Join(directory, "large.xlsx");
using (var zip = ZipFile.Open(xlsx, ZipArchiveMode.Create))
{
    const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    const string package = "http://schemas.openxmlformats.org/package/2006/relationships";
    void Part(string name, string xml)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(xml);
    }
    Part("[Content_Types].xml", """
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
          <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
          <Default Extension="xml" ContentType="application/xml"/>
          <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
          <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
        </Types>
        """);
    Part("_rels/.rels", $"""
        <Relationships xmlns="{package}"><Relationship Id="rId1" Type="{rel}/officeDocument" Target="xl/workbook.xml"/></Relationships>
        """);
    Part("xl/workbook.xml", $"""
        <workbook xmlns="{main}" xmlns:r="{rel}"><sheets><sheet name="Sheet" sheetId="1" r:id="rId1"/></sheets></workbook>
        """);
    Part("xl/_rels/workbook.xml.rels", $"""
        <Relationships xmlns="{package}"><Relationship Id="rId1" Type="{rel}/worksheet" Target="worksheets/sheet1.xml"/></Relationships>
        """);
    using var entry = zip.CreateEntry("xl/worksheets/sheet1.xml").Open();
    using var sheet = XmlWriter.Create(entry);
    sheet.WriteStartElement("worksheet", main);
    sheet.WriteStartElement("sheetData", main);
    void Inline(string value)
    {
        sheet.WriteStartElement("c", main);
        sheet.WriteAttributeString("t", "inlineStr");
        sheet.WriteStartElement("is", main);
        sheet.WriteElementString("t", main, value);
        sheet.WriteEndElement();
        sheet.WriteEndElement();
    }
    rng = new Random(43);
    bytes = new byte[1920];
    sheet.WriteStartElement("row", main);
    Inline("id");
    Inline("payload");
    sheet.WriteEndElement();
    for (int i = 0; i < rows; i++)
    {
        rng.NextBytes(bytes);
        sheet.WriteStartElement("row", main);
        sheet.WriteStartElement("c", main);
        sheet.WriteElementString("v", main, i.ToString(CultureInfo.InvariantCulture));
        sheet.WriteEndElement();
        Inline(Convert.ToBase64String(bytes));
        sheet.WriteEndElement();
    }
    sheet.WriteEndElement();
    sheet.WriteEndElement();
}
if (rows >= 85000 && new FileInfo(xlsx).Length < 150 << 20) throw new InvalidDataException();
