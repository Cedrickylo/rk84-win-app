<#
.SYNOPSIS
    Generates Keep-a-Changelog Markdown release notes from Git commits since the previous v* tag.
.DESCRIPTION
    Zero-dependency script compatible with Windows PowerShell 5.1 and PowerShell 7+ (pwsh).
    Finds the latest previous v* tag merged into ToRef (excluding Tag), parses non-merge commit
    subjects (supporting both Conventional Commits and plain messages via keyword heuristics),
    filters merge/release-bump noise, deduplicates entries, and groups them into Keep-a-Changelog
    sections (Added, Changed, Fixed, Removed).
#>
[CmdletBinding()]
param(
    [string]$Tag = '',
    [string]$FromRef = '',
    [string]$ToRef = 'HEAD',
    [string]$OutputPath = ''
)

$ErrorActionPreference = 'Stop'

try {
    [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
} catch { }

function Resolve-GitExecutable {
    $cmd = Get-Command git -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source) {
        return $cmd.Source
    }

    $candidates = @(
        (Join-Path $env:ProgramFiles 'Git\cmd\git.exe'),
        (Join-Path $env:ProgramFiles 'Git\bin\git.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Git\cmd\git.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Git\cmd\git.exe'),
        (Join-Path $env:LOCALAPPDATA 'Atlassian\SourceTree\git_local\bin\git.exe'),
        (Join-Path $env:USERPROFILE 'scoop\shims\git.exe')
    )

    foreach ($candidate in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and (Test-Path $candidate)) {
            return $candidate
        }
    }

    throw 'git executable not found on PATH or standard Windows install locations.'
}

function Invoke-GitLines {
    param(
        [string]$GitExe,
        [string[]]$Arguments
    )

    $prevPref = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $output = & $GitExe @Arguments 2>$null
    $code = $LASTEXITCODE
    $ErrorActionPreference = $prevPref

    if ($code -ne 0) {
        return @()
    }

    return @($output | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_.Trim() })
}

function Format-CommitEntry {
    param(
        [string]$Text,
        [string]$Scope = '',
        [bool]$IsBreaking = $false
    )

    $clean = ($Text -replace '\s+', ' ').Trim()
    # Strip trailing period unless it ends with an ellipsis or known abbreviation
    if ($clean.EndsWith('.') -and -not $clean.EndsWith('...')) {
        $clean = $clean.TrimEnd('.')
    }

    if ($clean.Length -gt 0 -and $clean -cmatch '^[a-z](?:[a-z\s]|$)') {
        $clean = $clean.Substring(0, 1).ToUpperInvariant() + $clean.Substring(1)
    }

    if (-not [string]::IsNullOrWhiteSpace($Scope)) {
        $clean = "**$($Scope.Trim()):** $clean"
    }

    if ($IsBreaking) {
        $clean = "**Breaking:** $clean"
    }

    return $clean
}

function Test-NoiseCommit {
    param([string]$Subject)

    if ([string]::IsNullOrWhiteSpace($Subject)) { return $true }

    # Defensive merge / revert-merge filter
    if ($Subject -match '^(?i)(merge\s+(pull request|branch|remote-tracking|tag)|revert\s+"merge\b)') {
        return $true
    }

    # Release / version-bump / skip-ci noise
    if ($Subject -match '^(?i)(chore(\(release\))?:\s*)?(bump\s+version|version\s+bump|release\s+v?\d+\.\d+|prepare\s+(for\s+)?release|cut\s+release|set\s+version\s+to\s+v?\d+\.\d+|v?\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$)') {
        return $true
    }

    if ($Subject -match '^(?i)(chore(\(changelog\))?:\s*)?(update(d)?\s+changelog(\.md)?(\s+for\s+v?\d+\.\d+.*)?$|\[skip\s+ci\]|\[ci\s+skip\])') {
        return $true
    }

    return $false
}

