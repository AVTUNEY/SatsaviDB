using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: SatsaviDB.ListAudit <repository-root> <output-markdown>");
    return 2;
}

string repositoryRoot = Path.GetFullPath(args[0]);
string outputPath = Path.GetFullPath(args[1]);
var sites = new List<CollectionSite>();
var references = new List<ContractReference>();

foreach (string path in EnumerateSources(repositoryRoot))
{
    string relativePath = Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/');
    SyntaxTree tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path);
    SyntaxNode root = tree.GetRoot();

    foreach (GenericNameSyntax generic in root.DescendantNodes().OfType<GenericNameSyntax>())
    {
        if (generic.Identifier.ValueText != "List")
            continue;

        FileLinePositionSpan location = tree.GetLineSpan(generic.Span);
        references.Add(new ContractReference(
            relativePath,
            location.StartLinePosition.Line + 1,
            GetContainer(generic),
            GetReferenceKind(generic),
            Normalize(generic.ToString())));
    }

    foreach (ObjectCreationExpressionSyntax creation in root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
    {
        if (!IsListType(creation.Type))
            continue;

        sites.Add(BuildSite(relativePath, tree, creation, creation.Type.ToString(),
            creation.ArgumentList?.Arguments.Count ?? 0,
            creation.Initializer?.Expressions.Count ?? 0));
    }

    foreach (ImplicitObjectCreationExpressionSyntax creation in root.DescendantNodes().OfType<ImplicitObjectCreationExpressionSyntax>())
    {
        TypeSyntax? declaredType = FindDeclaredType(creation);
        if (declaredType == null || !IsListType(declaredType))
            continue;

        sites.Add(BuildSite(relativePath, tree, creation, declaredType.ToString(),
            creation.ArgumentList?.Arguments.Count ?? 0,
            creation.Initializer?.Expressions.Count ?? 0));
    }

    foreach (CollectionExpressionSyntax expression in root.DescendantNodes().OfType<CollectionExpressionSyntax>())
    {
        TypeSyntax? declaredType = FindDeclaredType(expression);
        if (declaredType == null || !IsListType(declaredType))
            continue;

        sites.Add(BuildSite(relativePath, tree, expression, declaredType.ToString(),
            argumentCount: 0, initializerCount: expression.Elements.Count));
    }

    foreach (InvocationExpressionSyntax invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax member ||
            member.Name.Identifier.ValueText is not ("ToList" or "GetRange" or "FindAll" or "ConvertAll"))
        {
            continue;
        }

        sites.Add(BuildSite(relativePath, tree, invocation,
            $"List<T> from {member.Name.Identifier.ValueText}()",
            argumentCount: 1, initializerCount: 0));
    }
}

sites.Sort(CollectionSiteComparer.Instance);
references.Sort(ContractReferenceComparer.Instance);

Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
File.WriteAllText(outputPath, BuildReport(sites, references), new UTF8Encoding(false));
Console.WriteLine($"Wrote {sites.Count} collection sites and {references.Count} List<T> references to {outputPath}");
return 0;

