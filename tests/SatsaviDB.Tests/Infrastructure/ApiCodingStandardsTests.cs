using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace SatsaviDB.Tests;

public sealed partial class ApiCodingStandardsTests
{
    private static readonly Assembly RuntimeAssembly = typeof(SatsaviConnection).Assembly;

    [Fact]
    public void ApiAndVfsSources_DoNotUseSyncOverAsyncOrFakeAsync()
    {
        string sourceRoot = Path.Combine(GetRepositoryRoot(), "src", "SatsaviDB");
        string[] guardedRoots =
        [
            Path.Combine(sourceRoot, "Api"),
            Path.Combine(sourceRoot, "Storage", "VirtualFileSystem"),
        ];

        var violations = new List<string>();
        foreach (string guardedRoot in guardedRoots)
        {
            foreach (string path in Directory.EnumerateFiles(
                         guardedRoot, "*.cs", SearchOption.AllDirectories))
            {
                string source = File.ReadAllText(path);
                foreach ((string name, Regex pattern) in ForbiddenPatterns)
                {
                    if (pattern.IsMatch(source))
                        violations.Add($"{Path.GetRelativePath(sourceRoot, path)}: {name}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "The public API and VFS contract must remain synchronous until the storage " +
            "stack supports genuine asynchronous I/O. Forbidden patterns:\n" +
            string.Join('\n', violations));
    }

    [Fact]
    public void ExportedApi_DoesNotExposeFakeAsyncContracts()
    {
        const BindingFlags DeclaredPublic = BindingFlags.Public | BindingFlags.Instance |
                                            BindingFlags.Static | BindingFlags.DeclaredOnly;
        var violations = new List<string>();

        foreach (Type type in RuntimeAssembly.GetExportedTypes())
        {
            foreach (MethodInfo method in type.GetMethods(DeclaredPublic))
            {
                if (IsAsyncContract(method.ReturnType) ||
                    method.GetParameters().Any(static parameter => IsAsyncContract(parameter.ParameterType)))
                {
                    violations.Add($"{type.FullName}.{method.Name}");
                }
            }

            foreach (PropertyInfo property in type.GetProperties(DeclaredPublic))
            {
                if (IsAsyncContract(property.PropertyType))
                    violations.Add($"{type.FullName}.{property.Name}");
            }
        }

        Assert.True(violations.Count == 0,
            "Async contracts require genuine asynchronous storage and cancellation semantics:\n" +
            string.Join('\n', violations));
    }

    [Fact]
    public void EngineProject_DoesNotOverrideCentralCorrectnessPolicy()
    {
        string projectPath = Path.Combine(
            GetRepositoryRoot(), "src", "SatsaviDB", "SatsaviDB.csproj");
        string project = File.ReadAllText(projectPath);

        Assert.DoesNotContain("<Nullable>", project, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<LangVersion>", project, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<TreatWarningsAsErrors>", project, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<AnalysisLevel>", project, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<NoWarn>", project, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly (string Name, Regex Pattern)[] ForbiddenPatterns =
    [
        ("Task.Run", TaskRunPattern()),
        ("blocking Task.Result", TaskResultPattern()),
        ("blocking Task.Wait", TaskWaitPattern()),
        ("GetAwaiter().GetResult", GetAwaiterResultPattern()),
        ("async void", AsyncVoidPattern()),
    ];

    private static bool IsAsyncContract(Type type)
    {
        if (type.IsByRef)
            type = type.GetElementType()!;

        if (type == typeof(Task) || type == typeof(ValueTask))
            return true;

        if (!type.IsGenericType)
            return false;

        Type definition = type.GetGenericTypeDefinition();
        return definition == typeof(Task<>) ||
               definition == typeof(ValueTask<>) ||
               definition == typeof(IAsyncEnumerable<>);
    }

    private static string GetRepositoryRoot() => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [GeneratedRegex(@"\bTask\s*\.\s*Run\s*\(")]
    private static partial Regex TaskRunPattern();

    [GeneratedRegex(@"\.\s*Result\b")]
    private static partial Regex TaskResultPattern();

    [GeneratedRegex(@"\.\s*Wait\s*\(")]
    private static partial Regex TaskWaitPattern();

    [GeneratedRegex(@"\.\s*GetAwaiter\s*\(\s*\)\s*\.\s*GetResult\s*\(")]
    private static partial Regex GetAwaiterResultPattern();

    [GeneratedRegex(@"\basync\s+void\b")]
    private static partial Regex AsyncVoidPattern();
}
