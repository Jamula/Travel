#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $Receipt,
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string] $ExpectedCommit,
    [string] $ExpectedRun,
    [switch] $CurrentRun
)

$ErrorActionPreference = 'Stop'
$ExpectedCommit = $ExpectedCommit.ToLowerInvariant()
$Receipt = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Receipt)
if (-not (Test-Path -LiteralPath $Receipt -PathType Leaf)) {
    throw 'Missing coverage receipt.'
}
try { $data = Get-Content -Raw -LiteralPath $Receipt | ConvertFrom-Json -AsHashtable }
catch { throw "Invalid coverage receipt JSON: $($_.Exception.Message)" }
if ($data -isnot [hashtable] -or $data.schemaVersion -notin @(1, 2) -or $data.repository -cne 'Jamula/Travel') {
    throw 'Invalid Travel coverage receipt.'
}
if ($data.commitOid -isnot [string] -or $data.commitOid -notmatch '^[0-9a-fA-F]{64}$') {
    throw 'Missing or invalid coverage commit OID.'
}
if ($data.commitOid.ToLowerInvariant() -cne $ExpectedCommit) {
    throw "Stale coverage receipt: expected $ExpectedCommit, got $($data.commitOid)."
}
$floor = $data.floorPercent
if (($floor -isnot [int] -and $floor -isnot [long]) -or $floor -ne 95 -or
    ($data.schemaVersion -eq 2 -and ($data.floors -isnot [hashtable] -or
    ($data.floors.lines -isnot [int] -and $data.floors.lines -isnot [long]) -or $data.floors.lines -ne 95 -or
    ($data.floors.branches -isnot [int] -and $data.floors.branches -isnot [long]) -or $data.floors.branches -ne 95))) {
    throw 'Invalid Travel coverage floors: expected 95% for lines and branches.'
}
$floors = if ($data.schemaVersion -eq 2) { $data.floors } else { @{ lines = $floor; branches = $floor } }
$assemblies = @('Travel.Api', 'Travel.Azure', 'Travel.Web')
if (-not $data.assemblies -or (Compare-Object $assemblies @($data.assemblies | Sort-Object) -CaseSensitive)) {
    throw 'Missing or invalid Travel coverage assemblies.'
}
if ($data.producer -isnot [hashtable] -or $data.producer.tool -cne 'coverlet.console' -or
    $data.producer.version -isnot [string] -or $data.producer.version -notmatch '^\d+\.\d+\.\d+$' -or
    $data.producer.dotnetSdk -isnot [string] -or $data.producer.dotnetSdk -notmatch '^\d+\.\d+\.\d+$' -or
    $data.configuration -cne 'Release') {
    throw 'Missing or invalid coverage producer.'
}
if ($data.cobertura -isnot [string] -or $data.cobertura -cnotmatch '^[A-Za-z0-9][A-Za-z0-9_.-]*\.cobertura\.xml$') {
    throw 'Missing or invalid Cobertura report filename.'
}
$raw = Join-Path (Split-Path -Parent $Receipt) $data.cobertura
if (-not (Test-Path -LiteralPath $raw -PathType Leaf)) {
    throw 'Missing Cobertura coverage report.'
}
if ($data.coberturaSha256 -isnot [string] -or $data.coberturaSha256 -notmatch '^[0-9a-fA-F]{64}$') {
    throw 'Missing or invalid Cobertura coverage report SHA-256.'
}
$hash = (Get-FileHash -LiteralPath $raw -Algorithm SHA256).Hash
if ($hash -ine $data.coberturaSha256) {
    throw 'Stale Cobertura coverage report: SHA-256 does not match the receipt.'
}
try { [xml] $report = Get-Content -Raw -LiteralPath $raw }
catch { throw "Invalid Cobertura coverage report XML: $($_.Exception.Message)" }
if ($report.DocumentElement.Name -cne 'coverage' -or
    (Compare-Object $assemblies @($report.coverage.packages.package.name | Sort-Object) -CaseSensitive)) {
    throw 'Missing or invalid Cobertura coverage assemblies.'
}
function Get-Integer($value) {
    if ($value -is [int] -or $value -is [long]) { return [long] $value }
    throw 'Expected integer coverage count.'
}

function Get-RawInteger($value) {
    $parsed = 0L
    if ($value -is [string] -and $value -cmatch '^\d+$' -and [long]::TryParse($value, [ref] $parsed)) { return $parsed }
    throw 'Expected integer Cobertura coverage count.'
}

