# Shared plugin-package allowlist matching.
# Dot-source only (no top-level param() or work). Forbidden-prefix / forbidden-exact
# policy stays in eng/verify-plugin-package-files.ps1.

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Normalize-PackagePath([string]$Path) {
    $normalized = $Path.Trim().Replace('\', '/')
    while ($normalized.StartsWith("./", [StringComparison]::Ordinal)) {
        $normalized = $normalized.Substring(2)
    }
    return $normalized
}

function Test-AllowlistMatch([string]$Path, [string[]]$Patterns) {
    $normalized = Normalize-PackagePath $Path
    foreach ($pattern in $Patterns) {
        if ($pattern.EndsWith("/**", [StringComparison]::Ordinal)) {
            $prefix = $pattern.Substring(0, $pattern.Length - 2)
            if ($normalized.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                return $true
            }
        } elseif ($pattern.Contains("*")) {
            if ($normalized -like $pattern) {
                return $true
            }
        } elseif ($normalized.Equals($pattern, [StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    return $false
}

function Read-AllowlistPatterns([string]$Path) {
    if (-not (Test-Path $Path)) {
        throw "Plugin package allowlist not found: $Path"
    }

    $patterns = [System.Collections.Generic.List[string]]::new()
    foreach ($line in Get-Content $Path) {
        $trimmed = $line.Trim()
        if ($trimmed.Length -eq 0 -or $trimmed.StartsWith("#", [StringComparison]::Ordinal)) {
            continue
        }

        $normalized = Normalize-PackagePath $trimmed
        if ([System.IO.Path]::IsPathRooted($normalized) -or $normalized.Contains("..")) {
            throw "Allowlist entry '$trimmed' must be repo-relative and must not contain '..'."
        }

        $patterns.Add($normalized)
    }

    if ($patterns.Count -eq 0) {
        throw "Plugin package allowlist is empty: $Path"
    }

    return $patterns.ToArray()
}