function Get-CommitCategoryAndEntry {
    param([string]$Subject)

    $trimmed = $Subject.Trim()

    # 1. Conventional Commits: type(scope)!: description
    $convPattern = '^(?<type>[A-Za-z]+)(?:\((?<scope>[^)]+)\))?(?<breaking>!)?:\s*(?<desc>.+)$'
    if ($trimmed -match $convPattern) {
        $type = $Matches['type'].ToLowerInvariant()
        $scope = if ($Matches['scope']) { $Matches['scope'].Trim() } else { '' }
        $breaking = ($Matches['breaking'] -eq '!')
        $desc = $Matches['desc'].Trim()

        $knownTypes = @{
            'feat'     = 'Added'
            'add'      = 'Added'
            'fix'      = 'Fixed'
            'bugfix'   = 'Fixed'
            'hotfix'   = 'Fixed'
            'security' = 'Fixed'
            'remove'   = 'Removed'
            'revert'   = 'Removed'
            'perf'     = 'Changed'
            'refactor' = 'Changed'
            'docs'     = 'Changed'
            'style'    = 'Changed'
            'test'     = 'Changed'
            'tests'    = 'Changed'
            'build'    = 'Changed'
            'ci'       = 'Changed'
            'chore'    = 'Changed'
            'deps'     = 'Changed'
            'ops'      = 'Changed'
        }

        if ($knownTypes.ContainsKey($type) -and -not [string]::IsNullOrWhiteSpace($desc)) {
            $category = $knownTypes[$type]
            $entry = Format-CommitEntry -Text $desc -Scope $scope -IsBreaking $breaking
            return [PSCustomObject]@{
                Category = $category
                Entry    = $entry
            }
        }
    }

    # 2. Plain commit message keyword heuristics
    $category = 'Changed'
    if ($trimmed -match '(?i)\b(fix|fixes|fixed|bugfix|bug\s*fix|bug\s*fixs|hotfix|resolve|resolves|resolved|patch|patched|crash|regression)\b') {
        $category = 'Fixed'
    } elseif ($trimmed -match '(?i)\b(remove|removes|removed|delete|deletes|deleted|drop|drops|dropped|deprecate|deprecated)\b') {
        $category = 'Removed'
    } elseif ($trimmed -match '(?i)^(add|adds|added|implement|implements|implemented|introduce|introduces|introduced|create|creates|created|new|support|enable|enabled)\b' -or
              $trimmed -match '(?i)\b(add|added|implement|implemented|support)\b') {
        $category = 'Added'
    }

    return [PSCustomObject]@{
        Category = $category
        Entry    = (Format-CommitEntry -Text $trimmed)
    }
}

$gitExe = Resolve-GitExecutable

# Resolve previous v* tag merged into ToRef (excluding current Tag)
$prevTag = $FromRef.Trim()
if ([string]::IsNullOrWhiteSpace($prevTag)) {
    $excludedTags = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    if (-not [string]::IsNullOrWhiteSpace($Tag)) {
        $normTag = $Tag.Trim()
        [void]$excludedTags.Add($normTag)
        if ($normTag.StartsWith('v', [System.StringComparison]::OrdinalIgnoreCase)) {
            [void]$excludedTags.Add($normTag.Substring(1))
        } else {
            [void]$excludedTags.Add("v$normTag")
        }
    } else {
        # If no explicit Tag was passed, exclude any v* tag pointing directly at ToRef
        $tagsAtToRef = Invoke-GitLines -GitExe $gitExe -Arguments @('tag', '--points-at', $ToRef, '--list', 'v*')
        foreach ($t in $tagsAtToRef) {
            [void]$excludedTags.Add($t)
        }
    }

    $mergedTags = Invoke-GitLines -GitExe $gitExe -Arguments @('tag', '--merged', $ToRef, '--list', 'v*', '--sort=-v:refname')
    foreach ($candidateTag in $mergedTags) {
        if (-not $excludedTags.Contains($candidateTag)) {
            $prevTag = $candidateTag
            break
        }
    }
}

$range = if (-not [string]::IsNullOrWhiteSpace($prevTag)) { "$prevTag..$ToRef" } else { $ToRef }
$subjects = Invoke-GitLines -GitExe $gitExe -Arguments @('log', $range, '--no-merges', '--format=%s')

$sections = [ordered]@{
    'Added'   = New-Object 'System.Collections.Generic.List[string]'
    'Changed' = New-Object 'System.Collections.Generic.List[string]'
    'Fixed'   = New-Object 'System.Collections.Generic.List[string]'
    'Removed' = New-Object 'System.Collections.Generic.List[string]'
}

$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

foreach ($subject in $subjects) {
    if (Test-NoiseCommit -Subject $subject) {
        continue
    }

    $parsed = Get-CommitCategoryAndEntry -Subject $subject
    if ([string]::IsNullOrWhiteSpace($parsed.Entry)) {
        continue
    }

    if ($seen.Add($parsed.Entry)) {
        $sections[$parsed.Category].Add($parsed.Entry)
    }
}

$mdLines = New-Object 'System.Collections.Generic.List[string]'
$totalEntries = 0

foreach ($sectionName in $sections.Keys) {
    $items = $sections[$sectionName]
    if ($items.Count -eq 0) { continue }

    if ($mdLines.Count -gt 0) {
        $mdLines.Add('')
    }
    $mdLines.Add("### $sectionName")
    foreach ($item in $items) {
        $mdLines.Add("- $item")
        $totalEntries++
    }
}

if ($totalEntries -eq 0) {
    $mdLines.Add('### Changed')
    $mdLines.Add('- Maintenance and stability improvements.')
}

$markdown = ($mdLines -join "`n").Trim()

if (-not [string]::IsNullOrWhiteSpace($OutputPath)) {
    $outDir = Split-Path -Parent $OutputPath
    if (-not [string]::IsNullOrWhiteSpace($outDir) -and -not (Test-Path $outDir)) {
        New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    }
    [System.IO.File]::WriteAllText($OutputPath, $markdown + "`n", (New-Object System.Text.UTF8Encoding($false)))
} else {
    Write-Output $markdown
}
