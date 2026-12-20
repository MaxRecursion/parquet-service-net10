using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DuckDB.NET.Data;
using DuckDB.NET.Native;
using ParquetService.Convert.Readers;

namespace ParquetService.Convert;

internal static class Command
{
    internal const string Usage = "usage: parquet-service convert --input F --format csv|xlsx|json --output O --report R [options]";
    internal const string Version = "0.1.0";
    private static readonly Dictionary<string, Reader> ReadersByFormat = new()
    {
        ["csv"] = CsvReader.Read,
        ["xlsx"] = XlsxReader.Read,
        ["json"] = JsonReader.Read
    };

    internal static string[] CommandArgs(string input, string format, string output, string report,
        Options opts, string jobId, string sha, string memoryLimit, int threads) =>
        ["parquet-service", "convert", "--input", input, "--format", format, "--output", output, "--report", report,
            .. opts.ToArgs(), "--job-id", jobId, "--source-sha256", sha, "--memory-limit", memoryLimit,
            "--threads", threads.ToString(CultureInfo.InvariantCulture)];

    [DllImport("libc", EntryPoint = "sysconf")]
    private static extern long SystemConfiguration(int name);

    internal static string DefaultMemoryLimit()
    {
        long limit = 0;
        try
        {
            if (long.TryParse(File.ReadAllText("/sys/fs/cgroup/memory.max"), CultureInfo.InvariantCulture, out var bytes))
                limit = bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // _SC_PHYS_PAGES on Darwin and Linux. The GC budget can be much smaller.
        if (limit == 0) limit = SystemConfiguration(OperatingSystem.IsMacOS() ? 200 : 85) * Environment.SystemPageSize;
        return $"{Math.Max(limit / 2 / (1 << 20), 256)}MiB";
    }

    private static readonly string[] Flags = ["input", "format", "output", "report", "job_id", "source_sha256",
        "memory_limit", "threads", .. Options.Keys, "help"];

    private static string[] Matches(string prefix) =>
        Flags.Where(k => k.Replace('_', '-').StartsWith(prefix, StringComparison.Ordinal)).ToArray();

    private static bool IsOption(string token)
    {
        if (token.Length < 2 || token[0] != '-') return false;
        if (token.StartsWith("-h", StringComparison.Ordinal)) return true;
        if (token.Contains(' '))
            return token.StartsWith("--", StringComparison.Ordinal) && Matches(token[2..].Split('=')[0]).Length > 0;
        return !Regex.IsMatch(PyCompat.Digits(token), @"^-\.?[0-9]");
    }

    private static int UsageError(string message)
    {
        Console.Error.WriteLine(Usage);
        Console.Error.WriteLine(message);
        return 2;
    }

    // argparse handles actions in order. Unknown arguments are checked at the end.
    private static int? Parse(string[] args, Dictionary<string, string> values)
    {
        bool unknown = false;
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (token == "--") return UsageError("unrecognized arguments");
            bool shortHelp = token.StartsWith("-h", StringComparison.Ordinal);
            if (!shortHelp && !token.StartsWith("--", StringComparison.Ordinal)) { unknown = true; continue; }
            var pair = token[2..].Split('=', 2);
            var keys = shortHelp ? ["help"] : Matches(pair[0]);
            if (keys.Length == 0) { unknown = true; continue; }
            if (keys.Length > 1) return UsageError($"ambiguous option: --{pair[0]}");
            string key = keys[0], flag = "--" + key.Replace('_', '-');
            if (key == "help")
            {
                if (pair.Length == 2 && (!shortHelp || pair[0] == ""))
                    return UsageError("argument -h/--help: ignored explicit argument");
                Console.WriteLine(Usage);
                Console.WriteLine(string.Join(" ", Flags.Skip(4).SkipLast(1).Select(k => "[--" + k.Replace('_', '-') + " VALUE]")));
                return 0;
            }
            if (pair.Length == 1 && (++i >= args.Length || IsOption(args[i])))
                return UsageError($"argument {flag}: expected one argument");
            string value = pair.Length == 2 ? pair[1] : args[i];
            if (key == "threads")
            {
                try { value = PyCompat.Integer(value).ToString(CultureInfo.InvariantCulture); }
                catch (FormatException) { return UsageError("argument --threads: invalid int value"); }
            }
            if (key == "format" && !Options.Formats.Contains(value)) return UsageError("argument --format: invalid choice");
            values[key] = value;
        }
        if (unknown || !Flags.Take(4).All(values.ContainsKey)) return UsageError("invalid arguments");
        return null;
    }

    internal static int Run(string[] args)
    {
        Dictionary<string, string> values = [];
        if (Parse(args, values) is int exit) return exit;
        string report = values["report"], output = values["output"];
        object result;
        try
        {
            var opts = Options.Parse(values["format"], values.Where(p => Options.Keys.Contains(p.Key)).ToDictionary());
            result = ConvertFile(values, opts);
        }
        catch (ConversionError e)
        {
            if (File.Exists(output)) File.Delete(output);
            if (!Report(report, new { ok = false, error = e.AsDict() })) return 1;
            Console.Error.WriteLine(Dumps(new { error = e.Code, line = e.Line, message = e.Message }));
            return 2;
        }
        catch (Exception e)
        {
            // Native error messages can include cell values. Keep only class and source locations.
            string type = e switch
            {
                DuckDBException db => DuckError(db),
                FileNotFoundException or DirectoryNotFoundException => "FileNotFoundError",
                OverflowException => "OverflowError",
                _ => e.GetType().Name
            };
            var where = new StackTrace(e, true).GetFrames().Where(f => f.GetFileName() != null).Take(6).Reverse()
                .Select(f => $"{Path.GetFileName(f.GetFileName())}:{f.GetFileLineNumber()} in {f.GetMethod()?.Name}").ToArray();
            var error = new
            {
                code = "internal_error",
                message = $"{type} inside the converter.",
                hint = "Replay the job locally with the stored command to see the full error.",
                where
            };
            if (File.Exists(output)) File.Delete(output);
            if (!Report(report, new { ok = false, error })) return 1;
            Console.Error.WriteLine(Dumps(new { error = error.code, type, where }));
            if (Environment.GetEnvironmentVariable("CONVERTER_DEBUG") == "1") Console.Error.WriteLine(e.StackTrace);
            return 3;
        }
        return Report(report, result) ? 0 : 1;
    }

