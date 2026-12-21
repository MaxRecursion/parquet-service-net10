using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using ParquetService.Convert;

namespace ParquetService.Api;

internal static class Docs
{
    internal static void Map(WebApplication app)
    {
        string[] methods = [HttpMethods.Get, HttpMethods.Head];
        app.MapMethods("/redoc", methods, () => Results.Content("""
            <!DOCTYPE html>
            <html>
            <head>
              <title>Parquet conversion service - ReDoc</title>
              <meta charset="utf-8"/>
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <link href="https://fonts.googleapis.com/css?family=Montserrat:300,400,700|Roboto:300,400,700" rel="stylesheet">
              <style>body { margin: 0; padding: 0; }</style>
            </head>
            <body>
              <noscript>ReDoc requires Javascript to function. Please enable it to browse the documentation.</noscript>
              <redoc spec-url="/openapi.json"></redoc>
              <script src="https://cdn.jsdelivr.net/npm/redoc@2/bundles/redoc.standalone.js"></script>
            </body>
            </html>
            """, "text/html; charset=utf-8")).ExcludeFromDescription();
        app.MapMethods("/openapi.json", methods, async (HttpContext ctx) =>
        {
            var provider = ctx.RequestServices.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
            var doc = await provider.GetOpenApiDocumentAsync(ctx.RequestAborted);
            Describe(doc);
            var json = await doc.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_1, ctx.RequestAborted);
            var schema = JsonNode.Parse(json)!;
            schema["openapi"] = "3.1.0";
            // The OpenAPI writer omits an explicit additionalProperties: true.
            foreach (var operation in schema["paths"]!.AsObject().SelectMany(p => p.Value!.AsObject()))
            {
                var responses = operation.Value!["responses"]!;
                var body = (responses["200"] ?? responses["202"])!["content"]!["application/json"]?["schema"];
                if ((string?)body?["type"] == "object") body!["additionalProperties"] = true;
            }
            await Problems.JsonAsync(ctx, schema);
        }).ExcludeFromDescription();
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.Value is not ("/docs" or "/docs/oauth2-redirect"))
            {
                await next(ctx);
                return;
            }
            if (!methods.Contains(ctx.Request.Method, StringComparer.OrdinalIgnoreCase))
                throw new ConversionError("method_not_allowed");

            // Swashbuckle renders its index on GET only. Buffer just these small HTML pages.
            var output = ctx.Response.Body;
            var method = ctx.Request.Method;
            var path = ctx.Request.Path;
            using var html = new MemoryStream();
            try
            {
                ctx.Request.Path = path == "/docs" ? "/docs/index.html" : "/docs/oauth2-redirect.html";
                ctx.Request.Method = HttpMethods.Get;
                ctx.Response.Body = html;
                await next(ctx);
            }
            finally
            {
                ctx.Response.Body = output;
                ctx.Request.Method = method;
                ctx.Request.Path = path;
            }
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength = html.Length;
            if (HttpMethods.IsGet(method)) await output.WriteAsync(html.GetBuffer().AsMemory(0, (int)html.Length));
        });
        app.UseSwaggerUI(o =>
        {
            o.RoutePrefix = "docs";
            // Serve /docs directly. The base must precede the first relative stylesheet.
            var index = o.IndexStream;
            o.IndexStream = () =>
            {
                using var reader = new StreamReader(index());
                string html = reader.ReadToEnd().Replace("<head>", """<head><base href="/docs/">""", StringComparison.Ordinal);
                return new MemoryStream(Encoding.UTF8.GetBytes(html));
            };
            o.SwaggerEndpoint("/openapi.json", "Parquet conversion service");
        });
    }

    private static OpenApiSchema Text(string? format = null) => new() { Type = JsonSchemaType.String, Format = format };

    private static OpenApiParameter Parameter(string name, OpenApiSchema schema, ParameterLocation location = ParameterLocation.Query,
        JsonNode? example = null) =>
        new() { Name = name, In = location, Schema = schema, Required = location == ParameterLocation.Path, Example = example };

    private const string SampleId = "019ec3ca-a270-7333-a111-cddca75da5e1";
    private const string SampleUrl = Endpoints.Base + "/" + SampleId;

    private static JsonNode Example(string operation)
    {
        var job = new
        {
            id = SampleId,
            links = new { self = SampleUrl, result = SampleUrl + "/result" },
            state = "QUEUED",
            attempt = 0,
            format = "csv"
        };
        return operation switch
        {
            "Health" => "ok",
            "Result" => "PAR1…PAR1",
            "History" => JsonSerializer.SerializeToNode(new { items = new[] { job } })!,
            _ => JsonSerializer.SerializeToNode(job)!
        };
    }

    private static string Description(string operation) => operation switch
    {
        "Health" => "GET /healthz checks process liveness without credentials or dependency checks.",
        "Submit" => """
            POST /v1/conversions accepts one raw file or JSON-wrapped CSV (default 700 MiB max).

            Send Expect: 100-continue with Content-Length to allow early rejection before upload
            (best effort through proxies). Reuse a printable Idempotency-Key only for identical
            retries. A match returns 202 with Idempotent-Replayed: true without comparing bytes.
            Changing filename, options or Content-Type with that key returns 422. Poll Location.

            Defaults are header=true and types=infer. Use header=false for generated names,
            types=text for strings or columns for JSON overrides such as {"id":"VARCHAR"}.
            CSV accepts delimiter (one character, default comma, or tab) and encoding (charset,
            default UTF-8, omit for JSON text). XLSX accepts sheet by name. Supply strptime
            patterns for date_format and timestamp_format. URL-encode query values.
            """,
        "History" => """
            GET /v1/conversions?limit=10 lists own and granted jobs newest first.

            Pass next_cursor as cursor on the next request until it is null.
            """,
        "Status" => $"""
            GET {SampleUrl} returns job progress.

            Poll QUEUED or RUNNING until SUCCEEDED (fetch links.result) or FAILED
            (inspect error.code, message, hint, line and column).
            """,
        "Result" => $"""
            GET {SampleUrl}/result streams Parquet.

            Save the binary attachment after SUCCEEDED. Results expire after seven days.
            """,
        _ => throw new InvalidOperationException()
    };

    private static void AddProblems(OpenApiResponses responses, string operation)
    {
        string[] codes = operation switch
        {
            "Submit" => ["invalid_option", "unsupported_media_type", "unsupported_excel_format", "body_too_large",
                "storage_unavailable", "disconnected", "idempotency_key_reused", "too_many_unfinished_jobs",
                "service_busy", "uploads_busy"],
            "History" => ["invalid_page"],
            "Result" => ["not_found", "result_expired", "result_unavailable", "storage_unavailable"],
            _ => ["not_found"]
        };
        string[] common = ["rate_limited", "unauthenticated", "database_unavailable", "internal_error", "method_not_allowed"];
        foreach (var group in codes.Concat(common).GroupBy(code => Problems.Catalogue[code].Status))
        {
            var media = new OpenApiMediaType { Examples = new Dictionary<string, IOpenApiExample>() };
            foreach (string code in group)
                media.Examples[code] = new OpenApiExample { Value = JsonSerializer.SerializeToNode(Problems.Document(code, "batch-42")) };
            responses[group.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new OpenApiResponse
            {
                Description = Problems.Catalogue[group.First()].Title,
                Content = new Dictionary<string, OpenApiMediaType> { ["application/problem+json"] = media }
            };
        }
    }

    private static void Describe(OpenApiDocument doc)
    {
        doc.Info.Title = "Parquet conversion service";
        doc.Info.Description = "Send X-API-Key on all /v1 requests. Optional X-Correlation-ID (1-128 printable " +
            "ASCII characters) identifies a request in logs and problems. Invalid or missing " +
            "IDs are replaced. On 429 or 503 wait Retry-After seconds.";
        doc.Tags?.Clear();
        doc.Info.Version = "0.1.0";
        doc.Components ??= new();
        doc.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
        {
            ["APIKeyHeader"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Header, Name = "X-API-Key" }
        };
        doc.Components.Schemas = new Dictionary<string, IOpenApiSchema>
        {
            ["HTTPValidationError"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Title = "HTTPValidationError",
                Properties = new Dictionary<string, IOpenApiSchema>
                {
                    ["detail"] = new OpenApiSchema { Type = JsonSchemaType.Array, Title = "Detail", Items = new OpenApiSchemaReference("ValidationError", doc) }
                }
            },
            ["ValidationError"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Title = "ValidationError",
                Required = new HashSet<string> { "loc", "msg", "type" },
                Properties = new Dictionary<string, IOpenApiSchema>
                {
                    ["loc"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Array,
                        Title = "Location",
                        Items = new OpenApiSchema { AnyOf = [Text(), new OpenApiSchema { Type = JsonSchemaType.Integer }] }
                    },
                    ["msg"] = new OpenApiSchema { Type = JsonSchemaType.String, Title = "Message" },
                    ["type"] = new OpenApiSchema { Type = JsonSchemaType.String, Title = "Error Type" },
                    ["input"] = new OpenApiSchema { Title = "Input" },
                    ["ctx"] = new OpenApiSchema { Type = JsonSchemaType.Object, Title = "Context" }
                }
            }
        };
        foreach (var (path, item) in doc.Paths)
            foreach (var (method, operation) in item.Operations!)
            {
                bool post = method == HttpMethod.Post;
                bool result = path.EndsWith("/result", StringComparison.Ordinal);
                bool health = path == "/healthz";
                operation.Tags?.Clear();
                operation.Summary = operation.OperationId!;
                operation.Description = Description(operation.Summary);
                operation.OperationId = (operation.Summary + path.Replace('/', '_').Replace('{', '_').Replace('}', '_')
                    + "_" + method.Method).ToLowerInvariant();
                string title = System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(operation.OperationId.Replace('_', ' '));
                var success = new OpenApiResponse
                {
                    Description = "Successful Response",
                    Content = new Dictionary<string, OpenApiMediaType>
                    {
                        [result ? Endpoints.Parquet : "application/json"] = new()
                        {
                            Example = Example(operation.Summary),
                            Schema = result ? null : new OpenApiSchema
                            {
                                Type = health ? JsonSchemaType.String : JsonSchemaType.Object,
                                Title = "Response " + title
                            }
                        }
                    }
                };
                operation.Responses = new() { [post ? "202" : "200"] = success };
                if (health) continue;
                operation.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("APIKeyHeader", doc)] = [] }];
                AddProblems(operation.Responses, operation.Summary);
                if (post)
                {
                    operation.Parameters = [.. Options.Keys.Append("filename").Select(name => Parameter(name, Text())),
                        Parameter("Idempotency-Key", new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = 255 }, ParameterLocation.Header, "batch-42"),
                        Parameter("Expect", Text(), ParameterLocation.Header, "100-continue")];
                    operation.RequestBody = Upload();
                }
                else if (path == Endpoints.Base)
                    operation.Parameters = [Parameter("limit", new OpenApiSchema
                    {
                        Type = JsonSchemaType.Integer, Minimum = "1", Maximum = "100", Default = 20
                    }, example: 10), Parameter("cursor", Text("uuid"), example: SampleId)];
                else
                {
                    operation.Parameters = [Parameter("job_id", new OpenApiSchema
                    {
                        Type = JsonSchemaType.String, Format = "uuid", Title = "Job Id"
                    }, ParameterLocation.Path)];
                    operation.Responses["422"] = new OpenApiResponse
                    {
                        Description = "Validation Error",
                        Content = new Dictionary<string, OpenApiMediaType>
                        {
                            ["application/json"] = new() { Schema = new OpenApiSchemaReference("HTTPValidationError", doc) }
                        }
                    };
                }
            }
    }

    private static OpenApiRequestBody Upload() => new()
    {
        Required = true,
        Content = new Dictionary<string, OpenApiMediaType>
        {
            ["text/csv"] = new() { Schema = Text("binary"), Example = "id,amount\n1,3.50\n" },
            [Endpoints.Xlsx] = new() { Schema = Text("binary"), Example = "PK… (binary Excel workbook)" },
            ["application/json"] = new()
            {
                Example = JsonSerializer.SerializeToNode(new { filename = "sample.csv", encoding = "text", data = "id\n1\n" }),
                Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    Required = new HashSet<string> { "encoding", "data" },
                    AdditionalPropertiesAllowed = false,
                    Properties = new Dictionary<string, IOpenApiSchema>
                    {
                        ["filename"] = Text(),
                        ["encoding"] = new OpenApiSchema { Type = JsonSchemaType.String, Enum = ["text", "base64"] },
                        ["data"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "CSV text or base64 CSV bytes" }
                    }
                }
            }
        }
    };
}
