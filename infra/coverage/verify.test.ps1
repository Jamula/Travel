#Requires -Version 7.0
param([string] $Report)

$ErrorActionPreference = 'Stop'
$dir = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "travel-coverage-test-$([guid]::NewGuid())")
$receipt = Join-Path $dir.FullName 'coverage-receipt.json'
$raw = Join-Path $dir.FullName 'fixture.cobertura.xml'
$coverlet = Join-Path $dir.FullName 'fixture.json'
$head = 'a' * 64
$results = [Collections.Generic.List[object]]::new()
$fixtureKey = $null
$fixtureHash = $null
$fixtureCoverletKey = $null
$fixtureCoverletHash = $null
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

function Set-FixtureTrx($project, [string[]] $outcomes, $summary = '<ResultSummary outcome="Completed"><Counters total="2" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary>') {
    $path = Join-Path $dir.FullName "$project.trx"
    $nodes = -join ($outcomes | ForEach-Object { "<UnitTestResult outcome=`"$_`" />" })
    Set-Content -LiteralPath $path "<TestRun xmlns=`"http://microsoft.com/schemas/VisualStudio/TeamTest/2010`"><Results>$nodes</Results>$summary</TestRun>"
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function New-Fixture($lines = 950, $branches = 950, $commit = $head, $total = 1000) {
    if (Test-Path -LiteralPath $receipt) { Remove-Item -LiteralPath $receipt }
    $key = "$lines/$branches/$total"
    $hash = if (Test-Path -LiteralPath $raw) { (Get-FileHash -LiteralPath $raw -Algorithm SHA256).Hash }
    if ($key -cne $script:fixtureKey -or $hash -cne $script:fixtureHash) {
        $xml = New-Cobertura $lines $branches $total
        Set-Content -LiteralPath $raw -Value $xml
        $script:fixtureKey = $key
        $script:fixtureHash = (Get-FileHash -LiteralPath $raw -Algorithm SHA256).Hash
    }
    $coverletHash = if (Test-Path -LiteralPath $coverlet) { (Get-FileHash -LiteralPath $coverlet -Algorithm SHA256).Hash }
    if ($key -cne $script:fixtureCoverletKey -or $coverletHash -cne $script:fixtureCoverletHash) {
        $json = New-Coverlet (Get-Cobertura)
        $json | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $coverlet
        $script:fixtureCoverletKey = $key
        $script:fixtureCoverletHash = (Get-FileHash -LiteralPath $coverlet -Algorithm SHA256).Hash
    }
    $tests = @{}
    foreach ($project in 'Travel.Api.Tests', 'Travel.Web.Tests', 'Travel.Azure.Tests') {
        $tests[$project] = @{ passed = 1; skipped = 1; trxSha256 = Set-FixtureTrx $project 'Passed', 'NotExecuted' }
    }
    $data = @{
        tests = $tests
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
        coberturaSha256 = $script:fixtureHash.ToLowerInvariant()
        coverlet = 'fixture.json'
        coverletSha256 = $script:fixtureCoverletHash.ToLowerInvariant()
        assemblyBranches = Get-FixtureAssemblyBranches (Get-Coverlet)
        lines = @{ covered = $lines; total = $total }
        branches = @{ covered = $branches; total = $total }
    }
    $data
}

function New-Cobertura($coveredLines, $coveredBranches, $total) {
    $xml = [Text.StringBuilder]::new()
    $null = $xml.AppendLine("<coverage lines-covered=`"$coveredLines`" lines-valid=`"$total`" branches-covered=`"$coveredBranches`" branches-valid=`"$total`">")
    $null = $xml.AppendLine('<packages>')
    $names = @('Travel.Api', 'Travel.Azure', 'Travel.Web')
    $remainingLines = $coveredLines
    $remainingBranches = $coveredBranches
    $remainingTotal = $total
    foreach ($name in $names) {
        $packageTotal = [int] [Math]::Ceiling($remainingTotal / ($names.Count - [array]::IndexOf($names, $name)))
        $packageLines = [Math]::Min($remainingLines, $packageTotal)
        $packageBranches = [Math]::Min($remainingBranches, $packageTotal)
        $remainingLines -= $packageLines
        $remainingBranches -= $packageBranches
        $remainingTotal -= $packageTotal
        $rate = Get-FixtureRate $packageBranches $packageTotal
        $lineRate = Get-FixtureRate $packageLines $packageTotal
        $complexity = [Math]::Max(1, $packageTotal)
        $null = $xml.AppendLine("<package name=`"$name`" line-rate=`"$lineRate`" branch-rate=`"$rate`" complexity=`"$complexity`"><classes>")
        $null = $xml.AppendLine("<class name=`"$name.Fixture`" filename=`"$name/Fixture.cs`" line-rate=`"$lineRate`" branch-rate=`"$rate`" complexity=`"$complexity`"><methods>")
        $null = $xml.AppendLine("<method name=`"Fixture`" signature=`"()`" line-rate=`"$lineRate`" branch-rate=`"$rate`" complexity=`"$complexity`"><lines>")
        $lineXml = [Text.StringBuilder]::new()
        $branchCount = 0
        for ($line = 1; $line -le $packageTotal; $line++) {
            $hits = if ($line -le $packageLines) { 1 } else { 0 }
            $branch = ''
            $conditions = ''
            if ($branchCount -lt $packageTotal -and $line -le [Math]::Ceiling($packageTotal / 2)) {
                $branchTotal = [Math]::Min(2, $packageTotal - $branchCount)
                $branchCovered = [Math]::Min($branchTotal, [Math]::Max(0, $packageBranches - $branchCount))
                $percent = ([decimal] $branchCovered * 100 / $branchTotal).ToString('0.##', [Globalization.CultureInfo]::InvariantCulture)
                $branch = " branch=`"True`" condition-coverage=`"$percent% ($branchCovered/$branchTotal)`""
                $conditions = "<conditions><condition number=`"1`" type=`"jump`" coverage=`"$percent%`"/></conditions>"
                $branchCount += $branchTotal
            } else { $branch = ' branch="False"' }
            $end = if ($conditions) { ">$conditions</line>" } else { '/>' }
            $null = $lineXml.AppendLine("<line number=`"$line`" hits=`"$hits`"$branch$end")
        }
        $null = $xml.Append($lineXml.ToString())
        $null = $xml.AppendLine('</lines></method></methods><lines>')
        $null = $xml.Append($lineXml.ToString())
        $null = $xml.AppendLine('</lines></class></classes></package>')
    }
    $null = $xml.AppendLine('</packages></coverage>')
    $xml.ToString()
}

function Get-FixtureRate($covered, $total) {
    if (-not $total) { return '1' }
    (([Math]::Floor(([double] $covered / [double] $total) * 10000) / 100) / 100).ToString('G17', [Globalization.CultureInfo]::InvariantCulture)
}

function Set-Cobertura($data, $xml) {
    $xml.Save($raw)
    $data.coberturaSha256 = (Get-FileHash -LiteralPath $raw -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-Cobertura {
    [xml] $xml = Get-Content -Raw -LiteralPath $raw
    return $xml
}

function New-Coverlet($xml) {
    $modules = @{}
    foreach ($package in $xml.coverage.packages.package) {
        $document = @{}
        foreach ($class in $package.SelectNodes('classes/class')) {
            $methods = @{}
            foreach ($method in $class.SelectNodes('methods/method')) {
                $lines = @{}
                $branches = [Collections.Generic.List[object]]::new()
                foreach ($line in $method.SelectNodes('lines/line')) {
                    $lines[$line.GetAttribute('number')] = [int] $line.GetAttribute('hits')
                    $condition = $line.GetAttribute('condition-coverage')
                    if ($condition -cmatch '^\d+(\.\d+)?% \((\d+)/(\d+)\)$') {
                        $covered = [int] $Matches[2]
                        $total = [int] $Matches[3]
                        for ($i = 0; $i -lt $total; $i++) {
                            $branches.Add(@{ Line = [int] $line.GetAttribute('number'); Offset = 1; EndOffset = 2; Path = $i; Ordinal = $i; Hits = if ($i -lt $covered) { 1 } else { 0 } })
                        }
                    }
                }
                $signature = $method.GetAttribute('signature')
                if (-not $signature) { $signature = '()' }
                $methods["System.Void $($class.GetAttribute('name'))::$($method.GetAttribute('name'))$signature"] = @{ Lines = $lines; Branches = $branches.ToArray() }
            }
            $document[$class.GetAttribute('name')] = $methods
        }
        $modules["$($package.name).dll"] = @{ "$($package.name)/Fixture.cs" = $document }
    }
    return $modules
}

function Get-Coverlet {
    Get-Content -Raw -LiteralPath $coverlet | ConvertFrom-Json -AsHashtable
}

function Get-FixtureMethod($json, $assembly) {
    $document = $json["$assembly.dll"].Values | Select-Object -First 1
    $class = $document.Values | Select-Object -First 1
    $class.Values | Select-Object -First 1
}

function Set-Coverlet($data, $json) {
    $json | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $coverlet
    $data.coverletSha256 = (Get-FileHash -LiteralPath $coverlet -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-FixtureAssemblyBranches($json) {
    $counts = @{}
    foreach ($module in $json.Keys) {
        $count = @{ covered = 0; total = 0 }
        foreach ($document in $json[$module].Values) {
            foreach ($class in $document.Values) {
                foreach ($method in $class.Values) {
                    foreach ($branch in $method.Branches) {
                        $count.total++
                        if ($branch.Hits -gt 0) { $count.covered++ }
                    }
                }
            }
        }
        $counts[$module -replace '\.dll$', ''] = $count
    }
    return $counts
}

function Set-FixtureInSignature($data, $signature = 'OpenTelemetry.Batch`1<System.Diagnostics.Activity>& modreq(System.Runtime.InteropServices.InAttribute)') {
    $xml = Get-Cobertura
    $method = $xml.SelectSingleNode('//package[@name="Travel.Api"]/classes/class/methods/method')
    $method.SetAttribute('signature', '(System.Runtime.InteropServices.InAttribute))')
    Set-Cobertura $data $xml
    $json = Get-Coverlet
    $class = $json['Travel.Api.dll']['Travel.Api/Fixture.cs']['Travel.Api.Fixture']
    $fixture = $class['System.Void Travel.Api.Fixture::Fixture()']
    $class.Remove('System.Void Travel.Api.Fixture::Fixture()')
    $class["System.Void Travel.Api.Fixture::Fixture($signature)"] = $fixture
    Set-Coverlet $data $json
}

function Add-FixtureBranches($data, $assembly, $covered, $total, $className = $null) {
    $json = Get-Coverlet
    $document = $json["$assembly.dll"].Values | Select-Object -First 1
    if ($className) {
        $method = @{ Lines = @{}; Branches = @() }
        $document[$className] = @{ "System.Void ${className}::Compiler()" = $method }
    } else {
        $class = $document.Values | Select-Object -First 1
        $method = $class.Values | Select-Object -First 1
    }
    $branches = [Collections.Generic.List[object]]::new()
    foreach ($branch in $method.Branches) { $branches.Add($branch) }
    for ($i = 0; $i -lt $total; $i++) {
        $offset = 1000 + $i
        $branches.Add(@{ Line = 0; Offset = $offset; EndOffset = $offset + 1; Path = 0; Ordinal = $offset; Hits = if ($i -lt $covered) { 1 } else { 0 } })
    }
    $method.Branches = $branches.ToArray()
    Set-Coverlet $data $json
    $data.assemblyBranches = Get-FixtureAssemblyBranches $json
}

function Move-FixtureBranchesToCompiler($data, $assembly, $className) {
    $json = Get-Coverlet
    $document = $json["$assembly.dll"].Values | Select-Object -First 1
    $class = $document.Values | Select-Object -First 1
    $method = $class.Values | Select-Object -First 1
    $branches = [Collections.Generic.List[object]]::new()
    $i = 0
    foreach ($branch in $method.Branches) {
        $offset = 1000 + $i++
        $branches.Add(@{ Line = 0; Offset = $offset; EndOffset = $offset + 1; Path = 0; Ordinal = $offset; Hits = $branch.Hits })
    }
    $method.Branches = @()
    $document[$className] = @{ "System.Void ${className}::Compiler()" = @{ Lines = @{}; Branches = $branches.ToArray() } }
    Set-Coverlet $data $json
}

function Move-FixtureBranchesToHidden($data, $assembly) {
    $json = Get-Coverlet
    $method = Get-FixtureMethod $json $assembly
    $branches = [Collections.Generic.List[object]]::new()
    $i = 0
    foreach ($branch in $method.Branches) {
        $offset = 1000 + $i++
        $branches.Add(@{ Line = 0; Offset = $offset; EndOffset = $offset + 1; Path = 0; Ordinal = $offset; Hits = $branch.Hits })
    }
    $method.Branches = $branches.ToArray()
    Set-Coverlet $data $json
}

function Write-Fixture($data) {
    $data | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $receipt
}

function Test-Receipt($name, $data, $expectedError, [switch] $BareReceipt, [string] $ExpectedRun, [switch] $CurrentRun,
    [string] $ExpectedProducerRun, [string] $ExpectedProducerAttempt, [string] $ExpectedProducerJob, [switch] $CurrentProducer) {
    if ($null -ne $data) { Write-Fixture $data }
    $failure = $null
    if ($BareReceipt) { Push-Location $dir.FullName }
    try {
        $path = if ($BareReceipt) { Split-Path -Leaf $receipt } else { $receipt }
        $options = @{ Receipt = $path; ExpectedCommit = $head }
        if ($PSBoundParameters.ContainsKey('ExpectedRun')) { $options.ExpectedRun = $ExpectedRun }
        if ($CurrentRun) { $options.CurrentRun = $true }
        foreach ($field in @('ExpectedProducerRun', 'ExpectedProducerAttempt', 'ExpectedProducerJob')) {
            if ($PSBoundParameters.ContainsKey($field)) { $options[$field] = $PSBoundParameters[$field] }
        }
        if ($CurrentProducer) { $options.CurrentProducer = $true }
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
    Test-Receipt 'exact-floors-pass' (New-Fixture 9500 9500 $head 10000) $null
    Test-Receipt 'bare-relative-receipt-passes' (New-Fixture) $null -BareReceipt
    Test-Receipt 'line-below-floor-fails-independently' (New-Fixture 949 950) 'Coverage below 95% for lines.'
    Test-Receipt 'branch-below-floor-fails-independently' (New-Fixture 950 949) 'Coverage below 95% for branches.'
    Test-Receipt 'both-below-floor-fail' (New-Fixture 949 949) 'Coverage below 95% for lines and branches.'
    Test-Receipt 'unrounded-line-below-floor-fails' (New-Fixture 19000 19001 $head 20001) 'Coverage below 95% for lines.'
    Test-Receipt 'unrounded-branch-below-floor-fails' (New-Fixture 19001 19000 $head 20001) 'Coverage below 95% for branches.'
    $data = New-Fixture
    $data.branches.covered = $null
    Test-Receipt 'missing-branch-count-fails' $data 'Missing or invalid branches coverage counts.'
    $data = New-Fixture
    $data.lines.total = 0
    Test-Receipt 'zero-line-total-fails' $data 'Missing or invalid lines coverage counts.'
    $data = New-Fixture
    $data.branches.covered = 1001
    Test-Receipt 'branch-count-above-total-fails' $data 'Missing or invalid branches coverage counts.'
    $data = New-Fixture
    $data.lines.covered = '950'
    Test-Receipt 'non-integer-line-count-fails' $data 'Missing or invalid lines coverage counts.'
    $stale = 'b' * 64
    Test-Receipt 'stale-receipt-fails' (New-Fixture 950 950 $stale) "Stale coverage receipt: expected $head, got $stale."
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
    foreach ($event in @('push ', 'PUSH', 'workflow_dispatch ', 'merge_group', 'schedule')) {
        $data = New-Fixture
        $data.run.event = $event
        $data.run.eventSha = 'b' * 64
        Test-Receipt "unsupported-hosted-event-$($event.Trim().Replace('_', '-'))-$([int][char]$event[0])-fails" $data 'Missing or stale GitHub Actions coverage provenance.' -ExpectedRun '{"id":"123"}'
    }
    foreach ($invalid in @('', 0, $false)) {
        $data = New-Fixture
        $data.run.eventSha = $invalid
        $name = if ($invalid -is [bool]) { 'false' } elseif ($invalid -is [int]) { 'zero' } else { 'empty' }
        Test-Receipt "falsy-hosted-event-sha-$name-fails" $data 'Missing or stale GitHub Actions coverage provenance.'
    }
    $data = New-Fixture
    $data.run.Remove('eventSha')
    Test-Receipt 'pull-request-without-event-sha-passes' $data $null
    $data = New-Fixture
    $data.run.eventSha = $null
    Test-Receipt 'pull-request-with-null-event-sha-passes' $data $null
    $data = New-Fixture
    $mergeSha = 'b' * 64
    $data.run.eventSha = $mergeSha
    Test-Receipt 'pull-request-merge-sha-differs-from-measured-commit' $data $null -ExpectedRun "{`"eventSha`":`"$mergeSha`"}"
    foreach ($event in @('push', 'workflow_dispatch')) {
        $data = New-Fixture
        $data.run.event = $event
        $data.run.eventSha = $head.ToUpperInvariant()
        Test-Receipt "$event-matching-event-sha-passes" $data $null -ExpectedRun '{"id":"123","attempt":1}'
        $data = New-Fixture
        $data.run.event = $event
        $data.run.Remove('eventSha')
        Test-Receipt "$event-missing-event-sha-fails" $data 'Missing or stale GitHub Actions coverage provenance.' -ExpectedRun '{"id":"123","attempt":1}'
        $data = New-Fixture
        $data.run.event = $event
        $data.run.eventSha = $null
        Test-Receipt "$event-null-event-sha-fails" $data 'Missing or stale GitHub Actions coverage provenance.'
        $data = New-Fixture
        $data.run.event = $event
        $data.run.eventSha = 'b' * 64
        Test-Receipt "$event-mismatched-event-sha-fails" $data 'Missing or stale GitHub Actions coverage provenance.' -ExpectedRun '{"id":"123","attempt":1}'
    }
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
    Test-Receipt 'producer-aliases-match' $data $null -ExpectedProducerRun '123' -ExpectedProducerAttempt '1' -ExpectedProducerJob 'coverage'
    $data = New-Fixture
    Test-Receipt 'producer-run-alias-mismatch-fails' $data 'Missing or stale GitHub Actions coverage provenance.' -ExpectedProducerRun '124'
    $data = New-Fixture
    Test-Receipt 'producer-attempt-alias-empty-fails' $data 'Invalid expected GitHub Actions coverage producer.' -ExpectedProducerAttempt ''
    $data = New-Fixture
    Test-Receipt 'current-producer-alias-passes' $data $null -CurrentProducer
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
    Test-Receipt 'explicit-empty-string-run-fails' $data 'Missing or invalid expected GitHub Actions coverage provenance.' -ExpectedRun ''
    $data = New-Fixture
    Test-Receipt 'explicit-whitespace-run-fails' $data 'Missing or invalid expected GitHub Actions coverage provenance.' -ExpectedRun '  '
    $data = New-Fixture
    Test-Receipt 'explicit-empty-run-with-current-run-fails' $data 'Use either ExpectedRun or CurrentRun, not both.' -ExpectedRun '' -CurrentRun
    $data = New-Fixture
    $data.classification = 'LOCAL_SYNTHETIC_NOT_LIVE'
    $data.Remove('run')
    Test-Receipt 'explicit-empty-run-with-local-receipt-fails' $data 'Missing or stale GitHub Actions coverage provenance.' -ExpectedRun ''
    $data = New-Fixture
    Test-Receipt 'producer-current-run-passes' $data $null -CurrentRun
    $originalEvent = $env:GITHUB_EVENT_NAME
    $originalSha = $env:GITHUB_SHA
    try {
        $env:GITHUB_EVENT_NAME = 'push'
        $data = New-Fixture
        $data.run.event = 'push'
        Test-Receipt 'producer-current-push-matching-sha-passes' $data $null -CurrentRun
        $env:GITHUB_SHA = $null
        $data = New-Fixture
        $data.run.event = 'push'
        Test-Receipt 'producer-current-push-missing-env-sha-fails' $data 'Missing or stale GitHub Actions coverage provenance.' -CurrentRun
    } finally {
        $env:GITHUB_EVENT_NAME = $originalEvent
        $env:GITHUB_SHA = $originalSha
    }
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
    $data.coverlet = $null
    Test-Receipt 'missing-coverlet-filename-fails' $data 'Missing or invalid Coverlet report filename.'
    $data = New-Fixture
    $data.coverlet = '../fixture.json'
    Test-Receipt 'unsafe-coverlet-path-fails' $data 'Missing or invalid Coverlet report filename.'
    $data = New-Fixture
    $data.coverletSha256 = $null
    Test-Receipt 'missing-coverlet-hash-fails' $data 'Missing or invalid Coverlet coverage report SHA-256.'
    $data = New-Fixture
    Remove-Item -LiteralPath $coverlet
    Test-Receipt 'missing-coverlet-report-fails' $data 'Missing Coverlet coverage report.'
    $data = New-Fixture
    Add-Content -LiteralPath $coverlet ' '
    Test-Receipt 'stale-coverlet-report-fails' $data 'Stale Coverlet coverage report: SHA-256 does not match the receipt.'
    $data = New-Fixture
    $json = Get-Coverlet
    $json.Remove('Travel.Azure.dll')
    Set-Coverlet $data $json
    Test-Receipt 'missing-coverlet-assembly-fails' $data 'Missing or invalid Coverlet JSON assemblies.'
    $data = New-Fixture 9 9 $head 9
    $json = Get-Coverlet
    foreach ($assembly in @('Travel.Api', 'Travel.Azure', 'Travel.Web')) {
        $method = Get-FixtureMethod $json $assembly
        foreach ($line in @($method.Lines.Keys)) { $method.Lines[$line] = 0 }
    }
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-line-hits-contradict-full-receipt-fails' $data 'Stale Coverlet lines coverage counts: receipt does not match Coverlet.'
    $data = New-Fixture
    $json = Get-Coverlet
    $method = Get-FixtureMethod $json 'Travel.Api'
    $method.Remove('Lines')
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-missing-method-lines-fails' $data 'Missing or invalid Coverlet JSON line detail for Travel.Api.'
    $data = New-Fixture
    $json = Get-Coverlet
    $method = Get-FixtureMethod $json 'Travel.Api'
    $method.Lines = @()
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-invalid-method-lines-type-fails' $data 'Missing or invalid Coverlet JSON line detail for Travel.Api.'
    $data = New-Fixture
    $json = Get-Coverlet
    $document = $json['Travel.Api.dll'].Values | Select-Object -First 1
    $class = $document.Values | Select-Object -First 1
    $class['System.Void Travel.Api.Fixture::CompilerMethod()'] = @{ Lines = @{}; Branches = @() }
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-empty-compiler-method-lines-pass' $data $null
    $data = New-Fixture
    $json = Get-Coverlet
    $method = Get-FixtureMethod $json 'Travel.Api'
    $method.Lines['1'] = -1
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-negative-method-line-hits-fails' $data 'Missing or invalid Coverlet JSON line detail for Travel.Api.'
    $data = New-Fixture
    $json = Get-Coverlet
    $method = Get-FixtureMethod $json 'Travel.Api'
    $method.Lines['0'] = 1
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-invalid-method-line-number-fails' $data 'Missing or invalid Coverlet JSON line detail for Travel.Api.'
    $data = New-Fixture
    $json = Get-Coverlet
    $method = Get-FixtureMethod $json 'Travel.Api'
    $method.Lines.Remove('1')
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-line-total-mismatch-fails' $data 'Stale Coverlet lines coverage counts: receipt does not match Coverlet.'
    $data = New-Fixture
    $json = Get-Coverlet
    $api = Get-FixtureMethod $json 'Travel.Api'
    $web = Get-FixtureMethod $json 'Travel.Web'
    $api.Lines['1'] = 0
    $web.Lines['284'] = 1
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-assembly-line-hits-mismatch-fails' $data 'Stale Cobertura assembly line counts for Travel.Api: does not match Coverlet.'
    $data = New-Fixture
    $data.assemblyBranches.Remove('Travel.Azure')
    Test-Receipt 'missing-receipt-assembly-branches-fails' $data 'Missing or invalid receipt assembly branch counts.'
    $data = New-Fixture
    $data.assemblyBranches.'Travel.Azure'.covered--
    Test-Receipt 'receipt-assembly-branches-mismatch-fails' $data 'Stale receipt assembly branch counts for Travel.Azure: does not match Coverlet.'
    $data = New-Fixture
    $json = Get-Coverlet
    $module = $json['Travel.Azure.dll'].Values | Select-Object -First 1
    $class = $module.Values | Select-Object -First 1
    $method = $class.Values | Select-Object -First 1
    $method.Branches[0].Hits = 0
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-branch-hits-mismatch-fails' $data 'Missing or invalid Cobertura coverage detail: Invalid Cobertura branch coverage rate.'
    $data = New-Fixture
    $json = Get-Coverlet
    $module = $json['Travel.Azure.dll'].Values | Select-Object -First 1
    $class = $module.Values | Select-Object -First 1
    $method = $class.Values | Select-Object -First 1
    $method.Branches[0].Hits = 0
    Set-Coverlet $data $json
    $data.assemblyBranches.'Travel.Azure'.covered--
    Test-Receipt 'coverlet-and-receipt-disagree-with-cobertura-fails' $data 'Missing or invalid Cobertura coverage detail: Invalid Cobertura branch coverage rate.'
    foreach ($field in @('Line', 'Offset', 'EndOffset', 'Path', 'Ordinal')) {
        $data = New-Fixture
        $json = Get-Coverlet
        $method = Get-FixtureMethod $json 'Travel.Api'
        $method.Branches[0].Remove($field)
        Set-Coverlet $data $json
        Test-Receipt "coverlet-branch-missing-$field-fails" $data 'Missing or invalid Coverlet JSON branch identity for Travel.Api.'
    }
    $data = New-Fixture
    $json = Get-Coverlet
    $method = Get-FixtureMethod $json 'Travel.Api'
    $method.Branches[0].Offset = '1'
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-branch-identity-type-fails' $data 'Missing or invalid Coverlet JSON branch identity for Travel.Api.'
    $data = New-Fixture
    $json = Get-Coverlet
    $method = Get-FixtureMethod $json 'Travel.Api'
    $method.Branches = @($method.Branches) + @($method.Branches[0])
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-duplicate-method-branch-identity-fails' $data 'Duplicate Coverlet JSON branch identity for Travel.Api.'
    $data = New-Fixture
    $json = Get-Coverlet
    $method = Get-FixtureMethod $json 'Travel.Web'
    $method.Lines['1'] = 0
    $method.Lines['284'] = 1
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-same-assembly-line-hit-swap-fails' $data 'Stale Cobertura method line hits: Travel.Web|Travel.Web/Fixture.cs|Travel.Web.Fixture|Fixture|() line 1.'
    $data = New-Fixture
    $json = Get-Coverlet
    $method = Get-FixtureMethod $json 'Travel.Web'
    foreach ($branch in $method.Branches) {
        if ($branch.Line -eq 1) { $branch.Hits = 0 }
        if ($branch.Line -eq 143) { $branch.Hits = 1 }
    }
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-same-assembly-branch-hit-swap-fails' $data 'Stale Cobertura method branch hits: Travel.Web|Travel.Web/Fixture.cs|Travel.Web.Fixture|Fixture|() branch 1|1.'
    $data = New-Fixture
    $json = Get-Coverlet
    $document = $json['Travel.Api.dll']['Travel.Api/Fixture.cs']
    $class = $document['Travel.Api.Fixture']
    $method = $class['System.Void Travel.Api.Fixture::Fixture()']
    $class.Remove('System.Void Travel.Api.Fixture::Fixture()')
    $class['System.Void Travel.Api.Fixture::Other()'] = $method
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-method-identity-mismatch-fails' $data 'Missing or invalid Cobertura coverage detail: Missing Coverlet coverage method: Travel.Api|Travel.Api/Fixture.cs|Travel.Api.Fixture|Fixture|().'
    $data = New-Fixture
    $xml = Get-Cobertura
    $method = $xml.SelectSingleNode("//package[@name='Travel.Api']/classes/class[@name='Travel.Api.Fixture']/methods/method[@name='Fixture']")
    $method.SetAttribute('signature', '(System.Runtime.InteropServices.InAttribute))')
    Set-Cobertura $data $xml
    $json = Get-Coverlet
    $document = $json['Travel.Api.dll']['Travel.Api/Fixture.cs']
    $class = $document['Travel.Api.Fixture']
    $method = $class['System.Void Travel.Api.Fixture::Fixture()']
    $class.Remove('System.Void Travel.Api.Fixture::Fixture()')
    $class['System.Void Travel.Api.Fixture::Fixture(System.Int32& modreq(System.Runtime.InteropServices.InAttribute))'] = $method
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-readonly-reference-method-identity-matches-cobertura' $data $null
    $data = New-Fixture
    $json = Get-Coverlet
    $document = $json['Travel.Api.dll']['Travel.Api/Fixture.cs']
    $json['Travel.Api.dll'].Remove('Travel.Api/Fixture.cs')
    $json['Travel.Api.dll']['Travel.Api/Other.cs'] = $document
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-document-identity-mismatch-fails' $data 'Missing or invalid Cobertura coverage detail: Missing Coverlet coverage method: Travel.Api|Travel.Api/Fixture.cs|Travel.Api.Fixture|Fixture|().'
    $data = New-Fixture
    Set-FixtureInSignature $data
    Test-Receipt 'coverlet-cobertura-in-parameter-signature-passes' $data $null
    $data = New-Fixture
    Set-FixtureInSignature $data 'System.Int32& modreq(System.Runtime.InteropServices.OtherAttribute)'
    Test-Receipt 'coverlet-cobertura-unrelated-modifier-fails' $data 'Missing or invalid Cobertura coverage detail: Missing Coverlet coverage method: Travel.Api|Travel.Api/Fixture.cs|Travel.Api.Fixture|Fixture|(System.Runtime.InteropServices.InAttribute)).'
    $data = New-Fixture
    Set-FixtureInSignature $data
    $json = Get-Coverlet
    $class = $json['Travel.Api.dll']['Travel.Api/Fixture.cs']['Travel.Api.Fixture']
    $class['System.Void Travel.Api.Fixture::Fixture(System.Int32& modreq(System.Runtime.InteropServices.InAttribute))'] = @{ Lines = @{}; Branches = @() }
    Set-Coverlet $data $json
    Test-Receipt 'coverlet-cobertura-ambiguous-in-parameter-fails' $data 'Missing or invalid Cobertura coverage detail: Ambiguous Coverlet coverage method: Travel.Api|Travel.Api/Fixture.cs|Travel.Api.Fixture|Fixture|(System.Runtime.InteropServices.InAttribute)).'
    $data = New-Fixture
    Add-Content -LiteralPath $raw ' '
    Test-Receipt 'stale-cobertura-fails' $data 'Stale Cobertura coverage report: SHA-256 does not match the receipt.'
    $data = New-Fixture
    $data.branches.covered = 949
    Test-Receipt 'receipt-raw-count-mismatch-fails' $data 'Stale branches coverage counts: receipt does not match Cobertura.'
    $data = New-Fixture
    $data.assemblies = @('Travel.Api', 'Travel.Web')
    Test-Receipt 'missing-receipt-assembly-fails' $data 'Missing or invalid Travel coverage assemblies.'
    $data = New-Fixture
    $data.Remove('tests')
    Test-Receipt 'missing-test-results-fails' $data 'Missing or invalid coverage test results.'
    $data = New-Fixture
    $data.tests.Remove('Travel.Web.Tests')
    Test-Receipt 'missing-test-project-fails' $data 'Missing or invalid coverage test results.'
    $data = New-Fixture
    $data.tests['Travel.Api.Tests'].passed = 0
    Test-Receipt 'zero-passed-tests-fails' $data 'Missing or invalid coverage test results for Travel.Api.Tests.'
    $data = New-Fixture
    $data.tests['Travel.Api.Tests'].Remove('trxSha256')
    Test-Receipt 'missing-trx-hash-fails' $data 'Missing or invalid coverage test results for Travel.Api.Tests.'
    $data = New-Fixture
    Remove-Item -LiteralPath (Join-Path $dir.FullName 'Travel.Azure.Tests.trx')
    Test-Receipt 'missing-trx-report-fails' $data 'Missing TRX test report for Travel.Azure.Tests.'
    $data = New-Fixture
    Add-Content -LiteralPath (Join-Path $dir.FullName 'Travel.Web.Tests.trx') ' '
    Test-Receipt 'stale-trx-report-fails' $data 'Stale TRX test report for Travel.Web.Tests: SHA-256 does not match the receipt.'
    $data = New-Fixture
    $data.tests['Travel.Api.Tests'].trxSha256 = Set-FixtureTrx 'Travel.Api.Tests' 'Passed', 'NotExecuted', 'Failed'
    Test-Receipt 'failed-trx-test-fails' $data 'Inconsistent TRX test results for Travel.Api.Tests.'
    foreach ($outcome in 'Failed', 'Aborted') {
        $data = New-Fixture
        $data.tests['Travel.Api.Tests'].trxSha256 = Set-FixtureTrx 'Travel.Api.Tests' ('Passed', 'NotExecuted') "<ResultSummary outcome=`"$outcome`" />"
        Test-Receipt "trx-$outcome-summary-fails" $data 'TRX test run did not complete successfully for Travel.Api.Tests.'
    }
    $data = New-Fixture
    $data.tests['Travel.Api.Tests'].trxSha256 = Set-FixtureTrx 'Travel.Api.Tests' ('Passed', 'NotExecuted') ''
    Test-Receipt 'trx-missing-summary-fails' $data 'TRX test run did not complete successfully for Travel.Api.Tests.'
    $data = New-Fixture
    $data.tests['Travel.Api.Tests'].trxSha256 = Set-FixtureTrx 'Travel.Api.Tests' ('Passed', 'NotExecuted') '<ResultSummary outcome="Completed"><RunInfos><RunInfo outcome="Error" /></RunInfos></ResultSummary>'
    Test-Receipt 'trx-run-error-fails' $data 'TRX test run reported an error for Travel.Api.Tests.'
    $data = New-Fixture
    $data.tests['Travel.Api.Tests'].passed = 2
    Test-Receipt 'trx-count-mismatch-fails' $data 'Inconsistent TRX test results for Travel.Api.Tests.'
    foreach ($case in @(
        @{ name = 'missing'; counters = ''; error = 'Missing or duplicate' }
        @{ name = 'contradictory'; counters = '<Counters total="3" executed="2" passed="2" failed="0" />'; error = 'Inconsistent' }
        @{ name = 'unsuccessful'; counters = '<Counters total="2" executed="1" passed="1" failed="0" aborted="1" />'; error = 'Inconsistent' }
    )) {
        $data = New-Fixture
        $summary = '<ResultSummary outcome="Completed">' + $case.counters + '</ResultSummary>'
        $data.tests['Travel.Api.Tests'].trxSha256 = Set-FixtureTrx 'Travel.Api.Tests' ('Passed', 'NotExecuted') $summary
        Test-Receipt "trx-$($case.name)-counters-fail" $data "$($case.error) TRX summary counters for Travel.Api.Tests."
    }
    $data = New-Fixture
    Set-Content -LiteralPath $raw '<coverage><packages><package name="Travel.Api"/></packages></coverage>'
    $data.coberturaSha256 = (Get-FileHash -LiteralPath $raw -Algorithm SHA256).Hash.ToLowerInvariant()
    Test-Receipt 'missing-cobertura-assembly-fails' $data 'Missing or invalid Cobertura coverage assemblies.'
    $data = New-Fixture
    Set-Content -LiteralPath $raw '<coverage lines-covered="950" lines-valid="1000"><packages><package name="Travel.Api"/><package name="Travel.Azure"/><package name="Travel.Web"/></packages></coverage>'
    $data.coberturaSha256 = (Get-FileHash -LiteralPath $raw -Algorithm SHA256).Hash.ToLowerInvariant()
    Test-Receipt 'missing-cobertura-branch-count-fails' $data 'Missing or invalid Cobertura branches coverage counts.'
    $data = New-Fixture
    $data.schemaVersion = 1
    $data.Remove('floors')
    Test-Receipt 'legacy-hashed-receipt-passes' $data $null
    $data = New-Fixture
    $xml = Get-Cobertura
    foreach ($package in $xml.coverage.packages.package) {
        $name = $package.name
        $null = $package.RemoveAll()
        $null = $package.SetAttribute('name', $name)
    }
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-packages-without-classes-fail' $data 'Missing or invalid Cobertura coverage detail: Missing or invalid Cobertura coverage detail for Travel.Api.'
    $data = New-Fixture
    $xml = Get-Cobertura
    $package = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Azure"]')
    $class = $package.SelectSingleNode('classes/class')
    $null = $class.RemoveChild($class.SelectSingleNode('methods'))
    $null = $class.RemoveChild($class.SelectSingleNode('lines'))
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-assembly-without-lines-fails' $data 'Missing or invalid Cobertura coverage detail: Missing or invalid Cobertura coverage detail for Travel.Azure.'
    $data = New-Fixture
    $xml = Get-Cobertura
    foreach ($line in $xml.SelectNodes('//line[@branch="True"]')) {
        $null = $line.RemoveAttribute('condition-coverage')
        $line.SetAttribute('branch', 'False')
        $conditions = $line.SelectSingleNode('conditions')
        if ($conditions) { $null = $line.RemoveChild($conditions) }
    }
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-without-branch-detail-fails' $data 'Stale Cobertura method branch identities: Travel.Api|Travel.Api/Fixture.cs|Travel.Api.Fixture|Fixture|().'
    $data = New-Fixture
    $xml = Get-Cobertura
    $package = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]')
    foreach ($line in $package.SelectNodes('.//line[@branch="True"]')) {
        $null = $line.RemoveAttribute('condition-coverage')
        $line.SetAttribute('branch', 'False')
        $conditions = $line.SelectSingleNode('conditions')
        if ($conditions) { $null = $line.RemoveChild($conditions) }
    }
    Set-Cobertura $data $xml
    Move-FixtureBranchesToHidden $data 'Travel.Api'
    Test-Receipt 'cobertura-assembly-line-less-method-branches-pass' $data $null
    $data = New-Fixture
    $xml = Get-Cobertura
    $xml.coverage.SetAttribute('lines-covered', '951')
    $data.lines.covered = 951
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-claimed-lines-without-detail-fail' $data 'Stale Cobertura lines coverage detail: does not match report totals.'
    $data = New-Fixture
    $xml = Get-Cobertura
    $xml.coverage.SetAttribute('branches-covered', '951')
    $data.branches.covered = 951
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-claimed-branches-without-detail-fail' $data 'Stale Cobertura branches coverage detail: does not match report totals.'
    $data = New-Fixture
    $xml = Get-Cobertura
    foreach ($line in $xml.SelectNodes('/coverage/packages/package[@name="Travel.Api"]/classes/class//line[@number="1"]')) { $line.SetAttribute('hits', '0') }
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-line-hits-do-not-match-claimed-totals' $data 'Stale Cobertura lines coverage detail: does not match report totals.'
    $data = New-Fixture
    $xml = Get-Cobertura
    $line = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes/class/lines/line[@number="1"]')
    $line.SetAttribute('hits', '0')
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-class-method-line-mismatch-fails' $data 'Missing or invalid Cobertura coverage detail: Inconsistent Cobertura class coverage lines.'
    $data = New-Fixture
    $xml = Get-Cobertura
    foreach ($line in $xml.SelectNodes('/coverage/packages/package[@name="Travel.Api"]/classes/class//line[@number="1"]')) {
        $line.SetAttribute('condition-coverage', '0% (0/2)')
    }
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-branch-detail-does-not-match-method-rate' $data 'Missing or invalid Cobertura coverage detail: Inconsistent Cobertura method branch coverage detail.'
    $data = New-Fixture
    $xml = Get-Cobertura
    $line = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes/class/lines/line[@number="1"]')
    $line.SetAttribute('condition-coverage', '0% (2/2)')
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-branch-percentage-does-not-match-counts' $data 'Missing or invalid Cobertura coverage detail: Invalid Cobertura branch coverage percentage.'
    $data = New-Fixture
    $xml = Get-Cobertura
    $condition = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes/class/lines/line[@number="1"]/conditions/condition')
    $condition.SetAttribute('number', '2')
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-class-only-condition-offset-mismatch-fails' $data 'Missing or invalid Cobertura coverage detail: Inconsistent Cobertura class coverage lines.'
    $data = New-Fixture
    $xml = Get-Cobertura
    $condition = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes/class/lines/line[@number="1"]/conditions/condition')
    $condition.SetAttribute('coverage', '50%')
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-class-only-condition-coverage-mismatch-fails' $data 'Missing or invalid Cobertura coverage detail: Inconsistent Cobertura class coverage lines.'
    $data = New-Fixture
    $xml = Get-Cobertura
    $condition = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Web"]/classes/class/lines/line[@number="142"]/conditions/condition')
    $condition.SetAttribute('coverage', '50.00000000000000001%')
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-class-only-condition-precision-mismatch-fails' $data 'Missing or invalid Cobertura coverage detail: Inconsistent Cobertura class coverage lines.'
    $data = New-Fixture
    $xml = Get-Cobertura
    foreach ($class in $xml.SelectNodes('//class')) { $null = $class.RemoveChild($class.SelectSingleNode('methods')) }
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-class-line-detail-without-methods-fails' $data 'Missing Cobertura coverage method: Travel.Api|Travel.Api/Fixture.cs|Travel.Api.Fixture|Fixture|().'
    $data = New-Fixture
    $xml = Get-Cobertura
    $classes = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes')
    $generated = $xml.CreateElement('class')
    $generated.SetAttribute('name', 'Travel.Api.Generated')
    $generated.SetAttribute('complexity', '2')
    $generated.SetAttribute('branch-rate', '1')
    $null = $generated.AppendChild($xml.CreateElement('methods'))
    $null = $generated.AppendChild($xml.CreateElement('lines'))
    $null = $classes.AppendChild($generated)
    $xml.coverage.SetAttribute('branches-covered', '952')
    $xml.coverage.SetAttribute('branches-valid', '1002')
    $data.branches.covered = 952
    $data.branches.total = 1002
    Set-Cobertura $data $xml
    Add-FixtureBranches $data 'Travel.Api' 2 2 'Travel.Api.Generated'
    Test-Receipt 'cobertura-branch-only-generated-class-reconciles' $data $null
    $data = New-Fixture
    $xml = Get-Cobertura
    $classes = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes')
    $generated = $xml.CreateElement('class')
    $generated.SetAttribute('name', 'Travel.Api.Generated')
    $generated.SetAttribute('complexity', '9999')
    $generated.SetAttribute('branch-rate', '0.9500')
    $null = $generated.AppendChild($xml.CreateElement('methods'))
    $null = $generated.AppendChild($xml.CreateElement('lines'))
    $null = $classes.AppendChild($generated)
    $xml.coverage.SetAttribute('branches-covered', '10450')
    $xml.coverage.SetAttribute('branches-valid', '10999')
    $data.branches.covered = 10450
    $data.branches.total = 10999
    Set-Cobertura $data $xml
    Add-FixtureBranches $data 'Travel.Api' 9500 9999 'Travel.Api.Generated'
    Test-Receipt 'cobertura-truncated-rate-uses-exact-json-count-passes' $data $null
    foreach ($rate in @('0.95004', '0.94999')) {
        $generated.SetAttribute('branch-rate', $rate)
        Set-Cobertura $data $xml
        Test-Receipt "cobertura-nontruncated-rate-$($rate.Replace('.', '-'))-fails" $data 'Missing or invalid Cobertura coverage detail: Invalid Cobertura branch coverage rate.'
    }
    $data = New-Fixture
    $xml = Get-Cobertura
    $classes = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes')
    $generated = $xml.CreateElement('class')
    $generated.SetAttribute('name', 'Travel.Api.Generated')
    $generated.SetAttribute('complexity', '3')
    $generated.SetAttribute('branch-rate', '0.6667')
    $null = $generated.AppendChild($xml.CreateElement('methods'))
    $null = $generated.AppendChild($xml.CreateElement('lines'))
    $null = $classes.AppendChild($generated)
    $xml.coverage.SetAttribute('branches-covered', '952')
    $xml.coverage.SetAttribute('branches-valid', '1003')
    $data.branches.covered = 952
    $data.branches.total = 1003
    Set-Cobertura $data $xml
    Add-FixtureBranches $data 'Travel.Api' 2 3 'Travel.Api.Generated'
    Test-Receipt 'cobertura-rounded-up-rate-does-not-match-exact-json-fails' $data 'Missing or invalid Cobertura coverage detail: Invalid Cobertura branch coverage rate.'
    $data = New-Fixture 950 1000
    $xml = Get-Cobertura
    $classes = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes')
    $generated = $xml.CreateElement('class')
    $generated.SetAttribute('name', 'Travel.Api.Generated')
    $generated.SetAttribute('complexity', '100')
    $generated.SetAttribute('branch-rate', '0.5699000000000001')
    $null = $generated.AppendChild($xml.CreateElement('methods'))
    $null = $generated.AppendChild($xml.CreateElement('lines'))
    $null = $classes.AppendChild($generated)
    $xml.coverage.SetAttribute('branches-covered', '1057')
    $xml.coverage.SetAttribute('branches-valid', '1100')
    $data.branches.covered = 1057
    $data.branches.total = 1100
    Set-Cobertura $data $xml
    Add-FixtureBranches $data 'Travel.Api' 57 100 'Travel.Api.Generated'
    Test-Receipt 'cobertura-double-truncation-57-of-100-passes' $data $null
    $data = New-Fixture
    $xml = Get-Cobertura
    $class = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes/class')
    $method = $class.SelectSingleNode('methods/method')
    $class.SetAttribute('complexity', '336')
    $method.SetAttribute('complexity', '336')
    $xml.coverage.SetAttribute('branches-covered', '952')
    $xml.coverage.SetAttribute('branches-valid', '1002')
    $data.branches.covered = 952
    $data.branches.total = 1002
    Set-Cobertura $data $xml
    Add-FixtureBranches $data 'Travel.Api' 2 2
    Test-Receipt 'cobertura-method-branches-without-line-detail-reconcile' $data $null
    $data = New-Fixture
    $xml = Get-Cobertura
    $package = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Azure"]')
    $class = $package.SelectSingleNode('classes/class')
    $method = $class.SelectSingleNode('methods/method')
    foreach ($element in @($class, $method)) {
        $null = $element.RemoveAttribute('complexity')
        $null = $element.RemoveAttribute('branch-rate')
    }
    foreach ($line in $class.SelectNodes('.//line[@branch="True"]')) {
        $null = $line.RemoveAttribute('condition-coverage')
        $line.SetAttribute('branch', 'False')
        $conditions = $line.SelectSingleNode('conditions')
        if ($conditions) { $null = $line.RemoveChild($conditions) }
    }
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-assembly-branch-detail-and-complexity-omitted-fails' $data 'Stale Cobertura assembly branch counts for Travel.Azure: does not match Coverlet.'
    $data = New-Fixture
    $xml = Get-Cobertura
    $package = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Azure"]')
    $class = $package.SelectSingleNode('classes/class')
    $method = $class.SelectSingleNode('methods/method')
    foreach ($element in @($class, $method)) {
        $null = $element.RemoveAttribute('complexity')
        $null = $element.RemoveAttribute('branch-rate')
    }
    foreach ($line in $class.SelectNodes('.//line[@branch="True"]')) {
        $null = $line.RemoveAttribute('condition-coverage')
        $line.SetAttribute('branch', 'False')
        $conditions = $line.SelectSingleNode('conditions')
        if ($conditions) { $null = $line.RemoveChild($conditions) }
    }
    $generated = $xml.CreateElement('class')
    $generated.SetAttribute('name', 'Travel.Azure.Generated')
    $generated.SetAttribute('complexity', '333')
    $generated.SetAttribute('branch-rate', '1')
    $null = $generated.AppendChild($xml.CreateElement('methods'))
    $null = $generated.AppendChild($xml.CreateElement('lines'))
    $null = $package.SelectSingleNode('classes').AppendChild($generated)
    Set-Cobertura $data $xml
    Move-FixtureBranchesToCompiler $data 'Travel.Azure' 'Travel.Azure.Generated'
    Test-Receipt 'cobertura-assembly-only-compiler-generated-branches-passes' $data $null
    $data = New-Fixture
    $xml = Get-Cobertura
    $class = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes/class')
    $method = $class.SelectSingleNode('methods/method')
    $duplicate = $method.SelectSingleNode('lines/line[@number="334"]').CloneNode($true)
    $duplicate.SetAttribute('hits', '0')
    $accessor = $xml.CreateElement('method')
    $accessor.SetAttribute('name', 'Accessor')
    $accessor.SetAttribute('complexity', '1')
    $lines = $xml.CreateElement('lines')
    $null = $lines.AppendChild($duplicate)
    $null = $accessor.AppendChild($lines)
    $null = $class.SelectSingleNode('methods').AppendChild($accessor)
    $null = $class.SelectSingleNode('lines').AppendChild($duplicate.CloneNode($true))
    $class.SetAttribute('complexity', '335')
    foreach ($line in $xml.SelectNodes('/coverage/packages/package[@name="Travel.Web"]/classes/class//line[@number="284"]')) {
        $line.SetAttribute('hits', '1')
    }
    $xml.coverage.SetAttribute('lines-covered', '951')
    $xml.coverage.SetAttribute('lines-valid', '1001')
    $data.lines.covered = 951
    $data.lines.total = 1001
    Set-Cobertura $data $xml
    $json = New-Coverlet $xml
    Set-Coverlet $data $json
    Test-Receipt 'cobertura-same-line-accessors-with-different-hits-pass' $data $null
    $data = New-Fixture
    $xml = Get-Cobertura
    $class = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes/class')
    $line = $class.SelectSingleNode('lines/line[@number="334"]').CloneNode($true)
    $null = $class.SelectSingleNode('lines').AppendChild($line)
    Set-Cobertura $data $xml
    Test-Receipt 'cobertura-class-duplicate-without-method-multiplicity-fails' $data 'Missing or invalid Cobertura coverage detail: Inconsistent Cobertura class coverage lines.'
    foreach ($rate in @('0.5003', '0.4997')) {
        $data = New-Fixture
        $xml = Get-Cobertura
        $classes = $xml.SelectSingleNode('/coverage/packages/package[@name="Travel.Api"]/classes')
        $generated = $xml.CreateElement('class')
        $generated.SetAttribute('name', 'Travel.Api.Generated')
        $generated.SetAttribute('complexity', '12000')
        $generated.SetAttribute('branch-rate', $rate)
        $null = $generated.AppendChild($xml.CreateElement('methods'))
        $null = $generated.AppendChild($xml.CreateElement('lines'))
        $null = $classes.AppendChild($generated)
        Set-Cobertura $data $xml
        Test-Receipt "cobertura-one-sided-branch-rate-without-json-$($rate.Replace('.', '-'))-fails" $data 'Missing or invalid Cobertura coverage detail: Missing exact Coverlet class branch coverage: Travel.Api||Travel.Api.Generated.'
    }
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
    if (Test-Path -LiteralPath $coverlet) { Remove-Item -LiteralPath $coverlet }
    Remove-Item -Path (Join-Path $dir.FullName '*.trx')
    Remove-Item -LiteralPath $dir.FullName
}