function Get-Rate($value) {
    $parsed = 0D
    if ($value -is [string] -and $value -cmatch '^(0(\.\d+)?|1(\.0+)?)$' -and
        [decimal]::TryParse($value, [Globalization.NumberStyles]::AllowDecimalPoint, [Globalization.CultureInfo]::InvariantCulture, [ref] $parsed)) {
        return $parsed
    }
    throw 'Expected Cobertura coverage rate.'
}

function Get-BranchCovered($rate, $total, $knownCovered = $null) {
    if ($null -ne $knownCovered) {
        if ($total -gt 0 -and [Math]::Abs([decimal] $knownCovered / $total - $rate) -gt 0.0001D) {
            throw 'Invalid Cobertura branch coverage rate.'
        }
        return $knownCovered
    }
    $covered = [long] [Math]::Round($rate * $total, 0, [MidpointRounding]::AwayFromZero)
    # Coverlet's method/class rates have four decimal places; large totals can make the rate ambiguous.
    if ($total -gt 0 -and [Math]::Abs([decimal] $covered / $total - $rate) -gt 0.0001D) {
        throw 'Invalid Cobertura branch coverage rate.'
    }
    if ($total -gt 0 -and $total -ge 10000 -and
        $total * 0.0001D -ge 1 -and
        ($covered -gt 0 -and [Math]::Abs([decimal] ($covered - 1) / $total - $rate) -lt 0.0001D -or
        $covered -lt $total -and [Math]::Abs([decimal] ($covered + 1) / $total - $rate) -lt 0.0001D)) {
        throw 'Ambiguous Cobertura branch coverage rate.'
    }
    return $covered
}

function Get-LineDetail($nodes) {
    $detail = @{ lines = @{ covered = 0L; total = 0L }; branches = @{ covered = 0L; total = 0L }; byNumber = @{} }
    foreach ($line in $nodes) {
        $number = Get-RawInteger $line.GetAttribute('number')
        $hits = Get-RawInteger $line.GetAttribute('hits')
        if ($number -le 0 -or $detail.byNumber.ContainsKey($number)) { throw 'Invalid or duplicate Cobertura coverage line.' }
        $branch = $line.GetAttribute('branch')
        $condition = $line.GetAttribute('condition-coverage')
        $branchCovered = $null
        $branchTotal = $null
        if ($branch -and $branch -notin @('true', 'false')) { throw 'Invalid Cobertura branch flag.' }
        if ($branch -eq 'true' -or $condition) {
            if ($branch -eq 'false' -or $condition -isnot [string] -or
                $condition -cnotmatch '^(\d+(\.\d+)?)% \((\d+)/(\d+)\)$') { throw 'Invalid Cobertura branch coverage detail.' }
            $percentage = $Matches[1]
            $branchCovered = Get-RawInteger $Matches[3]
            $branchTotal = Get-RawInteger $Matches[4]
            if ($branchTotal -le 0 -or $branchCovered -gt $branchTotal) { throw 'Invalid Cobertura branch coverage detail.' }
            $percentage = [decimal]::Parse($percentage, [Globalization.CultureInfo]::InvariantCulture)
            if ($percentage -gt 100 -or [Math]::Abs(100 * [decimal] $branchCovered / $branchTotal - $percentage) -gt 0.01D) {
                throw 'Invalid Cobertura branch coverage percentage.'
            }
            $detail.branches.covered += $branchCovered
            $detail.branches.total += $branchTotal
        }
        $detail.byNumber[$number] = @{ hits = $hits; branchCovered = $branchCovered; branchTotal = $branchTotal }
        $detail.lines.total++
        if ($hits -gt 0) { $detail.lines.covered++ }
    }
    return $detail
}