    private static double Seconds(long start) => Math.Round(Stopwatch.GetElapsedTime(start).TotalSeconds, 3);

    private static object ConvertFile(Dictionary<string, string> args, Options opts)
    {
        string output = Path.GetFullPath(args["output"]);
        string folder = Path.GetDirectoryName(output)!;
        string scratch = Directory.CreateDirectory(Path.Combine(folder, ".convert")).FullName;
        long start = Stopwatch.GetTimestamp();
        double read_s, types_s, write_s;
        string[] names, types;
        long rows;
        try
        {
            string path = Path.Combine(scratch, "normalised.csv");
            var reader = ReadersByFormat[args["format"]];
            (names, rows) = Normalise.Run(reader(args["input"], opts, scratch), opts, path);
            read_s = Seconds(start);
            string? limit = args.GetValueOrDefault("memory_limit");
            using var con = Parquet.Connect(folder, string.IsNullOrEmpty(limit) ? DefaultMemoryLimit() : limit,
                PyCompat.Integer(args.GetValueOrDefault("threads", "2")));
            Parquet.RegisterSource(con, path, names.Length);
            long step = Stopwatch.GetTimestamp();
            types = Types.Decide(con, names, opts);
            types_s = Seconds(step);
            step = Stopwatch.GetTimestamp();
            Parquet.Write(con, names, types, opts, output, args.GetValueOrDefault("job_id", ""), args.GetValueOrDefault("source_sha256", ""));
            write_s = Seconds(step);
            if (Parquet.CountRows(con, output) != rows) throw new InvalidOperationException("Row count mismatch.");
        }
        finally
        {
            try { Directory.Delete(scratch, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new
        {
            ok = true,
            rows,
            schema = names.Select((name, i) => new { name, type = types[i] }),
            output_bytes = new FileInfo(output).Length,
            timings = new { read_s, types_s, write_s, total_s = Seconds(start) },
            service_version = Version
        };
    }

    private sealed class SecondsConverter : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetDouble();
        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) =>
            writer.WriteRawValue(PyCompat.FloatRepr(value));
    }

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Indented = new(Compact) { WriteIndented = true, Converters = { new SecondsConverter() } };

    internal static string Json(object body, bool pretty = false)
    {
        // ensure_ascii=False also leaves astral characters literal. Skip escaped backslashes.
        return Regex.Replace(JsonSerializer.Serialize(body, pretty ? Indented : Compact), @"\\\\|\\u([0-9A-Fa-f]{4})", m =>
        {
            if (!m.Groups[1].Success) return m.Value;
            char c = (char)int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return c < 32 ? m.Value.ToLowerInvariant() : c.ToString();
        });
    }

    // Prepare failures can lack a native type. Accept only known class names,
    // never arbitrary text from a message that may include user data.
    internal static string DuckError(DuckDBException error)
    {
        var type = error.ErrorType;
        if (type == DuckDBErrorType.Invalid)
        {
            int end = error.Message.IndexOf(" Error:", StringComparison.Ordinal);
            if (end > 0 && Enum.TryParse<DuckDBErrorType>(error.Message[..end].Replace(" ", "", StringComparison.Ordinal),
                true, out var parsed) && Enum.IsDefined(parsed)) type = parsed;
        }
        return DuckError(type);
    }

    private static string DuckError(DuckDBErrorType type) => type switch
    {
        DuckDBErrorType.Http => "HTTPException",
        DuckDBErrorType.Io => "IOException",
        DuckDBErrorType.MismatchType => "TypeMismatchException",
        DuckDBErrorType.Invalid or DuckDBErrorType.UnknownType or DuckDBErrorType.Decimal or
        DuckDBErrorType.DivideByZero or DuckDBErrorType.ObjectSize or DuckDBErrorType.Expression or
        DuckDBErrorType.Planner or DuckDBErrorType.Scheduler or DuckDBErrorType.Executor or
        DuckDBErrorType.Index or DuckDBErrorType.Stat or DuckDBErrorType.Settings or DuckDBErrorType.Network or
        DuckDBErrorType.Optimizer or DuckDBErrorType.NullPointer or DuckDBErrorType.ParameterNotResolved or
        DuckDBErrorType.ParameterNotAllowed or DuckDBErrorType.MissingExtension or DuckDBErrorType.Autoload => "Error",
        _ => type + "Exception"
    };

    // json.dumps defaults for stderr. Only add spaces outside strings.
    internal static string Dumps(object body)
    {
        string spaced = Regex.Replace(Json(body), """("(?:[^"\\]|\\.)*")|[:,]""",
            m => m.Groups[1].Success ? m.Value : m.Value + " ", RegexOptions.NonBacktracking);
        return Regex.Replace(spaced, @"[^\x20-\x7e]", m => $"\\u{(int)m.Value[0]:x4}");
    }

    private static bool Report(string path, object body)
    {
        try
        {
            string tmp = Path.ChangeExtension(path, ".tmp");
            File.WriteAllText(tmp, Json(body, true));
            File.Move(tmp, path, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(e.GetType().Name);
            return false;
        }
    }
}
