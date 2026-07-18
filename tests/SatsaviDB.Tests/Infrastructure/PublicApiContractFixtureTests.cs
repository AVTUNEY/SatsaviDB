using System.Diagnostics;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PublicApiContractFixtureTests
{
    [Fact]
    public void ExternalConsumer_CompilesAndRunsUsingOnlySupportedApi()
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
        string fixturePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "tests", "SatsaviDB.PublicApiContract", "bin", configuration, "net10.0",
            "SatsaviDB.PublicApiContract.dll"));
        Assert.True(File.Exists(fixturePath),
            $"Public API contract fixture not found: {fixturePath}");

        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        startInfo.ArgumentList.Add(fixturePath);

        using Process? process = Process.Start(startInfo);
        Assert.NotNull(process);
        Assert.True(process.WaitForExit(30_000),
            "Public API contract fixture did not finish within 30 seconds.");
        string standardError = process.StandardError.ReadToEnd();
        string standardOutput = process.StandardOutput.ReadToEnd();
        Assert.True(process.ExitCode == 0,
            $"Public API contract fixture exited with {process.ExitCode}.\n" +
            standardOutput + standardError);
    }
}
