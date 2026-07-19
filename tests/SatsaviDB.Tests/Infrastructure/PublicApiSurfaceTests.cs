using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PublicApiSurfaceTests
{
    private static readonly Assembly RuntimeAssembly = typeof(SatsaviConnection).Assembly;

    [Fact]
    public void ExportedTypesStayWithinSupportedNamespaces()
    {
        var unexpected = RuntimeAssembly.GetExportedTypes()
            .Where(static type => type.Namespace is not ("SatsaviDB" or "SatsaviDB.IO"))
            .Select(static type => type.FullName)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(unexpected);
    }

    [Fact]
    public void ExportedTypeNamesMatchBaseline()
    {
        string[] expected =
        [
            "SatsaviDB.ColumnType",
            "SatsaviDB.ExtendedResultCode",
            "SatsaviDB.GlobalConfig",
            "SatsaviDB.IO.AccessType",
            "SatsaviDB.IO.CountingVfs",
            "SatsaviDB.IO.CountingVfsMetrics",
            "SatsaviDB.IO.CountingVfsSnapshot",
            "SatsaviDB.IO.DefaultVfs",
            "SatsaviDB.IO.DeviceCharacteristics",
            "SatsaviDB.IO.FileControlOp",
            "SatsaviDB.IO.IVirtualFile",
            "SatsaviDB.IO.IVirtualFileSystem",
            "SatsaviDB.IO.MemoryJournal",
            "SatsaviDB.IO.MemoryVfs",
            "SatsaviDB.IO.ShmLockFlags",
            "SatsaviDB.IO.SyncFlags",
            "SatsaviDB.IO.VfsRegistry",
            "SatsaviDB.LockType",
            "SatsaviDB.OpenFlags",
            "SatsaviDB.ResultCode",
            "SatsaviDB.SatsaviBackupProgress",
            "SatsaviDB.SatsaviCheckpointMode",
            "SatsaviDB.SatsaviCheckpointProgress",
            "SatsaviDB.SatsaviCheckpointResult",
            "SatsaviDB.SatsaviCommand",
            "SatsaviDB.SatsaviConnection",
            "SatsaviDB.SatsaviDataReader",
            "SatsaviDB.SatsaviDatabaseHealth",
            "SatsaviDB.SatsaviDiagnosticEvent",
            "SatsaviDB.SatsaviDiagnosticKind",
            "SatsaviDB.SatsaviDurabilityMode",
            "SatsaviDB.SatsaviException",
            "SatsaviDB.SatsaviFileFormat",
            "SatsaviDB.SatsaviFileFormatInfo",
            "SatsaviDB.SatsaviLimits",
            "SatsaviDB.SatsaviParameter",
            "SatsaviDB.SatsaviParameterCollection",
            "SatsaviDB.SatsaviResourceLimits",
            "SatsaviDB.SatsaviStorageMetrics",
            "SatsaviDB.SatsaviTransaction",
            "SatsaviDB.TransactionIsolationLevel",
        ];
        string[] actual = RuntimeAssembly.GetExportedTypes()
            .Select(static type => type.FullName!)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            expected.SequenceEqual(actual, StringComparer.Ordinal),
            "Update the reviewed API baseline deliberately. Current exported types:\n" +
            string.Join("\n", actual));
    }

    [Fact]
    public void PublicMemberSignaturesMatchBaseline()
    {
        const string expectedFingerprint = "328B16D56BD06ABB246B711E0CE161F3EECFEAA4111442E8CC98F823DF33C9CB";
        string[] signatures = BuildPublicApiSignatures();
        string actualFingerprint = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', signatures))));

        Assert.True(
            string.Equals(expectedFingerprint, actualFingerprint, StringComparison.Ordinal),
            $"Update the reviewed API fingerprint deliberately. Current fingerprint: {actualFingerprint}\n" +
            string.Join("\n", signatures));
    }

    [Fact]
    public void HumanReadableManifestMatchesExportedSurface()
    {
        string manifestPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "docs", "public-api-manifest.txt"));
        Assert.True(File.Exists(manifestPath),
            $"Public API manifest not found: {manifestPath}");

        string[] expected = File.ReadLines(manifestPath)
            .Where(static line => line.Length != 0 && !line.StartsWith('#'))
            .ToArray();
        string[] actual = BuildPublicApiSignatures();

        Assert.True(expected.SequenceEqual(actual, StringComparer.Ordinal),
            "The human-readable public API manifest is stale. " +
            "Run SatsaviDB.PublicApiContract with --write-manifest and review the diff.");

        string expectedFingerprint = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', expected))));
        string? recordedFingerprint = File.ReadLines(manifestPath)
            .FirstOrDefault(static line => line.StartsWith("# SHA256: ", StringComparison.Ordinal))?
            ["# SHA256: ".Length..];
        Assert.Equal(expectedFingerprint, recordedFingerprint);
    }

    private static string[] BuildPublicApiSignatures()
    {
        const BindingFlags DeclaredPublic = BindingFlags.Public | BindingFlags.Instance |
                                            BindingFlags.Static | BindingFlags.DeclaredOnly;
        var signatures = new List<string>();

        foreach (Type type in RuntimeAssembly.GetExportedTypes().OrderBy(static type => type.FullName, StringComparer.Ordinal))
        {
            signatures.Add($"T:{FormatType(type)}:{FormatType(type.BaseType)}");

            foreach (ConstructorInfo constructor in type.GetConstructors(DeclaredPublic))
                signatures.Add($"C:{FormatType(type)}({FormatParameters(constructor.GetParameters())})");

            foreach (MethodInfo method in type.GetMethods(DeclaredPublic).Where(static method => !method.IsSpecialName))
                signatures.Add($"M:{FormatType(type)}.{method.Name}({FormatParameters(method.GetParameters())}):{FormatType(method.ReturnType)}");

            foreach (PropertyInfo property in type.GetProperties(DeclaredPublic))
            {
                string accessors = $"{(property.GetMethod?.IsPublic == true ? "get" : "")}{(property.SetMethod?.IsPublic == true ? "set" : "")}";
                signatures.Add($"P:{FormatType(type)}.{property.Name}[{FormatParameters(property.GetIndexParameters())}]:{FormatType(property.PropertyType)}:{accessors}");
            }

            foreach (FieldInfo field in type.GetFields(DeclaredPublic))
            {
                string constant = field.IsLiteral ? $"={field.GetRawConstantValue()}" : string.Empty;
                signatures.Add($"F:{FormatType(type)}.{field.Name}:{FormatType(field.FieldType)}{constant}");
            }

            foreach (EventInfo eventInfo in type.GetEvents(DeclaredPublic))
                signatures.Add($"E:{FormatType(type)}.{eventInfo.Name}:{FormatType(eventInfo.EventHandlerType)}");
        }

        signatures.Sort(StringComparer.Ordinal);
        return signatures.ToArray();
    }

    private static string FormatParameters(ParameterInfo[] parameters)
        => string.Join(",", parameters.Select(static parameter =>
            $"{(parameter.IsOut ? "out " : parameter.ParameterType.IsByRef ? "ref " : string.Empty)}{FormatType(parameter.ParameterType)}"));

    private static string FormatType(Type? type)
    {
        if (type == null)
            return "-";
        if (type.IsByRef)
            return FormatType(type.GetElementType());
        if (type.IsArray)
            return $"{FormatType(type.GetElementType())}[{new string(',', type.GetArrayRank() - 1)}]";
        if (!type.IsGenericType)
            return type.FullName ?? type.Name;

        string name = (type.GetGenericTypeDefinition().FullName ?? type.Name).Split('`')[0];
        return $"{name}<{string.Join(",", type.GetGenericArguments().Select(FormatType))}>";
    }
}
