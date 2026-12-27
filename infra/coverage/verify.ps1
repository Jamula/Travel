#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $Receipt,
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string] $ExpectedCommit,
    [string] $ExpectedProducerRun,
    [string] $ExpectedProducerAttempt,
    [string] $ExpectedProducerJob,
    [switch] $CurrentProducer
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
if ($CurrentProducer -or $ExpectedProducerRun -or $ExpectedProducerAttempt -or $ExpectedProducerJob) {
    if (($ExpectedProducerRun -and $ExpectedProducerRun -notmatch '^[1-9][0-9]*$') -or
        ($ExpectedProducerAttempt -and $ExpectedProducerAttempt -notmatch '^[1-9][0-9]*$') -or
        ($ExpectedProducerJob -and $ExpectedProducerJob -notmatch '^[A-Za-z0-9_.-]+$')) {
        throw 'Invalid expected GitHub Actions coverage producer.'
    }
    if ($CurrentProducer -and ($env:GITHUB_REPOSITORY -cne 'Jamula/Travel' -or
        $env:GITHUB_RUN_ID -notmatch '^[1-9][0-9]*$' -or $env:GITHUB_RUN_ATTEMPT -notmatch '^[1-9][0-9]*$' -or
        $env:GITHUB_JOB -notmatch '^[A-Za-z0-9_.-]+$')) {
        throw 'Missing current GitHub Actions coverage producer identity.'
    }
    $runId = $ExpectedProducerRun
    $attempt = $ExpectedProducerAttempt
    $job = $ExpectedProducerJob
    if ($CurrentProducer) {
        if ($data.run.id -cne $env:GITHUB_RUN_ID -or $data.run.attempt -ne $env:GITHUB_RUN_ATTEMPT -or $data.run.job -cne $env:GITHUB_JOB)
            { throw 'Missing or stale GitHub Actions coverage provenance.' }
    }
    if ($runId -and $data.run.id -cne $runId) { throw 'Missing or stale GitHub Actions coverage provenance.' }
    if ($attempt -and $data.run.attempt -ne $attempt) { throw 'Missing or stale GitHub Actions coverage provenance.' }
    if ($job -and $data.run.job -cne $job) { throw 'Missing or stale GitHub Actions coverage provenance.' }
    if ($data.run -isnot [hashtable] -or $data.run.repository -cne 'Jamula/Travel' -or
        $data.run.workflow -isnot [string] -or -not $data.run.workflow -or
        $data.run.job -isnot [string] -or -not $data.run.job -or $data.run.id -isnot [string] -or $data.run.id -notmatch '^[1-9][0-9]*$' -or
        ($data.run.attempt -isnot [int] -and $data.run.attempt -isnot [long]) -or $data.run.attempt -lt 1 -or
        $data.run.event -isnot [string] -or -not $data.run.event -or
        $data.run.url -cne "https://github.com/Jamula/Travel/actions/runs/$($data.run.id)/attempts/$($data.run.attempt)") {
        throw 'Missing or stale GitHub Actions coverage provenance.'
    }
}
elseif ($data.ContainsKey('run') -and $null -ne $data.run -and
    ($data.run -isnot [hashtable] -or $data.run.repository -cne 'Jamula/Travel' -or
    $data.run.id -isnot [string] -or $data.run.id -notmatch '^[1-9][0-9]*$' -or
    ($data.run.attempt -isnot [int] -and $data.run.attempt -isnot [long]) -or $data.run.attempt -lt 1 -or
    $data.run.workflow -isnot [string] -or -not $data.run.workflow -or $data.run.job -isnot [string] -or -not $data.run.job -or
    $data.run.event -isnot [string] -or -not $data.run.event -or
    $data.run.url -cne "https://github.com/Jamula/Travel/actions/runs/$($data.run.id)/attempts/$($data.run.attempt)")) {
    throw 'Missing or stale GitHub Actions coverage provenance.'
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