static IEnumerable<string> EnumerateSources(string root)
{
    string[] sourceRoots = ["src", "tests", "benchmarks", "tools"];
    foreach (string sourceRoot in sourceRoots)
    {
        string absoluteRoot = Path.Combine(root, sourceRoot);
        if (!Directory.Exists(absoluteRoot))
            continue;

        foreach (string path in Directory.EnumerateFiles(absoluteRoot, "*.cs", SearchOption.AllDirectories))
        {
            string normalized = path.Replace('\\', '/');
            if (normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/SatsaviDB.ListAudit/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            yield return path;
        }
    }
}

static CollectionSite BuildSite(
    string path,
    SyntaxTree tree,
    SyntaxNode node,
    string elementShape,
    int argumentCount,
    int initializerCount)
{
    FileLinePositionSpan location = tree.GetLineSpan(node.Span);
    string owner = GetOwnerName(node);
    SyntaxNode container = GetExecutableContainer(node);
    string? identifier = GetAssignedIdentifier(node);
    UsageFacts usage = AnalyzeUsage(container, identifier, node);
    string heat = ClassifyHeat(path, owner);
    string lifetime = ClassifyLifetime(node, usage);
    string size = ClassifySize(node, argumentCount, initializerCount);
    string recommendation = Recommend(path, node, usage, argumentCount, initializerCount);

    return new CollectionSite(
        path,
        location.StartLinePosition.Line + 1,
        owner,
        elementShape,
        size,
        usage.Pattern,
        heat,
        usage.ResizeRisk,
        lifetime,
        usage.ThreadSafety,
        recommendation,
        ExplainRecommendation(recommendation, usage, size),
        RiskFor(recommendation, usage),
        BenefitFor(recommendation, heat),
        BenchmarkFor(recommendation, heat),
        Normalize(node.ToString()));
}

static UsageFacts AnalyzeUsage(SyntaxNode container, string? identifier, SyntaxNode creation)
{
    bool retained = creation.Ancestors().Any(static ancestor =>
        ancestor is FieldDeclarationSyntax or PropertyDeclarationSyntax);
    bool returned = creation.Ancestors().Any(static ancestor => ancestor is ReturnStatementSyntax);
    bool indexed = false;
    bool add = false;
    bool insert = false;
    bool remove = false;
    bool clear = false;
    bool sort = false;

    if (identifier != null)
    {
        foreach (IdentifierNameSyntax use in container.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (use.Identifier.ValueText != identifier)
                continue;

            returned |= use.Ancestors().Any(static ancestor => ancestor is ReturnStatementSyntax);
            indexed |= use.Parent is ElementAccessExpressionSyntax;
            if (use.Parent is MemberAccessExpressionSyntax member &&
                member.Parent is InvocationExpressionSyntax)
            {
                string name = member.Name.Identifier.ValueText;
                add |= name is "Add" or "AddRange";
                insert |= name is "Insert" or "InsertRange";
                remove |= name is "Remove" or "RemoveAt" or "RemoveAll" or "RemoveRange";
                clear |= name == "Clear";
                sort |= name == "Sort";
            }
        }
    }

    var operations = new List<string>(6);
    if (add) operations.Add("dynamic append");
    if (insert) operations.Add("insertion");
    if (remove) operations.Add("removal");
    if (clear) operations.Add("clear/reuse");
    if (sort) operations.Add("in-place sort");
    if (indexed) operations.Add("indexed access");
    if (operations.Count == 0) operations.Add("construction/read or passed onward");
    if (returned) operations.Add("returned");
    if (retained) operations.Add("retained by object");

    string resizeRisk = add && !HasCapacityArgument(creation)
        ? "Possible geometric growth; depends on item count"
        : add ? "Capacity supplied or reused; residual growth possible" : "No local growth detected";
    string threadSafety = retained
        ? "List<T> is not thread-safe; enclosing owner must synchronize mutations"
        : "Method-local ownership; no shared synchronization indicated";

    return new UsageFacts(
        string.Join(", ", operations), resizeRisk, threadSafety,
        retained, returned, indexed, add, insert, remove, clear, sort);
}

static string Recommend(
    string path,
    SyntaxNode node,
    UsageFacts usage,
    int argumentCount,
    int initializerCount)
{
    bool nonProduction = !path.StartsWith("src/", StringComparison.OrdinalIgnoreCase);
    if (nonProduction)
        return "Keep List<T>";
    if (usage.Retained || usage.Insert || usage.Remove || usage.Clear || usage.Sort || usage.Returned)
        return argumentCount > 0 ? "Keep List<T>" : "Keep List<T>";
    if (IsEmptyFallback(node) && !usage.Add)
        return "Replace with T[]";
    if (argumentCount > 0)
        return "Keep List<T>";
    if (initializerCount > 0 && !usage.Add && !usage.Indexed)
        return "Keep List<T>";
    return "Keep List<T>";
}

static string ExplainRecommendation(string recommendation, UsageFacts usage, string size)
    => recommendation switch
    {
        "Pre-size List<T>" => "Dynamic append remains appropriate, but a source count appears available and can avoid geometric resizing.",
        "Replace with T[]" => "This is an empty read-only fallback; a shared empty array can remove a needless List object/array allocation.",
        _ when usage.Retained => "The collection is retained mutable state; List<T> matches growth and indexed-access semantics without rental ownership complexity.",
        _ when usage.Returned => "The collection escapes its method; pooling or span storage would create ownership hazards and changing the return shape would ripple through callers.",
        _ => $"List<T> remains the simplest fit for the observed usage. Size assessment: {size}."
    };

static string RiskFor(string recommendation, UsageFacts usage)
    => recommendation switch
    {
        "Replace with T[]" => "Verify consumers only require read/index/enumeration and do not depend on List<T> identity or mutation.",
        "Pre-size List<T>" => "Overestimating capacity may retain more memory; use only a cheap, accurate upper bound.",
        _ when usage.Retained => "Changing representation could alter mutation, identity, or long-lived capacity behavior.",
        _ => "No change recommended; replacement complexity could exceed any allocation benefit."
    };

static string BenefitFor(string recommendation, string heat)
    => recommendation switch
    {
        "Replace with T[]" => "Removes one empty List allocation when the fallback path executes.",
        "Pre-size List<T>" => "May remove backing-array growth copies and reduce Gen0 pressure; magnitude depends on cardinality.",
        _ => heat == "High" ? "No justified benefit without profile evidence." : "Negligible or no expected runtime benefit."
    };

static string BenchmarkFor(string recommendation, string heat)
    => recommendation == "Keep List<T>" ? "No" : heat is "High" or "Medium" ? "Yes" : "Only if changed";

static string ClassifyHeat(string path, string owner)
{
    if (!path.StartsWith("src/", StringComparison.OrdinalIgnoreCase))
        return "Non-production";
    if (path.Contains("/Execution/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/Functions/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/Storage/BTree/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/Storage/Pager/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/Storage/Wal/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/Storage/Indexes/", StringComparison.OrdinalIgnoreCase))
    {
        return "High";
    }

    if (path.Contains("/Compiler/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/Api/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/Infrastructure/", StringComparison.OrdinalIgnoreCase))
    {
        return "Medium";
    }

    return "Low";
}

static string ClassifyLifetime(SyntaxNode node, UsageFacts usage)
{
    if (usage.Retained)
        return "Long-lived object state";
    if (usage.Returned)
        return "Escapes current method";
    if (node.Ancestors().Any(static ancestor => ancestor is MethodDeclarationSyntax or LocalFunctionStatementSyntax))
        return "Temporary method-local";
    return "Construction result passed/assigned";
}

static string ClassifySize(SyntaxNode node, int argumentCount, int initializerCount)
{
    if (initializerCount > 0)
        return $"Known initializer size: {initializerCount}";
    if (argumentCount > 0)
    {
        if (node is InvocationExpressionSyntax invocation &&
            invocation.Expression is MemberAccessExpressionSyntax member)
        {
            return member.Name.Identifier.ValueText switch
            {
                "GetRange" => "Exact requested range; allocates a new List and backing array",
                "ConvertAll" => "Exact source count; allocates a new List and backing array",
                "FindAll" => "Unknown match count; allocates a new List and may resize",
                _ => "Source-enumeration size; ToList allocates to materialize",
            };
        }

        return "Capacity or source collection supplied";
    }
    return "Unknown/dynamic or initially empty";
}

static bool HasCapacityArgument(SyntaxNode node) => node switch
{
    ObjectCreationExpressionSyntax creation => creation.ArgumentList?.Arguments.Count > 0,
    ImplicitObjectCreationExpressionSyntax creation => creation.ArgumentList?.Arguments.Count > 0,
    _ => false,
};

static bool IsEmptyFallback(SyntaxNode node)
    => node.Parent is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.CoalesceExpression);