function Get-CoberturaDetail($report) {
    $detail = @{ lines = @{ covered = 0L; total = 0L }; branches = @{ covered = 0L; total = 0L } }
    foreach ($package in $report.coverage.packages.package) {
        $classes = @($package.SelectNodes('classes/class'))
        if (-not $classes.Count) { throw "Missing or invalid Cobertura coverage detail for $($package.name)." }
        $packageLines = 0L
        $packageBranchLines = 0L
        $packageBranches = 0L
        foreach ($class in $classes) {
            $methods = @($class.SelectNodes('methods/method'))
            $classLines = Get-LineDetail @($class.SelectNodes('lines/line'))
            $methodLines = @{}
            $methodComplexity = 0L
            $complexities = 0
            $methodBranches = @{ covered = 0L; total = 0L }
            foreach ($method in $methods) {
                $methodDetail = Get-LineDetail @($method.SelectNodes('lines/line'))
                foreach ($number in $methodDetail.byNumber.Keys) {
                    $line = $methodDetail.byNumber[$number]
                    if ($methodLines.ContainsKey($number)) {
                        $previous = $methodLines[$number]
                        if ($previous.hits -ne $line.hits -or $previous.branchCovered -ne $line.branchCovered -or
                            $previous.branchTotal -ne $line.branchTotal) { throw 'Inconsistent Cobertura method coverage lines.' }
                    } else { $methodLines[$number] = $line }
                }
                if ($method.HasAttribute('complexity')) {
                    $complexities++
                    $complexity = Get-RawInteger $method.GetAttribute('complexity')
                    $methodComplexity += $complexity
                    $branches = if ($complexity -gt 1) { $complexity } else { 0L }
                    if ($methodDetail.branches.total -gt $branches) { throw 'Inconsistent Cobertura method branch coverage detail.' }
                    $covered = $methodDetail.branches.covered
                    if ($branches -gt 0 -and $method.HasAttribute('branch-rate')) {
                        if ($methodDetail.branches.total -eq $branches) {
                            $null = Get-BranchCovered (Get-Rate $method.GetAttribute('branch-rate')) $branches $covered
                        } else {
                            $covered = Get-BranchCovered (Get-Rate $method.GetAttribute('branch-rate')) $branches
                        }
                    } elseif ($methodDetail.branches.total -ne $branches) {
                        throw 'Missing Cobertura method branch coverage detail.'
                    }
                    if ($covered -lt $methodDetail.branches.covered -or
                        $covered -gt $methodDetail.branches.covered + $branches - $methodDetail.branches.total) {
                        throw 'Inconsistent Cobertura method branch coverage detail.'
                    }
                    $methodBranches.covered += $covered
                    $methodBranches.total += $branches
                }
            }
            if ($complexities -and $complexities -ne $methods.Count) { throw 'Missing Cobertura method branch complexity.' }
            if ($classLines.lines.total) {
                $lineDetail = $classLines
                foreach ($number in $methodLines.Keys) {
                    $line = $methodLines[$number]
                    if (-not $classLines.byNumber.ContainsKey($number)) { throw 'Inconsistent Cobertura class coverage lines.' }
                    $classLine = $classLines.byNumber[$number]
                    if ($classLine.hits -ne $line.hits -or $classLine.branchCovered -ne $line.branchCovered -or
                        $classLine.branchTotal -ne $line.branchTotal) { throw 'Inconsistent Cobertura class coverage lines.' }
                }
                if ($methodLines.Count -and $classLines.byNumber.Count -ne $methodLines.Count) {
                    throw 'Inconsistent Cobertura class coverage lines.'
                }
            } else {
                $lineDetail = @{ lines = @{ covered = 0L; total = 0L }; branches = @{ covered = 0L; total = 0L } }
                foreach ($line in $methodLines.Values) {
                    $lineDetail.lines.total++
                    if ($line.hits -gt 0) { $lineDetail.lines.covered++ }
                    if ($null -ne $line.branchTotal) {
                        $lineDetail.branches.total += $line.branchTotal
                        $lineDetail.branches.covered += $line.branchCovered
                    }
                }
            }
            $packageLines += $lineDetail.lines.total
            $packageBranchLines += $lineDetail.branches.total
            $detail.lines.covered += $lineDetail.lines.covered
            $detail.lines.total += $lineDetail.lines.total

            $branches = $lineDetail.branches
            if ($complexities) {
                $branches = $methodBranches
                if ($class.HasAttribute('complexity')) {
                    $classComplexity = Get-RawInteger $class.GetAttribute('complexity')
                    $extra = $classComplexity - $methodComplexity
                    if ($extra -lt 0) { throw 'Inconsistent Cobertura class branch complexity.' }
                    if ($extra -gt 0) {
                        if (-not $class.HasAttribute('branch-rate')) { throw 'Missing Cobertura class branch coverage detail.' }
                        $classCovered = Get-BranchCovered (Get-Rate $class.GetAttribute('branch-rate')) ($branches.total + $extra)
                        $extraCovered = $classCovered - $branches.covered
                        if ($extraCovered -lt 0 -or $extraCovered -gt $extra) { throw 'Inconsistent Cobertura class branch coverage detail.' }
                        $branches.covered += $extraCovered
                        $branches.total += $extra
                    }
                }
            } elseif (-not $methods.Count -and -not $branches.total -and $class.HasAttribute('complexity') -and
                $class.HasAttribute('branch-rate')) {
                # Coverlet emits branch-only compiler-generated methods as a class with complexity and a rate.
                $branches.total = Get-RawInteger $class.GetAttribute('complexity')
                if ($branches.total -gt 1) { $branches.covered = Get-BranchCovered (Get-Rate $class.GetAttribute('branch-rate')) $branches.total }
                elseif ($branches.total -eq 1) { $branches.total = 0 }
            }
            if ($branches.total -gt 0 -and $class.HasAttribute('branch-rate')) {
                $null = Get-BranchCovered (Get-Rate $class.GetAttribute('branch-rate')) $branches.total $branches.covered
            }
            $packageBranches += $branches.total
            $detail.branches.covered += $branches.covered
            $detail.branches.total += $branches.total
        }
        if (-not $packageLines) { throw "Missing or invalid Cobertura coverage detail for $($package.name)." }
        if ($packageBranches -and -not $packageBranchLines) { throw "Missing or invalid Cobertura branch coverage detail for $($package.name)." }
    }
    return $detail
}

