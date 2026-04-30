# C# Code Cleanup Script for SatsaviDB
# Applies all cleanup rules to .cs files

param(
    [string]$Path = ".",
    [switch]$DryRun = $false
)

function Remove-CommentsAndClean {
    param([string]$Content)
    
    $lines = $Content -split "`n"
    $result = @()
    $i = 0
    $inBlockComment = $false
    
    while ($i -lt $lines.Count) {
        $line = $lines[$i]
        
        # Handle block comments
        if ($line -match '/\*') {
            $inBlockComment = $true
            if ($line -match '\*/') {
                $inBlockComment = $false
            }
            $i++
            continue
        }
        
        if ($inBlockComment) {
            if ($line -match '\*/') {
                $inBlockComment = $false
            }
            $i++
            continue
        }
        
        # Keep XML doc comments (///)
        if ($line -match '^\s*///') {
            $result += $line
            $i++
            continue
        }
        
        # Remove line comments but preserve TODO/FIXME in minimal form
        if ($line -match '//') {
            $beforeComment = $line -replace '//.*$', ''
            if ($line -match '// TODO|// FIXME') {
                # Keep TODO/FIXME as inline comment
                $todo = $line -replace '.*(//.*(TODO|FIXME)[^\n]*).*', '$1'
                if ($beforeComment.Trim()) {
                    $result += $beforeComment.TrimEnd() + " " + $todo
                }
            } else {
                if ($beforeComment.Trim()) {
                    $result += $beforeComment
                }
            }
        } else {
            $result += $line
        }
        
        $i++
    }
    
    return $result -join "`n"
}

function Replace-TypesWithVar {
    param([string]$Content)
    
    # Don't apply to class declarations, method signatures, properties
    # Only apply to local variable declarations
    
    $patterns = @(
        # int x = value;
        @{ pattern = '\bint\s+(\w+)\s*=\s*'; replacement = 'var $1 = ' },
        # string s = value;
        @{ pattern = '\bstring\s+(\w+)\s*=\s*'; replacement = 'var $1 = ' },
        # bool b = value;
        @{ pattern = '\bbool\s+(\w+)\s*=\s*'; replacement = 'var $1 = ' },
        # double d = value;
        @{ pattern = '\bdouble\s+(\w+)\s*=\s*'; replacement = 'var $1 = ' },
        # float f = value;
        @{ pattern = '\bfloat\s+(\w+)\s*=\s*'; replacement = 'var $1 = ' },
        # long l = value;
        @{ pattern = '\blong\s+(\w+)\s*=\s*'; replacement = 'var $1 = ' },
        # byte b = value;
        @{ pattern = '\bbyte\s+(\w+)\s*=\s*'; replacement = 'var $1 = ' },
    )
    
    foreach ($pat in $patterns) {
        $Content = $Content -replace $pat.pattern, $pat.replacement
    }
    
    return $Content
}

function Remove-UnusedUsings {
    param([string]$Content)
    
    $lines = $Content -split "`n"
    $usings = @()
    $usingLines = @()
    
    # Collect all using statements
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^\s*using\s+([^;]+);') {
            $ns = $matches[1].Trim()
            $usings += $ns
            $usingLines += $i
        }
    }
    
    # Check which usings are actually used
    $usedUsings = @()
    $codeContent = ($lines | Where-Object { $_ -notmatch '^\s*using\s+' }) -join "`n"
    
    foreach ($using in $usings) {
        # Simple heuristic: check if namespace is referenced
        if ($using -like 'System*' -or $codeContent -match [regex]::Escape($using -replace 'static ', '')) {
            $usedUsings += $using
        }
    }
    
    # Rebuild with only used usings
    $newLines = @()
    $usingIdx = 0
    foreach ($i in 0..($lines.Count - 1)) {
        if ($i -in $usingLines) {
            $using = $lines[$i] -replace '^\s*using\s+([^;]+);.*', '$1' | ForEach-Object { $_.Trim() }
            if ($using -in $usedUsings -or $using -like 'System*') {
                $newLines += $lines[$i]
            }
        } else {
            $newLines += $lines[$i]
        }
    }
    
    return $newLines -join "`n"
}

function Convert-UsingBlocks {
    param([string]$Content)
    
    # Convert using (var x = ...) { ... } to using var x = ...;
    # This is a simplified version - full implementation would need proper parsing
    $pattern = 'using\s*\(\s*(var|[^\s]+)\s+(\w+)\s*=\s*([^)]+)\)\s*\{'
    $replacement = 'using $1 $2 = $3;'
    
    $Content = $Content -replace $pattern, $replacement
    
    return $Content
}

# Main processing
$files = Get-ChildItem -Path $Path -Filter "*.cs" -Recurse | Where-Object { $_.FullName -notmatch '[/\\](obj|bin)[/\\]' }

Write-Host "Found $($files.Count) C# files to process"

foreach ($file in $files) {
    Write-Host "Processing: $($file.FullName)"
    
    $content = [System.IO.File]::ReadAllText($file.FullName)
    
    # Apply cleanup rules
    $content = Remove-CommentsAndClean -Content $content
    $content = Remove-UnusedUsings -Content $content
    $content = Convert-UsingBlocks -Content $content
    
    if (-not $DryRun) {
        [System.IO.File]::WriteAllText($file.FullName, $content)
    }
}

Write-Host "Cleanup complete!"
