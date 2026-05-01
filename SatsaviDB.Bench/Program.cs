using BenchmarkDotNet.Running;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Attributes;
using System;
using System.Reflection;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace SatsaviDB.Bench;

internal static class ProgramNew
{
    static void Main(string[] args)
    {
        // Create custom config for better reporting
        var config = ManualConfig.Create(DefaultConfig.Instance)
            .AddDiagnoser(MemoryDiagnoser.Default);

        // Get all benchmark types from assembly
        var benchmarkTypes = typeof(ProgramNew).Assembly.GetTypes()
            .Where(t => t.GetMethods()
                .Any(m => m.GetCustomAttribute<BenchmarkAttribute>() != null))
            .ToList();

        Console.WriteLine($"Found {benchmarkTypes.Count} benchmark classes");
        Console.WriteLine("Generating combined benchmark report...\n");

        // Run all benchmarks
        foreach (var type in benchmarkTypes)
        {
            BenchmarkRunner.Run(type, config);
        }

        Console.WriteLine("\n");
        Console.WriteLine("╔════════════════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║                     ALL BENCHMARKS COMPLETED                                  ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════════════════╝");
        Console.WriteLine();
        
        // Generate unified report
        var artifactsPath = Path.Combine(AppContext.BaseDirectory, "BenchmarkDotNet.Artifacts");
        if (Directory.Exists(artifactsPath))
        {
            UnifiedReportGenerator.GenerateUnifiedReport(artifactsPath);
            Console.WriteLine("📁 Reports location: SatsaviDB.Bench/BenchmarkDotNet.Artifacts/");
            Console.WriteLine("📊 Open index.html for unified report with all benchmarks");
            Console.WriteLine("   OR open individual *.html files for detailed class-specific results");
        }
        else
        {
            Console.WriteLine("📁 Reports location: SatsaviDB.Bench/BenchmarkDotNet.Artifacts/");
            Console.WriteLine("📊 Check the directory for generated HTML reports");
        }
        Console.WriteLine();
    }
}
