#Requires -Version 7.0
param([string] $Report)

$ErrorActionPreference = 'Stop'
$dir = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "travel-coverage-test-$([guid]::NewGuid())")
$receipt = Join-Path $dir.FullName 'coverage-receipt.json'
$raw = Join-Path $dir.FullName 'fixture.cobertura.xml'
$head = 'a' * 64
$results = [Collections.Generic.List[object]]::new()
$hosted = [ordered]@{
    GITHUB_ACTIONS = 'true'
    GITHUB_SERVER_URL = 'https://github.com'
    GITHUB_REPOSITORY = 'Jamula/Travel'
    GITHUB_RUN_ID = '123'
    GITHUB_RUN_ATTEMPT = '1'
    GITHUB_WORKFLOW = 'M01 checks'
    GITHUB_JOB = 'coverage'
    GITHUB_EVENT_NAME = 'pull_request'
    GITHUB_SHA = $head
}
$expectedRun = Join-Path $dir.FullName 'expected-run.json'
$original = @{}
foreach ($key in $hosted.Keys) {
    $original[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
    [Environment]::SetEnvironmentVariable($key, $hosted[$key], 'Process')
}

function New-Fixture($lines = 9500, $branches = 9500, $commit = $head, $total = 10000) {
    if (Test-Path -LiteralPath $receipt) { Remove-Item -LiteralPath $receipt }
    if (Test-Path -LiteralPath $raw) { Remove-Item -LiteralPath $raw }
    $xml = @"
<coverage lines-covered="$lines" lines-valid="$total" branches-covered="$branches" branches-valid="$total">
  <packages><package name="Travel.Api"/><package name="Travel.Azure"/><package name="Travel.Web"/></packages>
</coverage>
"@
    Set-Content -LiteralPath $raw -Value $xml
    $data = @{
        schemaVersion = 2
        repository = 'Jamula/Travel'
        commitOid = $commit
        classification = 'HOSTED_SYNTHETIC_NOT_LIVE'
        configuration = 'Release'
        producer = @{ tool = 'coverlet.console'; version = '6.0.4'; dotnetSdk = '10.0.405' }
        run = @{
            repository = $hosted.GITHUB_REPOSITORY
            id = $hosted.GITHUB_RUN_ID
            attempt = [int] $hosted.GITHUB_RUN_ATTEMPT
            workflow = $hosted.GITHUB_WORKFLOW
            job = $hosted.GITHUB_JOB
            event = $hosted.GITHUB_EVENT_NAME
            eventSha = $hosted.GITHUB_SHA
            url = "$($hosted.GITHUB_SERVER_URL)/$($hosted.GITHUB_REPOSITORY)/actions/runs/$($hosted.GITHUB_RUN_ID)/attempts/$($hosted.GITHUB_RUN_ATTEMPT)"
        }
        floorPercent = 95
        floors = @{ lines = 95; branches = 95 }
        assemblies = @('Travel.Web', 'Travel.Api', 'Travel.Azure')
        cobertura = 'fixture.cobertura.xml'
        coberturaSha256 = (Get-FileHash -LiteralPath $raw -Algorithm SHA256).Hash.ToLowerInvariant()
        lines = @{ covered = $lines; total = $total }
        branches = @{ covered = $branches; total = $total }
    }
    $data
}

function Write-Fixture($data) {
    $data | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $receipt
}

function Test-Receipt($name, $data, $expectedError, [switch] $BareReceipt, [string] $ExpectedRun, [switch] $CurrentRun) {
    if ($null -ne $data) { Write-Fixture $data }
    $failure = $null
    if ($BareReceipt) { Push-Location $dir.FullName }
    try {
        $path = if ($BareReceipt) { Split-Path -Leaf $receipt } else { $receipt }
        $options = @{ Receipt = $path; ExpectedCommit = $head }
        if ($ExpectedRun) { $options.ExpectedRun = $ExpectedRun }
        if ($CurrentRun) { $options.CurrentRun = $true }
        & "$PSScriptRoot/verify.ps1" @options
    }
    catch { $failure = $_.Exception.Message }
    finally { if ($BareReceipt) { Pop-Location } }
    $results.Add([ordered]@{
        name = $name
        expectedOutcome = if ($expectedError) { 'fail' } else { 'pass' }
        expectedError = $expectedError
        actualOutcome = if ($failure) { 'fail' } else { 'pass' }
        actualError = $failure
        passed = $failure -ceq $expectedError
    })
    if ($failure -cne $expectedError) {
        throw "${name}: expected [$expectedError], got [$failure]."
    }
}

try {
    Test-Receipt 'missing-receipt-fails' $null 'Missing coverage receipt.'
    Test-Receipt 'exact-floors-pass' (New-Fixture) $null
    Test-Receipt 'bare-relative-receipt-passes' (New-Fixture) $null -BareReceipt
    Test-Receipt 'line-below-floor-fails-independently' (New-Fixture 9499 9500) 'Coverage below 95% for lines.'
    Test-Receipt 'branch-below-floor-fails-independently' (New-Fixture 9500 9499) 'Coverage below 95% for branches.'
    Test-Receipt 'both-below-floor-fail' (New-Fixture 9499 9499) 'Coverage below 95% for lines and branches.'
    Test-Receipt 'unrounded-line-below-floor-fails' (New-Fixture 94999 95000 $head 100000) 'Coverage below 95% for lines.'
    Test-Receipt 'unrounded-branch-below-floor-fails' (New-Fixture 95000 94999 $head 100000) 'Coverage below 95% for branches.'
    $data = New-Fixture
    $data.branches.covered = $null
    Test-Receipt 'missing-branch-count-fails' $data 'Missing or invalid branches coverage counts.'
    $data = New-Fixture
    $data.lines.total = 0
    Test-Receipt 'zero-line-total-fails' $data 'Missing or invalid lines coverage counts.'
    $data = New-Fixture
    $data.branches.covered = 10001
    Test-Receipt 'branch-count-above-total-fails' $data 'Missing or invalid branches coverage counts.'
    $data = New-Fixture
    $data.lines.covered = '9500'
    Test-Receipt 'non-integer-line-count-fails' $data 'Missing or invalid lines coverage counts.'
    $stale = 'b' * 64
    Test-Receipt 'stale-receipt-fails' (New-Fixture 9500 9500 $stale) "Stale coverage receipt: expected $head, got $stale."
    $data = New-Fixture
    $data.commitOid = 'invalid'
    Test-Receipt 'invalid-commit-fails' $data 'Missing or invalid coverage commit OID.'
    $data = New-Fixture
    $data.floors.lines = 94
    Test-Receipt 'weakened-line-floor-fails' $data 'Invalid Travel coverage floors: expected 95% for lines and branches.'
    $data = New-Fixture
    $data.floors.branches = 96
    Test-Receipt 'changed-branch-floor-fails' $data 'Invalid Travel coverage floors: expected 95% for lines and branches.'
    $data = New-Fixture
    $data.floors.Remove('branches')
    Test-Receipt 'missing-branch-floor-fails' $data 'Invalid Travel coverage floors: expected 95% for lines and branches.'
    $data = New-Fixture
    $data.producer.tool = 'unknown'
    Test-Receipt 'invalid-producer-fails' $data 'Missing or invalid coverage producer.'
    $data = New-Fixture
    $data.Remove('run')
    Test-Receipt 'missing-hosted-provenance-fails' $data 'Missing or stale GitHub Actions coverage provenance.'
    $data = New-Fixture
    $data.run.id = '124'
    Test-Receipt 'invalid-hosted-url-fails' $data 'Missing or stale GitHub Actions coverage provenance.'
    $data = New-Fixture
    $data.run.id = '124'
    $data.run.url = 'https://github.com/Jamula/Travel/actions/runs/124/attempts/1'
    Test-Receipt 'other-valid-hosted-run-passes-offline' $data $null
    $data = New-Fixture
    $data.run.attempt = '1'
    Test-Receipt 'non-integer-hosted-attempt-fails' $data 'Missing or stale GitHub Actions coverage provenance.'
    $data = New-Fixture
    $data.run.repository = 'other/Travel'
    Test-Receipt 'invalid-hosted-repository-fails' $data 'Missing or stale GitHub Actions coverage provenance.'
    $data = New-Fixture
    $data.run.eventSha = 'invalid'
    Test-Receipt 'invalid-hosted-event-sha-fails' $data 'Missing or stale GitHub Actions coverage provenance.'
    $data = New-Fixture
    $data.run.workflow = ''
    Test-Receipt 'empty-hosted-workflow-fails' $data 'Missing or stale GitHub Actions coverage provenance.'
    $data = New-Fixture
    $data.classification = 'LOCAL_SYNTHETIC_NOT_LIVE'
    $data.Remove('run')
    Test-Receipt 'local-receipt-without-provenance-passes' $data $null
    $data = New-Fixture
    $data.classification = 'LOCAL_SYNTHETIC_NOT_LIVE'
    Test-Receipt 'local-receipt-with-hosted-provenance-fails' $data 'Missing or stale GitHub Actions coverage provenance.'
    $data = New-Fixture
    $data.classification = 'OTHER'
    Test-Receipt 'invalid-classification-fails' $data 'Missing or invalid coverage classification.'
    $data = New-Fixture
    Test-Receipt 'explicit-matching-run-passes' $data $null -ExpectedRun '{"id":"123","attempt":1,"job":"coverage"}'
    $data = New-Fixture
    @{ id = '123'; attempt = 1 } | ConvertTo-Json | Set-Content -LiteralPath $expectedRun
    Test-Receipt 'explicit-matching-run-file-passes' $data $null -ExpectedRun $expectedRun
    $data = New-Fixture
    Test-Receipt 'explicit-different-run-fails' $data 'Missing or stale GitHub Actions coverage provenance.' -ExpectedRun '{"id":"124"}'
    $data = New-Fixture
    Test-Receipt 'explicit-unknown-field-fails' $data 'Missing or invalid expected GitHub Actions coverage provenance.' -ExpectedRun '{"unknown":"123"}'
    $data = New-Fixture
    Test-Receipt 'explicit-empty-run-fails' $data 'Missing or invalid expected GitHub Actions coverage provenance.' -ExpectedRun '{}'
    $data = New-Fixture
    Test-Receipt 'producer-current-run-passes' $data $null -CurrentRun
    $data = New-Fixture
    $data.run.id = '124'
    $data.run.url = 'https://github.com/Jamula/Travel/actions/runs/124/attempts/1'
    Test-Receipt 'producer-different-current-run-fails' $data 'Missing or stale GitHub Actions coverage provenance.' -CurrentRun
    $data = New-Fixture
    $originalId = $env:GITHUB_RUN_ID
    try {
        $env:GITHUB_RUN_ID = '124'
        $data.run.id = '124'
        $data.run.url = 'https://github.com/Jamula/Travel/actions/runs/124/attempts/1'
        Test-Receipt 'valid-hosted-run-passes-in-different-actions-job' $data $null
        $data = New-Fixture
        Test-Receipt 'previous-hosted-run-passes-in-different-actions-job' $data $null
    } finally { $env:GITHUB_RUN_ID = $originalId }
    $data = New-Fixture
    $data.run.eventSha = $head
    Test-Receipt 'explicit-event-sha-passes' $data $null -ExpectedRun "{`"eventSha`":`"$head`"}"
    $originalActions = $env:GITHUB_ACTIONS
    try {
        $env:GITHUB_ACTIONS = $null
        $data = New-Fixture
        Test-Receipt 'hosted-receipt-passes-offline' $data $null
        $data = New-Fixture
        $data.Remove('run')
        Test-Receipt 'missing-hosted-provenance-fails-offline' $data 'Missing or stale GitHub Actions coverage provenance.'
        $data = New-Fixture
        Test-Receipt 'explicit-hosted-run-passes-offline' $data $null -ExpectedRun '{"id":"123"}'
    } finally { $env:GITHUB_ACTIONS = $originalActions }
    $data = New-Fixture
    Remove-Item -LiteralPath $raw
    Test-Receipt 'missing-cobertura-fails' $data 'Missing Cobertura coverage report.'
    $data = New-Fixture
    $data.cobertura = '../fixture.cobertura.xml'
    Test-Receipt 'unsafe-cobertura-path-fails' $data 'Missing or invalid Cobertura report filename.'
    $data = New-Fixture
    $data.coberturaSha256 = $null
    Test-Receipt 'missing-cobertura-hash-fails' $data 'Missing or invalid Cobertura coverage report SHA-256.'
    $data = New-Fixture
    Add-Content -LiteralPath $raw ' '
    Test-Receipt 'stale-cobertura-fails' $data 'Stale Cobertura coverage report: SHA-256 does not match the receipt.'
    $data = New-Fixture
    $data.branches.covered = 9499
    Test-Receipt 'receipt-raw-count-mismatch-fails' $data 'Stale branches coverage counts: receipt does not match Cobertura.'
    $data = New-Fixture
    $data.assemblies = @('Travel.Api', 'Travel.Web')
    Test-Receipt 'missing-receipt-assembly-fails' $data 'Missing or invalid Travel coverage assemblies.'
    $data = New-Fixture
    Set-Content -LiteralPath $raw '<coverage><packages><package name="Travel.Api"/></packages></coverage>'
    $data.coberturaSha256 = (Get-FileHash -LiteralPath $raw -Algorithm SHA256).Hash.ToLowerInvariant()
    Test-Receipt 'missing-cobertura-assembly-fails' $data 'Missing or invalid Cobertura coverage assemblies.'
    $data = New-Fixture
    Set-Content -LiteralPath $raw '<coverage lines-covered="9500" lines-valid="10000"><packages><package name="Travel.Api"/><package name="Travel.Azure"/><package name="Travel.Web"/></packages></coverage>'
    $data.coberturaSha256 = (Get-FileHash -LiteralPath $raw -Algorithm SHA256).Hash.ToLowerInvariant()
    Test-Receipt 'missing-cobertura-branch-count-fails' $data 'Missing or invalid Cobertura branches coverage counts.'
    $data = New-Fixture
    $data.schemaVersion = 1
    $data.Remove('floors')
    Test-Receipt 'legacy-hashed-receipt-passes' $data $null
} finally {
    foreach ($key in $original.Keys) { [Environment]::SetEnvironmentVariable($key, $original[$key], 'Process') }
    if (Test-Path -LiteralPath $expectedRun) { Remove-Item -LiteralPath $expectedRun }
    if ($Report) {
        [ordered]@{
            schemaVersion = 1
            expectedCommit = $head
            passed = @($results | Where-Object passed -eq $true).Count
            total = $results.Count
            cases = $results.ToArray()
        } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Report -Encoding utf8
    }
    if (Test-Path -LiteralPath $receipt) { Remove-Item -LiteralPath $receipt }
    if (Test-Path -LiteralPath $raw) { Remove-Item -LiteralPath $raw }
    Remove-Item -LiteralPath $dir.FullName
}