static string? GetAssignedIdentifier(SyntaxNode node)
{
    VariableDeclaratorSyntax? variable = node.AncestorsAndSelf().OfType<VariableDeclaratorSyntax>().FirstOrDefault();
    if (variable != null)
        return variable.Identifier.ValueText;
    AssignmentExpressionSyntax? assignment = node.AncestorsAndSelf().OfType<AssignmentExpressionSyntax>().FirstOrDefault();
    return assignment?.Left is IdentifierNameSyntax identifier ? identifier.Identifier.ValueText : null;
}

static TypeSyntax? FindDeclaredType(SyntaxNode node)
{
    if (node.Ancestors().OfType<VariableDeclarationSyntax>().FirstOrDefault() is { } variable)
        return variable.Type;
    if (node.Ancestors().OfType<PropertyDeclarationSyntax>().FirstOrDefault() is { } property)
        return property.Type;
    if (node.Ancestors().OfType<FieldDeclarationSyntax>().FirstOrDefault() is { } field)
        return field.Declaration.Type;
    return null;
}

static bool IsListType(TypeSyntax type) => type switch
{
    GenericNameSyntax generic => generic.Identifier.ValueText == "List",
    QualifiedNameSyntax qualified => IsListType(qualified.Right),
    AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText == "List",
    _ => false,
};

