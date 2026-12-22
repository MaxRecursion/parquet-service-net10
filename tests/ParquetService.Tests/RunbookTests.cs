using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ParquetService.Tests;

public sealed class RunbookTests
{
    private static string Read(string name)
    {
        using var reader = new StreamReader(typeof(RunbookTests).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    private static readonly string[] Rows = Read("runbook.md").Split('\n');

    private static void RequireRow(string prefix)
    {
        var row = Assert.Single(Rows, line => line.StartsWith(prefix, StringComparison.Ordinal));
        Assert.NotEmpty(row[prefix.Length..].Trim(' ', '|', '\r'));
    }

    [Fact]
    public void CoversAlerts()
    {
        var alerts = JsonElement.Parse(Read("alerts.yaml"));
        var rules = alerts.GetProperty("groups").EnumerateArray()
            .SelectMany(group => group.GetProperty("rules").EnumerateArray()).ToArray();
        Assert.NotEmpty(rules);
        foreach (var rule in rules) RequireRow($"| {rule.GetProperty("title").GetString()} |");
    }

    [Fact]
    public void CoversErrors()
    {
        foreach (var (code, problem) in Problems.Catalogue) RequireRow($"| `{code}` | {problem.Status} |");

        // Bind both explicit ConversionError calls and new(...) in helpers and worker outcomes.
        var sources = typeof(RunbookTests).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("src/", StringComparison.Ordinal))
            .Select(name => CSharpSyntaxTree.ParseText(Read(name), path: name, cancellationToken: TestContext.Current.CancellationToken));
        var compilation = CSharpCompilation.Create("Runbook", sources,
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var error = compilation.GetTypeByMetadataName(typeof(ConversionError).FullName!);
        Assert.NotNull(error);
        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var call in tree.GetRoot(TestContext.Current.CancellationToken).DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
            {
                if (!SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(call, TestContext.Current.CancellationToken).Type, error)) continue;
                var args = call.ArgumentList!.Arguments;
                var code = (args.FirstOrDefault(a => a.NameColon?.Name.Identifier.Text == "code") ?? args[0]).Expression;
                // The worker forwards the child report verbatim. Its producers are checked here.
                if (tree.FilePath.EndsWith("/Worker.cs", StringComparison.Ordinal) &&
                    code.ToString() == """error.GetProperty("code").GetString()!""") continue;
                Collect(code, codes);
            }
        }
        Assert.Contains("csv_malformed", codes);
        Assert.Contains("attempts_exhausted", codes);
        Assert.Contains("conversion_timeout", codes);
        foreach (string code in codes) RequireRow($"| `{code}` |");
    }

    private static void Collect(ExpressionSyntax code, HashSet<string> codes)
    {
        if (code is ConditionalExpressionSyntax choice)
        {
            Collect(choice.WhenTrue, codes);
            Collect(choice.WhenFalse, codes);
            return;
        }
        Assert.True(code.IsKind(SyntaxKind.StringLiteralExpression), $"{code.GetLocation()}: {code}");
        codes.Add(((LiteralExpressionSyntax)code).Token.ValueText);
    }
}