function Get-RunMetadata {
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_SERVER_URL -cne 'https://github.com' -or
        $env:GITHUB_REPOSITORY -cne 'Jamula/Travel' -or $env:GITHUB_RUN_ID -notmatch '^[1-9]\d*$' -or
        $env:GITHUB_RUN_ATTEMPT -notmatch '^[1-9]\d*$' -or -not $env:GITHUB_WORKFLOW -or
        -not $env:GITHUB_JOB -or -not $env:GITHUB_EVENT_NAME -or
        ($env:GITHUB_EVENT_NAME -cin @('push', 'workflow_dispatch') -and $env:GITHUB_SHA -cnotmatch '^[0-9a-fA-F]{64}$')) {
        throw 'Missing or stale GitHub Actions coverage provenance.'
    }
    $metadata = @{
        repository = $env:GITHUB_REPOSITORY; id = $env:GITHUB_RUN_ID; attempt = [long] $env:GITHUB_RUN_ATTEMPT
        workflow = $env:GITHUB_WORKFLOW; job = $env:GITHUB_JOB; event = $env:GITHUB_EVENT_NAME
        url = "$($env:GITHUB_SERVER_URL)/$($env:GITHUB_REPOSITORY)/actions/runs/$($env:GITHUB_RUN_ID)/attempts/$($env:GITHUB_RUN_ATTEMPT)"
    }
    if ($null -ne $env:GITHUB_SHA) { $metadata.eventSha = $env:GITHUB_SHA }
    return $metadata
}

function Test-RunMetadata($run) {
    if ($run -isnot [hashtable] -or $run.repository -cne 'Jamula/Travel' -or
        $run.id -isnot [string] -or $run.id -cnotmatch '^[1-9]\d*$' -or
        ($run.attempt -isnot [int] -and $run.attempt -isnot [long]) -or $run.attempt -le 0 -or
        $run.workflow -isnot [string] -or [string]::IsNullOrWhiteSpace($run.workflow) -or
        $run.job -isnot [string] -or [string]::IsNullOrWhiteSpace($run.job) -or
        $run.event -isnot [string] -or [string]::IsNullOrWhiteSpace($run.event) -or
        $run.url -cne "https://github.com/Jamula/Travel/actions/runs/$($run.id)/attempts/$($run.attempt)") {
        throw 'Missing or stale GitHub Actions coverage provenance.'
    }
    if ($null -ne $run.eventSha -and ($run.eventSha -isnot [string] -or $run.eventSha -cnotmatch '^[0-9a-fA-F]{64}$')) {
        throw 'Missing or stale GitHub Actions coverage provenance.'
    }
    if ($run.event -cin @('push', 'workflow_dispatch') -and
        ($run.eventSha -isnot [string] -or $run.eventSha.ToLowerInvariant() -cne $data.commitOid.ToLowerInvariant())) {
        throw 'Missing or stale GitHub Actions coverage provenance.'
    }
}