static SyntaxNode GetExecutableContainer(SyntaxNode node)
{
    SyntaxNode? executable = node.Ancestors().FirstOrDefault(static ancestor => ancestor is
        MethodDeclarationSyntax or ConstructorDeclarationSyntax or LocalFunctionStatementSyntax or
        AccessorDeclarationSyntax);
    if (executable != null)
        return executable;

    return node.Ancestors().FirstOrDefault(static ancestor => ancestor is TypeDeclarationSyntax) ??
           node.SyntaxTree.GetRoot();
}

static string GetOwnerName(SyntaxNode node)
{
    SyntaxNode? member = node.Ancestors().FirstOrDefault(static ancestor => ancestor is
        MethodDeclarationSyntax or ConstructorDeclarationSyntax or LocalFunctionStatementSyntax or
        PropertyDeclarationSyntax or FieldDeclarationSyntax);
    string memberName = member switch
    {
        MethodDeclarationSyntax method => method.Identifier.ValueText,
        ConstructorDeclarationSyntax constructor => constructor.Identifier.ValueText,
        LocalFunctionStatementSyntax local => local.Identifier.ValueText,
        PropertyDeclarationSyntax property => property.Identifier.ValueText,
        FieldDeclarationSyntax field => string.Join(",", field.Declaration.Variables.Select(static variable => variable.Identifier.ValueText)),
        _ => "<type initializer>",
    };
    TypeDeclarationSyntax? type = node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
    return type == null ? memberName : $"{type.Identifier.ValueText}.{memberName}";
}

static string GetContainer(SyntaxNode node)
{
    SyntaxNode? member = node.Ancestors().FirstOrDefault(static ancestor => ancestor is
        MethodDeclarationSyntax or ConstructorDeclarationSyntax or PropertyDeclarationSyntax or
        FieldDeclarationSyntax or ParameterSyntax);
    return member switch
    {
        ParameterSyntax parameter => $"parameter {parameter.Identifier.ValueText} in {GetOwnerName(parameter)}",
        _ => GetOwnerName(node),
    };
}

static string GetReferenceKind(GenericNameSyntax generic)
{
    if (generic.Ancestors().Any(static ancestor => ancestor is ParameterSyntax)) return "parameter contract";
    if (generic.Ancestors().Any(ancestor => ancestor is MethodDeclarationSyntax method && method.ReturnType.Span.Contains(generic.Span))) return "return contract";
    if (generic.Ancestors().Any(static ancestor => ancestor is PropertyDeclarationSyntax)) return "property/storage contract";
    if (generic.Ancestors().Any(static ancestor => ancestor is FieldDeclarationSyntax)) return "field/storage contract";
    if (generic.Ancestors().Any(static ancestor => ancestor is ObjectCreationExpressionSyntax)) return "explicit construction type";
    return "local/nested type reference";
}

static string Normalize(string value)
{
    string normalized = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    return normalized.Length <= 120 ? normalized : normalized[..117] + "...";
}

static string Escape(string value) => value.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

