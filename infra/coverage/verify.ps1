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

function Get-RunMetadata {
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_SERVER_URL -cne 'https://github.com' -or
        $env:GITHUB_REPOSITORY -cne 'Jamula/Travel' -or $env:GITHUB_RUN_ID -notmatch '^[1-9]\d*$' -or
        $env:GITHUB_RUN_ATTEMPT -notmatch '^[1-9]\d*$' -or -not $env:GITHUB_WORKFLOW -or
        -not $env:GITHUB_JOB -or -not $env:GITHUB_EVENT_NAME) {
        throw 'Missing or stale GitHub Actions coverage provenance.'
    }
    $metadata = @{
        repository = $env:GITHUB_REPOSITORY; id = $env:GITHUB_RUN_ID; attempt = [long] $env:GITHUB_RUN_ATTEMPT
        workflow = $env:GITHUB_WORKFLOW; job = $env:GITHUB_JOB; event = $env:GITHUB_EVENT_NAME
        url = "$($env:GITHUB_SERVER_URL)/$($env:GITHUB_REPOSITORY)/actions/runs/$($env:GITHUB_RUN_ID)/attempts/$($env:GITHUB_RUN_ATTEMPT)"
    }
    if ($env:GITHUB_SHA) { $metadata.eventSha = $env:GITHUB_SHA }
    return $metadata
}

function Test-RunMetadata($run) {
    if ($run -isnot [hashtable] -or $run.repository -cne 'Jamula/Travel' -or
        $run.id -isnot [string] -or $run.id -cnotmatch '^[1-9]\d*$' -or
        ($run.attempt -isnot [int] -and $run.attempt -isnot [long]) -or $run.attempt -le 0 -or
        $run.workflow -isnot [string] -or [string]::IsNullOrWhiteSpace($run.workflow) -or
        $run.job -isnot [string] -or [string]::IsNullOrWhiteSpace($run.job) -or
        $run.event -isnot [string] -or [string]::IsNullOrWhiteSpace($run.event) -or
        $run.url -cne "https://github.com/Jamula/Travel/actions/runs/$($run.id)/attempts/$($run.attempt)" -or
        ($run.eventSha -and ($run.eventSha -isnot [string] -or $run.eventSha -cnotmatch '^[0-9a-fA-F]{64}$'))) {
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

if ($CurrentRun -and $ExpectedRun) { throw 'Use either ExpectedRun or CurrentRun, not both.' }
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
if ($CurrentRun -or $ExpectedRun) {
    if ($data.classification -ceq 'LOCAL_SYNTHETIC_NOT_LIVE' -or $null -eq $data.run) {
        throw 'Missing or stale GitHub Actions coverage provenance.'
    }
    if ($CurrentRun) { Test-ExpectedRun (Get-RunMetadata) }
    else {
        try {
            $expected = if ($ExpectedRun.TrimStart().StartsWith('{')) { $ExpectedRun | ConvertFrom-Json -AsHashtable }
            else { Get-Content -Raw -LiteralPath $ExpectedRun | ConvertFrom-Json -AsHashtable }
        } catch { throw "Invalid expected GitHub Actions coverage provenance: $($_.Exception.Message)" }
        Test-ExpectedRun $expected
    }
}

function Get-RawInteger($value) {
    $parsed = 0L
    if ($value -is [string] -and $value -cmatch '^\d+$' -and [long]::TryParse($value, [ref] $parsed)) { return $parsed }
    throw 'Expected integer Cobertura coverage count.'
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
if ($below) {
    throw "Coverage below 95% for $($below -join ' and ')."
}
