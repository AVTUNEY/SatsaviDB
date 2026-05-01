using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SatsaviDB.Bench;

/// <summary>
/// Generates a unified HTML report combining all BenchmarkDotNet results into ONE consolidated report.
/// Runs after benchmarks complete to parse individual HTML files and create index.html.
/// </summary>
public static class UnifiedReportGenerator
{
    public static void GenerateUnifiedReport(string artifactsPath)
    {
        Console.WriteLine("\n🔄 Generating unified report...");
        
        var htmlFiles = Directory.GetFiles(artifactsPath, "*.html")
            .Where(f => !f.EndsWith("index.html"))
            .OrderBy(f => f)
            .ToList();

        if (!htmlFiles.Any())
        {
            Console.WriteLine("⚠️  No benchmark HTML files found in " + artifactsPath);
            return;
        }

        var benchmarkData = new List<BenchmarkResult>();
        
        foreach (var htmlFile in htmlFiles)
        {
            try
            {
                ExtractBenchmarkData(htmlFile, benchmarkData);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️  Error parsing {Path.GetFileName(htmlFile)}: {ex.Message}");
            }
        }

        var unifiedHtml = BuildUnifiedHtml(benchmarkData, htmlFiles.Count);
        var outputPath = Path.Combine(artifactsPath, "index.html");
        File.WriteAllText(outputPath, unifiedHtml);
        
        Console.WriteLine($"✅ Unified report generated: {outputPath}");
        Console.WriteLine($"   Combined {benchmarkData.Count} benchmark results from {htmlFiles.Count} classes\n");
    }

    private static void ExtractBenchmarkData(string htmlFile, List<BenchmarkResult> results)
    {
        var content = File.ReadAllText(htmlFile);
        var fileName = Path.GetFileNameWithoutExtension(htmlFile);
        
        // Extract table rows (simplified parsing)
        var tableRowPattern = @"<tr><td>([^<]+)</td><td>([^<]+)</td><td>([^<]+)</td><td>([^<]+)</td><td>([^<]+)</td><td>([^<]+)</td><td>([^<]+)</td><td>([^<]+)</td>";
        var matches = Regex.Matches(content, tableRowPattern);

        foreach (Match match in matches)
        {
            if (match.Groups.Count >= 9)
            {
                results.Add(new BenchmarkResult
                {
                    BenchmarkClass = fileName.Replace("-20260501-162040", "").Replace("-20260501-162234", ""),
                    Method = match.Groups[1].Value.Trim(),
                    Mean = match.Groups[2].Value.Trim(),
                    Error = match.Groups[3].Value.Trim(),
                    StdDev = match.Groups[4].Value.Trim(),
                    Gen0 = match.Groups[5].Value.Trim(),
                    Gen1 = match.Groups[6].Value.Trim(),
                    Gen2 = match.Groups[7].Value.Trim(),
                    Allocated = match.Groups[8].Value.Trim()
                });
            }
        }
    }