static string BuildReport(List<CollectionSite> sites, List<ContractReference> references)
{
    var report = new StringBuilder(256 * 1024);
    report.AppendLine("# Repository-wide `List<T>` audit");
    report.AppendLine();
    report.AppendLine("Generated by `tools/SatsaviDB.ListAudit`. This inventory is a classification aid; all proposed production changes require manual source review, behavior tests, and benchmarks when the path is performance-sensitive.");
    report.AppendLine();
    report.AppendLine($"- Logical construction/materialization sites: {sites.Count}");
    report.AppendLine($"- Explicit `List<T>` syntax references: {references.Count}");
    report.AppendLine($"- Production construction sites: {sites.Count(static site => site.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase))}");
    report.AppendLine($"- Non-production construction sites: {sites.Count(static site => !site.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase))}");
    report.AppendLine();
    report.AppendLine("## Collection ownership and allocation sites");
    report.AppendLine();
    report.AppendLine("| File:line | Method/member | Current usage | Heat | Size | Allocation/resizing risk | Lifetime/escape | Thread safety | Classification | Reason | Risks | Expected benefit | Benchmark? |");
    report.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
    foreach (CollectionSite site in sites)
    {
        report.Append("| `").Append(Escape(site.Path)).Append(':').Append(site.Line).Append("` | ")
            .Append(Escape(site.Owner)).Append(" | ").Append(Escape(site.Usage)).Append(" | ")
            .Append(site.Heat).Append(" | ").Append(Escape(site.Size)).Append(" | ")
            .Append(Escape(site.ResizeRisk)).Append(" | ").Append(Escape(site.Lifetime)).Append(" | ")
            .Append(Escape(site.ThreadSafety)).Append(" | **").Append(site.Recommendation).Append("** | ")
            .Append(Escape(site.Reason)).Append(" | ").Append(Escape(site.Risks)).Append(" | ")
            .Append(Escape(site.Benefit)).Append(" | ").Append(site.Benchmark).AppendLine(" |");
    }

    report.AppendLine();
    report.AppendLine("## Contract-only and nested `List<T>` references");
    report.AppendLine();
    report.AppendLine("These entries do not independently allocate. Their default classification is **Keep `List<T>` contract**: changing a parameter, return, field, property, or nested generic reference only helps when the owning collection is changed and would otherwise create API/ownership ripple without an allocation reduction.");
    report.AppendLine();
    report.AppendLine("| File:line | Method/member | Reference kind | Syntax | Classification | Benchmark? |");
    report.AppendLine("| --- | --- | --- | --- | --- | --- |");
    foreach (ContractReference reference in references)
    {
        report.Append("| `").Append(Escape(reference.Path)).Append(':').Append(reference.Line).Append("` | ")
            .Append(Escape(reference.Owner)).Append(" | ").Append(reference.Kind).Append(" | `")
            .Append(Escape(reference.Syntax)).Append("` | Keep `List<T>` contract unless its owning site is changed | No independently measurable allocation |").AppendLine();
    }

    return report.ToString();
}

internal sealed record CollectionSite(
    string Path, int Line, string Owner, string ElementShape, string Size, string Usage,
    string Heat, string ResizeRisk, string Lifetime, string ThreadSafety,
    string Recommendation, string Reason, string Risks, string Benefit, string Benchmark,
    string Syntax);

internal sealed record ContractReference(string Path, int Line, string Owner, string Kind, string Syntax);

internal sealed record UsageFacts(
    string Pattern, string ResizeRisk, string ThreadSafety,
    bool Retained, bool Returned, bool Indexed, bool Add, bool Insert,
    bool Remove, bool Clear, bool Sort);

internal sealed class CollectionSiteComparer : IComparer<CollectionSite>
{
    internal static readonly CollectionSiteComparer Instance = new();

    public int Compare(CollectionSite? left, CollectionSite? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return -1;
        if (right is null) return 1;
        int path = StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
        return path != 0 ? path : left.Line.CompareTo(right.Line);
    }
}

internal sealed class ContractReferenceComparer : IComparer<ContractReference>
{
    internal static readonly ContractReferenceComparer Instance = new();

    public int Compare(ContractReference? left, ContractReference? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return -1;
        if (right is null) return 1;
        int path = StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
        return path != 0 ? path : left.Line.CompareTo(right.Line);
    }
}
