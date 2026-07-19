using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: SatsaviDB.LinqAudit <repository-root> <output-markdown>");
    return 2;
}

string repositoryRoot = Path.GetFullPath(args[0]);
string outputPath = Path.GetFullPath(args[1]);
string[] paths = EnumerateSources(repositoryRoot).ToArray();
var trees = new SyntaxTree[paths.Length];
for (int i = 0; i < paths.Length; i++)
    trees[i] = CSharpSyntaxTree.ParseText(File.ReadAllText(paths[i]), path: paths[i]);

var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
    .Split(Path.PathSeparator)
    .Select(static path => MetadataReference.CreateFromFile(path));
SyntaxTree implicitUsings = CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.Linq;");
var compilation = CSharpCompilation.Create(
    "SatsaviDB.LinqAudit.Target",
    trees.Append(implicitUsings),
    references,
    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

var sites = new List<LinqSite>();
for (int treeIndex = 0; treeIndex < trees.Length; treeIndex++)
{
    SyntaxTree tree = trees[treeIndex];
    SyntaxNode root = tree.GetRoot();
    SemanticModel model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
    string relativePath = Path.GetRelativePath(repositoryRoot, paths[treeIndex]).Replace('\\', '/');

    foreach (InvocationExpressionSyntax invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
    {
        IMethodSymbol? method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
        IMethodSymbol? original = method?.ReducedFrom ?? method;
        if (original?.ContainingType.ToDisplayString() != "System.Linq.Enumerable")
            continue;

        string operatorName = original.Name;
        ExpressionSyntax? source = invocation.Expression is MemberAccessExpressionSyntax member
            ? member.Expression
            : invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression;
        ITypeSymbol? sourceType = source == null ? null : model.GetTypeInfo(source).Type;
        CaptureFacts capture = AnalyzeCapture(invocation, model);
        FileLinePositionSpan location = tree.GetLineSpan(invocation.Span);
        string owner = GetOwnerName(invocation);
        string heat = ClassifyHeat(relativePath, owner);
        string allocation = AllocationRisk(operatorName);
        string multipleEnumeration = MultipleEnumerationRisk(invocation, source, operatorName);
        string complexity = Complexity(operatorName);
        string action = Recommend(relativePath, owner, heat, operatorName, sourceType, capture);

        sites.Add(new LinqSite(
            relativePath,
            location.StartLinePosition.Line + 1,
            owner,
            operatorName,
            Normalize(invocation.ToString()),
            sourceType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "unresolved",
            heat,
            allocation,
            capture.Description,
            multipleEnumeration,
            complexity,
            action,
            ExpectedBenefit(action, allocation, heat),
            BehavioralRisk(operatorName),
            BenchmarkRequired(action, heat)));
    }

    foreach (QueryExpressionSyntax query in root.DescendantNodes().OfType<QueryExpressionSyntax>())
    {
        FileLinePositionSpan location = tree.GetLineSpan(query.Span);
        string owner = GetOwnerName(query);
        string heat = ClassifyHeat(relativePath, owner);
        ITypeSymbol? sourceType = model.GetTypeInfo(query.FromClause.Expression).Type;
        sites.Add(new LinqSite(
            relativePath,
            location.StartLinePosition.Line + 1,
            owner,
            "query expression",
            Normalize(query.ToString()),
            sourceType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "unresolved",
            heat,
            "Deferred iterator pipeline; result operators determine final materialization",
            AnalyzeCapture(query, model).Description,
            "Deferred sequence may be enumerated repeatedly by its consumer",
            "Depends on translated clauses; typically O(n), sorting/grouping may be O(n log n)",
            heat.StartsWith("Hot", StringComparison.Ordinal) ? "9. Requires benchmarking before modification" : "1. Keep as LINQ",
            "Potential delegate and iterator reduction only if frequently enumerated",
            "Must preserve deferred execution, ordering, and clause semantics",
            heat.StartsWith("Hot", StringComparison.Ordinal) ? "Yes" : "No"));
    }
}

sites.Sort(static (left, right) =>
{
    int path = string.Compare(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);
    return path != 0 ? path : left.Line.CompareTo(right.Line);
});

Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
File.WriteAllText(outputPath, BuildReport(sites), new UTF8Encoding(false));
Console.WriteLine($"Wrote {sites.Count} semantically confirmed LINQ calls/query expressions to {outputPath}");
return 0;

static IEnumerable<string> EnumerateSources(string root)
{
    foreach (string sourceRoot in new[] { "src", "tests", "benchmarks", "tools" })
    {
        string absoluteRoot = Path.Combine(root, sourceRoot);
        if (!Directory.Exists(absoluteRoot)) continue;
        foreach (string path in Directory.EnumerateFiles(absoluteRoot, "*.cs", SearchOption.AllDirectories))
        {
            string normalized = path.Replace('\\', '/');
            if (normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/SatsaviDB.LinqAudit/", StringComparison.OrdinalIgnoreCase))
                continue;
            yield return path;
        }
    }
}

static CaptureFacts AnalyzeCapture(SyntaxNode expression, SemanticModel model)
{
    bool captures = false;
    bool instance = false;
    foreach (AnonymousFunctionExpressionSyntax lambda in expression.DescendantNodesAndSelf().OfType<AnonymousFunctionExpressionSyntax>())
    {
        if (lambda.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
        foreach (IdentifierNameSyntax identifier in lambda.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            ISymbol? symbol = model.GetSymbolInfo(identifier).Symbol;
            if (symbol is IFieldSymbol { IsStatic: false } or IPropertySymbol { IsStatic: false } or IMethodSymbol { IsStatic: false })
                instance = true;
            if (symbol is not (ILocalSymbol or IParameterSymbol)) continue;
            SyntaxReference? declaration = symbol.DeclaringSyntaxReferences.FirstOrDefault();
            if (declaration != null && !lambda.Span.Contains(declaration.Span)) captures = true;
        }
    }
    string description = instance
        ? "Non-static lambda accesses instance state; closure/target delegate risk"
        : captures
            ? "Captures a local or parameter; closure allocation risk"
            : expression.DescendantNodesAndSelf().OfType<AnonymousFunctionExpressionSyntax>().Any()
                ? "No capture detected; lambda may still allocate/cache a delegate depending on lowering"
                : "No lambda";
    return new CaptureFacts(description);
}

static string GetOwnerName(SyntaxNode node)
{
    SyntaxNode? owner = node.Ancestors().FirstOrDefault(static ancestor => ancestor is
        MethodDeclarationSyntax or ConstructorDeclarationSyntax or PropertyDeclarationSyntax or
        AccessorDeclarationSyntax or LocalFunctionStatementSyntax or FieldDeclarationSyntax);
    return owner switch
    {
        MethodDeclarationSyntax method => $"{GetTypeName(method)}.{method.Identifier.ValueText}()",
        ConstructorDeclarationSyntax constructor => $"{GetTypeName(constructor)}.ctor",
        PropertyDeclarationSyntax property => $"{GetTypeName(property)}.{property.Identifier.ValueText}",
        AccessorDeclarationSyntax accessor => $"{GetTypeName(accessor)}.{accessor.Keyword.ValueText}",
        LocalFunctionStatementSyntax local => $"local {local.Identifier.ValueText}()",
        FieldDeclarationSyntax => $"{GetTypeName(owner)} field initializer",
        _ => "top-level or unknown"
    };
}

static string GetTypeName(SyntaxNode node) =>
    node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "<top-level>";

static string ClassifyHeat(string path, string owner)
{
    if (path.StartsWith("tests/", StringComparison.OrdinalIgnoreCase)) return "Non-production test code";
    if (path.StartsWith("benchmarks/", StringComparison.OrdinalIgnoreCase)) return "Benchmark harness";
    if (path.StartsWith("tools/", StringComparison.OrdinalIgnoreCase)) return "Offline tooling";
    if (path.StartsWith("src/SatsaviDB.Console/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("src/SatsaviDB.Desktop/", StringComparison.OrdinalIgnoreCase)) return "UI/interactive control path";
    if (owner.Contains("field initializer", StringComparison.Ordinal)) return "One-time type initialization";
    if (path.Contains("/Execution/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/Storage/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/Functions/", StringComparison.OrdinalIgnoreCase)) return "Hot candidate: may execute per row, key, page, or function call";
    if (path.Contains("/Compiler/", StringComparison.OrdinalIgnoreCase)) return "Per-query planning/compilation path";
    return "Control or metadata path; frequency is workload-dependent";
}

static string AllocationRisk(string op) => op switch
{
    "ToArray" or "ToList" or "ToDictionary" or "ToLookup" or "ToHashSet" => "Materializes a destination collection; exact allocation depends on source count visibility",
    "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" => "Allocates ordering iterators and buffers the full input when enumerated",
    "GroupBy" or "GroupJoin" or "Join" or "Distinct" or "Union" or "Intersect" or "Except" => "Allocates iterator plus hash/group state when enumerated",
    "SelectMany" => "Allocates iterator/delegate state and may create inner enumerators",
    "Where" or "Select" or "Take" or "Skip" or "Cast" or "OfType" or "Concat" or "Reverse" => "Deferred iterator/delegate state; may specialize for arrays/lists",
    _ => "Terminal enumeration; delegate calls possible, normally no result collection"
};

static string MultipleEnumerationRisk(InvocationExpressionSyntax invocation, ExpressionSyntax? source, string op)
{
    if (source == null) return "Source unavailable; inspect consumer";
    bool deferred = op is "Where" or "Select" or "SelectMany" or "OrderBy" or "OrderByDescending" or
        "ThenBy" or "ThenByDescending" or "GroupBy" or "Distinct" or "Concat" or "Take" or "Skip" or "Reverse";
    if (deferred && invocation.Parent is not (InvocationExpressionSyntax or MemberAccessExpressionSyntax))
        return "Deferred sequence escapes this expression; consumer may enumerate it repeatedly";
    return "No repeated enumeration visible inside this expression; owner-level reuse still requires review";
}

static string Complexity(string op) => op switch
{
    "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" => "O(n log n) time and O(n) buffering",
    "GroupBy" or "Distinct" or "ToDictionary" or "ToHashSet" or "Join" or "GroupJoin" or "Union" or "Intersect" or "Except" => "Expected O(n) time and O(n) auxiliary storage; comparer-dependent",
    "Any" or "All" or "First" or "FirstOrDefault" or "Contains" => "O(n) worst case with early exit",
    "Count" or "LongCount" or "Sum" or "Average" or "Aggregate" or "ToArray" or "ToList" => "O(n) enumeration",
    _ => "O(n) when fully enumerated; may terminate early downstream"
};

static string Recommend(string path, string owner, string heat, string op, ITypeSymbol? sourceType, CaptureFacts capture)
{
    if (!path.StartsWith("src/SatsaviDB/", StringComparison.OrdinalIgnoreCase)) return "1. Keep as LINQ";
    if (heat is "One-time type initialization" or "UI/interactive control path") return "1. Keep as LINQ";
    bool indexed = sourceType is IArrayTypeSymbol || sourceType?.Name is "List" or "ImmutableArray";
    if (heat.StartsWith("Hot candidate", StringComparison.Ordinal))
    {
        if (op is "OrderBy" or "OrderByDescending" or "GroupBy" or "Join" or "Distinct") return "9. Requires benchmarking before modification";
        if (op is "ToArray" or "ToList") return "5. Replace with a pre-sized collection";
        if (indexed && op is "Any" or "All" or "First" or "FirstOrDefault" or "Count" or "Sum" or "Average") return "4. Replace with an explicit loop";
        if (capture.Description.StartsWith("Captures", StringComparison.Ordinal) || capture.Description.StartsWith("Non-static", StringComparison.Ordinal)) return "3. Replace capturing lambda";
        return "9. Requires benchmarking before modification";
    }
    if (heat.StartsWith("Per-query", StringComparison.Ordinal) && op is "ToArray" or "ToList")
        return "5. Replace with a pre-sized collection";
    if (owner.Contains("List", StringComparison.Ordinal) || owner.Contains("Get", StringComparison.Ordinal)) return "1. Keep as LINQ";
    return "1. Keep as LINQ";
}

static string ExpectedBenefit(string action, string allocation, string heat)
{
    if (action.StartsWith("1.", StringComparison.Ordinal)) return "None expected beyond readability; retain maintainable code";
    if (action.StartsWith("3.", StringComparison.Ordinal)) return "Potential closure/delegate allocation removal in a repeated path";
    if (action.StartsWith("4.", StringComparison.Ordinal)) return "Potential iterator/delegate removal and earlier predictable exit";
    if (action.StartsWith("5.", StringComparison.Ordinal)) return "Potential iterator removal and fewer destination resizes/allocations";
    return heat.StartsWith("Hot", StringComparison.Ordinal)
        ? "Unknown until benchmarked; could reduce iterator/hash/sort overhead"
        : $"Likely small; {allocation.ToLowerInvariant()}";
}

static string BehavioralRisk(string op) => op switch
{
    "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" => "Must preserve stable ordering, comparer behavior, null handling, and deferred exceptions",
    "Distinct" or "Union" or "Intersect" or "Except" => "Must preserve first-occurrence order, duplicate elimination, comparer and null behavior",
    "GroupBy" => "Must preserve group and element order, key comparer, deferred execution, and null keys",
    "First" or "Single" or "Last" => "Must preserve empty/multiple-element exception behavior and predicate order",
    "FirstOrDefault" or "SingleOrDefault" or "LastOrDefault" => "Must preserve default/null result and multiple-element exception behavior",
    "ToDictionary" => "Must preserve duplicate-key exceptions, comparer, insertion order assumptions, and null behavior",
    "Average" or "Sum" or "Min" or "Max" => "Must preserve checked overflow, nullable semantics, empty-sequence behavior, and numeric result type",
    _ => "Must preserve ordering, duplicates, null behavior, early exit, deferred execution, and exception timing"
};

static string BenchmarkRequired(string action, string heat) =>
    action.StartsWith("9.", StringComparison.Ordinal) ||
    (heat.StartsWith("Hot", StringComparison.Ordinal) && !action.StartsWith("1.", StringComparison.Ordinal))
        ? "Yes"
        : "No";

static string BuildReport(List<LinqSite> sites)
{
    int production = sites.Count(static site => site.Path.StartsWith("src/SatsaviDB/", StringComparison.OrdinalIgnoreCase));
    int apps = sites.Count(static site => site.Path.StartsWith("src/SatsaviDB.Console/", StringComparison.OrdinalIgnoreCase) || site.Path.StartsWith("src/SatsaviDB.Desktop/", StringComparison.OrdinalIgnoreCase));
    int tests = sites.Count(static site => site.Path.StartsWith("tests/", StringComparison.OrdinalIgnoreCase));
    int benchmarks = sites.Count(static site => site.Path.StartsWith("benchmarks/", StringComparison.OrdinalIgnoreCase));
    int tools = sites.Count - production - apps - tests - benchmarks;
    var sb = new StringBuilder(Math.Max(16_384, sites.Count * 1_000));
    sb.AppendLine("# LINQ usage inventory");
    sb.AppendLine();
    sb.AppendLine("Generated by a Roslyn semantic scan. Only calls bound to `System.Linq.Enumerable` and C# query expressions are included; similarly named database and builder methods are excluded.");
    sb.AppendLine();
    sb.AppendLine($"- Total confirmed occurrences: **{sites.Count}**");
    sb.AppendLine($"- Database engine production: **{production}**");
    sb.AppendLine($"- Console/Desktop applications: **{apps}**");
    sb.AppendLine($"- Tests/contracts: **{tests}**");
    sb.AppendLine($"- Benchmarks: **{benchmarks}**");
    sb.AppendLine($"- Tools: **{tools}**");
    sb.AppendLine();
    sb.AppendLine("## Occurrences");
    sb.AppendLine();
    foreach (LinqSite site in sites)
    {
        sb.AppendLine($"### `{site.Path}:{site.Line}` — `{site.Owner}`");
        sb.AppendLine();
        sb.AppendLine($"- **Original:** `{EscapeMarkdown(site.Expression)}`");
        sb.AppendLine($"- **Operator:** `{site.Operator}`");
        sb.AppendLine($"- **Source type:** `{site.SourceType}`");
        sb.AppendLine($"- **Hot-path likelihood/frequency:** {site.Heat}");
        sb.AppendLine($"- **Allocation risk:** {site.AllocationRisk}");
        sb.AppendLine($"- **Capturing-lambda risk:** {site.CaptureRisk}");
        sb.AppendLine($"- **Multiple-enumeration risk:** {site.MultipleEnumerationRisk}");
        sb.AppendLine($"- **Algorithmic complexity:** {site.Complexity}");
        sb.AppendLine($"- **Recommended action:** {site.Action}");
        sb.AppendLine($"- **Expected benefit:** {site.ExpectedBenefit}");
        sb.AppendLine($"- **Behavioral/ownership risks:** {site.BehavioralRisk}");
        sb.AppendLine($"- **Benchmark required:** {site.BenchmarkRequired}");
        sb.AppendLine();
    }
    return sb.ToString();
}

static string Normalize(string value) => string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
static string EscapeMarkdown(string value) => value.Replace("`", "\\`");

internal readonly record struct CaptureFacts(string Description);
internal sealed record LinqSite(
    string Path, int Line, string Owner, string Operator, string Expression, string SourceType,
    string Heat, string AllocationRisk, string CaptureRisk, string MultipleEnumerationRisk,
    string Complexity, string Action, string ExpectedBenefit, string BehavioralRisk,
    string BenchmarkRequired);
