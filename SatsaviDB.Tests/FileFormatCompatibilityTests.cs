using System.Text.Json;
using System.Security.Cryptography;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class FileFormatCompatibilityTests
{
    [Fact]
    public void EveryReleasedFixture_OpensReadsAndPassesIntegrityCheck()
    {
        string fixtureRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        string[] manifests = Directory.GetFiles(
            fixtureRoot, "manifest.json", SearchOption.AllDirectories);
        Assert.NotEmpty(manifests);

        foreach (string manifestPath in manifests)
        {
            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
            string fileName = manifest.RootElement.GetProperty("file").GetString()!;
            string path = Path.Combine(Path.GetDirectoryName(manifestPath)!, fileName);
            string expectedHash = manifest.RootElement.GetProperty("sha256").GetString()!;
            string actualHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            Assert.Equal(expectedHash, actualHash);
            var format = SatsaviFileFormat.Inspect(path);

            Assert.Equal(manifest.RootElement.GetProperty("schemaFormat").GetInt32(),
                format.SchemaFormat);
            Assert.InRange(format.SchemaFormat, 1, SatsaviFileFormat.CurrentSchemaFormat);
            using var connection = DbHelper.OpenFile(path);
            Assert.Equal("v1-compatible", DbHelper.Scalar(connection,
                "SELECT value FROM fixture_rows WHERE id=1"));
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
        }
    }

    [Fact]
    public void Inspect_RejectsNonDatabaseFile()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "not a database");
            Assert.Throws<SatsaviException>(() => SatsaviFileFormat.Inspect(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