    private static string BuildUnifiedHtml(List<BenchmarkResult> results, int classCount)
    {
        var html = @"<!DOCTYPE html>
<html lang='en'>
<head>
    <meta charset='utf-8' />
    <meta name='viewport' content='width=device-width, initial-scale=1.0' />
    <title>SatsaviDB - Unified Benchmark Report</title>
    <style type='text/css'>
        * { margin: 0; padding: 0; box-sizing: border-box; }
        body { 
            font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, Oxygen, Ubuntu, Cantarell, sans-serif;
            background: linear-gradient(135deg, #667eea 0%, #764ba2 100%);
            min-height: 100vh;
            padding: 20px;
        }
        .container {
            max-width: 1400px;
            margin: 0 auto;
            background: white;
            border-radius: 12px;
            box-shadow: 0 20px 60px rgba(0,0,0,0.3);
            overflow: hidden;
        }
        .header {
            background: linear-gradient(135deg, #667eea 0%, #764ba2 100%);
            color: white;
            padding: 40px;
            text-align: center;
        }
        .header h1 {
            font-size: 2.5em;
            margin-bottom: 10px;
            font-weight: 700;
        }
        .header p {
            font-size: 1.1em;
            opacity: 0.9;
        }
        .stats-bar {
            display: flex;
            justify-content: space-around;
            flex-wrap: wrap;
            padding: 30px;
            background: #f8f9fa;
            border-bottom: 1px solid #e9ecef;
        }
        .stat {
            text-align: center;
            padding: 10px 20px;
        }
        .stat-number {
            font-size: 2em;
            font-weight: 700;
            color: #667eea;
        }
        .stat-label {
            font-size: 0.9em;
            color: #666;
            margin-top: 5px;
        }
        .content {
            padding: 30px;
        }
        .benchmark-class {
            margin-bottom: 40px;
            border: 1px solid #e9ecef;
            border-radius: 8px;
            overflow: hidden;
        }
        .benchmark-class-header {
            background: #f8f9fa;
            padding: 15px 20px;
            border-bottom: 2px solid #667eea;
            cursor: pointer;
            display: flex;
            justify-content: space-between;
            align-items: center;
            font-weight: 600;
            color: #333;
        }
        .benchmark-class-header:hover {
            background: #e9ecef;
        }
        .toggle-icon {
            font-size: 1.2em;
            transition: transform 0.3s;
        }
        .benchmark-class-header.collapsed .toggle-icon {
            transform: rotate(-90deg);
        }
        .benchmark-class-body {
            padding: 20px;
            transition: max-height 0.3s, opacity 0.3s;
            max-height: 2000px;
            opacity: 1;
        }
        .benchmark-class-body.collapsed {
            max-height: 0;
            opacity: 0;
            overflow: hidden;
        }
        table {
            width: 100%;
            border-collapse: collapse;
            font-size: 0.95em;
        }
        th, td {
            padding: 12px;
            text-align: left;
            border-bottom: 1px solid #e9ecef;
        }
        th {
            background: #f8f9fa;
            font-weight: 600;
            color: #333;
            text-align: center;
            border-bottom: 2px solid #dee2e6;
        }
        td {
            text-align: center;
        }
        td:first-child {
            text-align: left;
            font-weight: 500;
            color: #333;
        }
        tr:hover {
            background: #f8f9fa;
        }
        .memory-warning {
            color: #dc3545;
            font-weight: 600;
        }
        .memory-good {
            color: #28a745;
            font-weight: 600;
        }
        .time-slow {
            color: #dc3545;
            font-weight: 600;
        }
        .time-good {
            color: #28a745;
            font-weight: 600;
        }
        .footer {
            background: #f8f9fa;
            padding: 20px;
            text-align: center;
            border-top: 1px solid #e9ecef;
            color: #666;
            font-size: 0.9em;
        }
        .filter-box {
            margin-bottom: 30px;
            padding: 20px;
            background: #f8f9fa;
            border-radius: 8px;
            border-left: 4px solid #667eea;
        }
        .filter-box input {
            width: 100%;
            padding: 10px;
            border: 1px solid #dee2e6;
            border-radius: 4px;
            font-size: 1em;
        }
        .search-highlight {
            background-color: #fff3cd;
            font-weight: 600;
            padding: 0 3px;
            border-radius: 2px;
        }
    </style>
</head>
<body>
    <div class='container'>
        <div class='header'>
            <h1>🚀 SatsaviDB Benchmark Results</h1>
            <p>Unified Performance Report - All Benchmarks in One View</p>
        </div>
        
        <div class='stats-bar'>
            <div class='stat'>
                <div class='stat-number'>" + results.Count + @"</div>
                <div class='stat-label'>Total Benchmarks</div>
            </div>
            <div class='stat'>
                <div class='stat-number'>" + classCount + @"</div>
                <div class='stat-label'>Benchmark Classes</div>
            </div>
            <div class='stat'>
                <div class='stat-number'>" + DateTime.Now.ToString("HH:mm:ss") + @"</div>
                <div class='stat-label'>Generated</div>
            </div>
        </div>

        <div class='content'>
            <div class='filter-box'>
                <input type='text' id='searchInput' placeholder='🔍 Search benchmarks by name or metric...' />
            </div>";

        // Group by benchmark class
        var grouped = results.GroupBy(r => r.BenchmarkClass).OrderBy(g => g.Key);
        
        foreach (var group in grouped)
        {
            html += $@"
            <div class='benchmark-class'>
                <div class='benchmark-class-header' onclick='toggleClass(this)'>
                    <span>{group.Key} ({group.Count()} tests)</span>
                    <span class='toggle-icon'>▼</span>
                </div>
                <div class='benchmark-class-body'>
                    <table>
                        <thead>
                            <tr>
                                <th>Method</th>
                                <th>Mean</th>
                                <th>Error</th>
                                <th>StdDev</th>
                                <th>Gen0</th>
                                <th>Gen1</th>
                                <th>Gen2</th>
                                <th>Allocated</th>
                            </tr>
                        </thead>
                        <tbody>";

            foreach (var result in group)
            {
                var methodClass = GetMethodCssClass(result.Mean);
                html += $@"
                            <tr class='result-row' data-search='{result.Method.ToLower()} {result.Mean.ToLower()}'>
                                <td>{result.Method}</td>
                                <td class='{methodClass}'>{result.Mean}</td>
                                <td>{result.Error}</td>
                                <td>{result.StdDev}</td>
                                <td>{result.Gen0}</td>
                                <td>{result.Gen1}</td>
                                <td>{result.Gen2}</td>
                                <td>{result.Allocated}</td>
                            </tr>";
            }

            html += @"
                        </tbody>
                    </table>
                </div>
            </div>";
        }

        html += @"
        </div>

        <div class='footer'>
            <p>Generated on " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + @" | BenchmarkDotNet Report</p>
        </div>
    </div>

    <script>
        function toggleClass(header) {
            header.classList.toggle('collapsed');
            const body = header.nextElementSibling;
            body.classList.toggle('collapsed');
        }

        const searchInput = document.getElementById('searchInput');
        searchInput?.addEventListener('keyup', function(e) {
            const query = e.target.value.toLowerCase();
            const rows = document.querySelectorAll('.result-row');
            const classes = document.querySelectorAll('.benchmark-class');
            
            let visibleClassCount = 0;
            classes.forEach(benchClass => {
                const rows = benchClass.querySelectorAll('.result-row');
                let anyVisible = false;
                
                rows.forEach(row => {
                    const isMatch = row.dataset.search.includes(query);
                    row.style.display = isMatch ? '' : 'none';
                    if (isMatch) anyVisible = true;
                });
                
                benchClass.style.display = anyVisible || query === '' ? '' : 'none';
                if (anyVisible || query === '') visibleClassCount++;
            });
        });

        // Auto-expand on page load if 5 or fewer classes
        window.addEventListener('load', function() {
            const headers = document.querySelectorAll('.benchmark-class-header');
            if (headers.length <= 5) {
                headers.forEach(h => {
                    h.classList.remove('collapsed');
                    h.nextElementSibling.classList.remove('collapsed');
                });
            }
        });
    </script>
</body>
</html>";
        
        return html;
    }

    private static string GetMethodCssClass(string mean)
    {
        if (mean.Contains("NA")) return "";
        if (mean.Contains("s") && !mean.Contains("μ") && !mean.Contains("m"))
        {
            return "time-slow"; // seconds = slow
        }
        return "time-good";
    }

    private class BenchmarkResult
    {
        public string BenchmarkClass { get; set; }
        public string Method { get; set; }
        public string Mean { get; set; }
        public string Error { get; set; }
        public string StdDev { get; set; }
        public string Gen0 { get; set; }
        public string Gen1 { get; set; }
        public string Gen2 { get; set; }
        public string Allocated { get; set; }
    }
}
