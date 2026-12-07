# docs-decision-index-completeness: every shipped docs/decisions/NNNN-*.md ADR must appear exactly once
# in docs/decisions/README.md. Dot-sourced by verify-ai-docs.ps1.

function Get-DecisionIndexTableRows {
    param([Parameter(Mandatory)][string]$IndexContent)

    $rows = [System.Collections.Generic.List[object]]::new()
    foreach ($line in ($IndexContent -split "`r?`n")) {
        if ($line -notmatch '^\|\s*\[(?<num>[0-9]{4})\]\((?<file>[0-9]{4}-[^)]+\.md)\)') {
            continue
        }

        $rows.Add([pscustomobject]@{
            AdrNumber = [int]$Matches['num']
            RelativePath = "docs/decisions/$($Matches['file'])"
        })
    }

    return $rows
}

function Test-DecisionIndexParser {
    $issues = [System.Collections.Generic.List[string]]::new()
    $duplicateSample = @'
| [0001](0001-a.md) | a | Accepted |
| [0001](0001-a.md) | a | Accepted |
'@
    $duplicateRows = Get-DecisionIndexTableRows -IndexContent $duplicateSample
    if ($duplicateRows.Count -ne 2) {
        $issues.Add('Decision index parser failed to read duplicate table rows in self-test.')
    }

    $nonAdrSample = '| [0099](notes.md) | note | Accepted |'
    $nonAdrRows = Get-DecisionIndexTableRows -IndexContent $nonAdrSample
    if ($nonAdrRows.Count -ne 0) {
        $issues.Add('Decision index parser treated a non-ADR table file as indexed in self-test.')
    }

    return $issues
}

function Get-DecisionIndexIssue {
    param([Parameter(Mandatory)][string]$RepoRoot)

    $issues = [System.Collections.Generic.List[string]]::new()
    $issues.AddRange([string[]]@(Test-DecisionIndexParser))

    $indexRelative = 'docs/decisions/README.md'
    $indexPath = Join-Path $RepoRoot $indexRelative
    if (-not [System.IO.File]::Exists($indexPath)) {
        $issues.Add("Missing decision index: $indexRelative")
        return $issues
    }

    $gitFilesRaw = & git -C $RepoRoot ls-files --cached --others --exclude-standard 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $gitFilesRaw) {
        $issues.Add('Unable to enumerate shipped ADR files via git ls-files.')
        return $issues
    }

    $shipped = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($relative in $gitFilesRaw) {
        $normalized = $relative.Replace('\', '/')
        if ($normalized -match '^docs/decisions/[0-9]{4}-.+\.md$') {
            [void]$shipped.Add($normalized)
        }
    }

    $indexContent = [System.IO.File]::ReadAllText($indexPath)
    $tableRows = Get-DecisionIndexTableRows -IndexContent $indexContent
    $indexCounts = [System.Collections.Generic.Dictionary[string, int]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($row in $tableRows) {
        $adrFromFile = [int][System.IO.Path]::GetFileName($row.RelativePath).Substring(0, 4)
        if ($row.AdrNumber -ne $adrFromFile) {
            $issues.Add("Decision index ADR id mismatch: $($row.RelativePath) ($indexRelative)")
        }

        if (-not $indexCounts.ContainsKey($row.RelativePath)) {
            $indexCounts[$row.RelativePath] = 0
        }
        $indexCounts[$row.RelativePath]++
    }

    foreach ($entry in $indexCounts.GetEnumerator()) {
        if ($entry.Value -gt 1) {
            $issues.Add("Decision index duplicate entry: $($entry.Key) ($($entry.Value) times)")
        }
        if (-not $shipped.Contains($entry.Key)) {
            $issues.Add("Decision index references missing ADR: $($entry.Key)")
        }
    }

    foreach ($adr in $shipped) {
        if (-not $indexCounts.ContainsKey($adr)) {
            $issues.Add("Decision index missing shipped ADR: $adr")
        }
    }

    for ($index = 1; $index -lt $tableRows.Count; $index++) {
        if ($tableRows[$index].AdrNumber -le $tableRows[$index - 1].AdrNumber) {
            $issues.Add("Decision index ADR numbers are not strictly ascending ($indexRelative).")
            break
        }
    }

    return $issues
}