function Test-ExpectedRun($expected) {
    $fields = @('repository', 'id', 'attempt', 'workflow', 'job', 'event', 'eventSha', 'url')
    if ($expected -isnot [hashtable] -or $expected.Count -eq 0 -or
        @($expected.Keys | Where-Object { $_ -notin $fields }).Count) {
        throw 'Missing or invalid expected GitHub Actions coverage provenance.'
    }
    foreach ($key in $expected.Keys) {
        if ($key -eq 'attempt') {
            if (($expected[$key] -isnot [int] -and $expected[$key] -isnot [long]) -or $expected[$key] -ne $data.run[$key]) {
                throw 'Missing or stale GitHub Actions coverage provenance.'
            }
        } elseif ($key -eq 'eventSha') {
            if ($expected[$key] -isnot [string] -or $expected[$key] -cnotmatch '^[0-9a-fA-F]{64}$' -or
                $data.run[$key] -isnot [string] -or $expected[$key].ToLowerInvariant() -cne $data.run[$key].ToLowerInvariant()) {
                throw 'Missing or stale GitHub Actions coverage provenance.'
            }
        } elseif ($expected[$key] -isnot [string] -or $expected[$key] -cne $data.run[$key]) {
            throw 'Missing or stale GitHub Actions coverage provenance.'
        }
    }
}

if ($CurrentRun -and $PSBoundParameters.ContainsKey('ExpectedRun')) { throw 'Use either ExpectedRun or CurrentRun, not both.' }
if ($data.classification -cne 'HOSTED_SYNTHETIC_NOT_LIVE' -and $data.classification -cne 'LOCAL_SYNTHETIC_NOT_LIVE' -and
    ($data.schemaVersion -eq 2 -or $data.classification)) {
    throw 'Missing or invalid coverage classification.'
}
if ($data.classification -ceq 'LOCAL_SYNTHETIC_NOT_LIVE' -and $null -ne $data.run) {
    throw 'Missing or stale GitHub Actions coverage provenance.'
}
if ($data.classification -ceq 'HOSTED_SYNTHETIC_NOT_LIVE' -or $null -ne $data.run) {
    Test-RunMetadata $data.run
}
if ($CurrentRun -or $PSBoundParameters.ContainsKey('ExpectedRun')) {
    if ($data.classification -ceq 'LOCAL_SYNTHETIC_NOT_LIVE' -or $null -eq $data.run) {
        throw 'Missing or stale GitHub Actions coverage provenance.'
    }
    if ($CurrentRun) { Test-ExpectedRun (Get-RunMetadata) }
    else {
        if ([string]::IsNullOrWhiteSpace($ExpectedRun)) { throw 'Missing or invalid expected GitHub Actions coverage provenance.' }
        try {
            $expected = if ($ExpectedRun.TrimStart().StartsWith('{')) { $ExpectedRun | ConvertFrom-Json -AsHashtable }
            else { Get-Content -Raw -LiteralPath $ExpectedRun | ConvertFrom-Json -AsHashtable }
        } catch { throw "Invalid expected GitHub Actions coverage provenance: $($_.Exception.Message)" }
        Test-ExpectedRun $expected
    }
}

$below = foreach ($metric in 'lines', 'branches') {
    if ($data[$metric] -isnot [hashtable]) { throw "Missing or invalid $metric coverage counts." }
    try {
        $covered = Get-Integer $data[$metric].covered
        $total = Get-Integer $data[$metric].total
        if ($total -le 0 -or $covered -lt 0 -or $covered -gt $total) { throw 'Out-of-range coverage count.' }
    } catch {
        throw "Missing or invalid $metric coverage counts."
    }
    try {
        $rawCovered = Get-RawInteger $report.coverage.GetAttribute("$metric-covered")
        $rawTotal = Get-RawInteger $report.coverage.GetAttribute("$metric-valid")
    } catch {
        throw "Missing or invalid Cobertura $metric coverage counts."
    }
    if ($covered -ne $rawCovered -or $total -ne $rawTotal) {
        throw "Stale $metric coverage counts: receipt does not match Cobertura."
    }
    $percent = '{0:F2}' -f (100 * [decimal] $covered / $total)
    Write-Host "${metric}: $covered/$total ($percent%)"
    if (100 * [decimal] $covered -lt $floors[$metric] * [decimal] $total) { $metric }
}
try { $detail = Get-CoberturaDetail $report }
catch { throw "Missing or invalid Cobertura coverage detail: $($_.Exception.Message)" }
foreach ($metric in 'lines', 'branches') {
    if ($detail[$metric].covered -ne $data[$metric].covered -or $detail[$metric].total -ne $data[$metric].total) {
        throw "Stale Cobertura $metric coverage detail: does not match report totals."
    }
}
if ($below) {
    throw "Coverage below 95% for $($below -join ' and ')."
}
