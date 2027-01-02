#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $OutputDirectory,
    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string] $ExpectedCommit,
    [string] $RepositoryDirectory = (Join-Path $PSScriptRoot '..' '..'),
    [string] $ToolManifest
)

$ErrorActionPreference = 'Stop'
$out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if ($ExpectedCommit) { $ExpectedCommit = $ExpectedCommit.ToLowerInvariant() }
if (-not $ToolManifest) { $ToolManifest = Join-Path $RepositoryDirectory '.config' 'dotnet-tools.json' }
$ToolManifest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ToolManifest)
$toolPath = $null

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args -join ' ') failed (exit $LASTEXITCODE)." }
}

function Invoke-Coverlet {
    & $coverlet @args
    if ($LASTEXITCODE -ne 0) { throw "coverlet $($args -join ' ') failed (exit $LASTEXITCODE)." }
}

function Get-CleanHead {
    $changes = @(git status --porcelain --untracked-files=all)
    if ($LASTEXITCODE -ne 0 -or $changes.Count -gt 0) {
        throw 'Coverage requires a clean Travel checkout.'
    }
    $head = git rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $head -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Could not resolve the full Travel commit OID.'
    }
    if ($ExpectedCommit -and $head -cne $ExpectedCommit) {
        throw "Coverage checkout does not match expected commit: expected $ExpectedCommit, got $head."
    }
    return $head
}

function Get-Run {
    if ($env:GITHUB_ACTIONS -cne 'true') { return $null }
    if (-not $env:GITHUB_SERVER_URL -or -not $env:GITHUB_REPOSITORY -or
        -not $env:GITHUB_RUN_ID -or $env:GITHUB_RUN_ID -notmatch '^\d+$' -or
        -not $env:GITHUB_RUN_ATTEMPT -or $env:GITHUB_RUN_ATTEMPT -notmatch '^\d+$' -or
        -not $env:GITHUB_WORKFLOW -or -not $env:GITHUB_JOB -or -not $env:GITHUB_EVENT_NAME) {
        throw 'GitHub Actions coverage provenance is incomplete.'
    }
    return [ordered]@{
        repository = $env:GITHUB_REPOSITORY
        id = $env:GITHUB_RUN_ID
        attempt = [int] $env:GITHUB_RUN_ATTEMPT
        workflow = $env:GITHUB_WORKFLOW
        job = $env:GITHUB_JOB
        event = $env:GITHUB_EVENT_NAME
        eventSha = $env:GITHUB_SHA
        url = "$($env:GITHUB_SERVER_URL)/$($env:GITHUB_REPOSITORY)/actions/runs/$($env:GITHUB_RUN_ID)/attempts/$($env:GITHUB_RUN_ATTEMPT)"
    }
}

Push-Location $RepositoryDirectory
try {
    if ($env:TRAVEL_TEST_COSMOS) { throw 'Unset TRAVEL_TEST_COSMOS to run synthetic tests only.' }
    $head = Get-CleanHead
    $run = Get-Run
    if ($run -and $run.repository -cne 'Jamula/Travel') { throw 'GitHub Actions coverage must run in Jamula/Travel.' }
    $sdks = @(Invoke-DotNet --list-sdks)
    $sdk = $sdks | ForEach-Object {
        if ($_ -match '^(10\.\d+\.\d+) \[(.+)\]$') {
            [pscustomobject]@{ Version = [version] $Matches[1]; Root = $Matches[2] }
        }
    } | Sort-Object Version -Descending | Select-Object -First 1
    if (-not $sdk) { throw 'Install a stable .NET 10 SDK before collecting Travel coverage.' }
    $sdkDll = Join-Path $sdk.Root $sdk.Version 'dotnet.dll'
    $manifest = Get-Content -Raw -LiteralPath $ToolManifest | ConvertFrom-Json
    $coverletVersion = $manifest.tools.'coverlet.console'.version
    if ($coverletVersion -isnot [string] -or $coverletVersion -cnotmatch '^\d+\.\d+\.\d+$' -or
        @($manifest.tools.'coverlet.console'.commands) -cnotcontains 'coverlet') {
        throw "Missing or invalid pinned coverlet.console tool in $ToolManifest."
    }

    # A new directory prevents reuse of coverage from a different run.
    New-Item -ItemType Directory -Path $out | Out-Null
    $toolPath = Join-Path $out '.tools'
    Invoke-DotNet $sdkDll tool install coverlet.console --version $coverletVersion --tool-path $toolPath
    $coverlet = Join-Path $toolPath $(if ($IsWindows) { 'coverlet.exe' } else { 'coverlet' })
    if (-not (Test-Path -LiteralPath $coverlet -PathType Leaf)) { throw "Missing installed Coverlet executable: $coverlet." }
    Invoke-DotNet $sdkDll restore Travel.sln
    # .NET 10 SourceLink may reject native SHA-256 OIDs on this host.
    Invoke-DotNet $sdkDll build Travel.sln -c Release --no-restore --no-incremental '-p:EnableSourceLink=false'

    $assemblies = @('Travel.Api', 'Travel.Web', 'Travel.Azure')
    $projects = @(
        'tests/Travel.Api.Tests/Travel.Api.Tests.csproj'
        'tests/Travel.Web.Tests/Travel.Web.Tests.csproj'
        'src/Travel.Azure/Tests/Travel.Azure.Tests.csproj'
    )
    $previous = $null
    [xml] $report = $null
    $testResults = [ordered]@{}
    foreach ($project in $projects) {
        $name = [IO.Path]::GetFileNameWithoutExtension($project)
        $assembly = Join-Path (Split-Path $project) 'bin' 'Release' 'net10.0' "$name.dll"
        $stem = Join-Path $out $name.Replace('.', '-')
        $targetArgs = "`"$sdkDll`" test `"$project`" -c Release --no-build --no-restore --results-directory `"$out`" --logger `"trx;LogFileName=$name.trx`""
        $options = @($assembly, '--target', 'dotnet',
            '--targetargs', $targetArgs, '--output', $stem, '--format', 'json',
            '--format', 'cobertura')
        foreach ($module in $assemblies) { $options += @('--include', "[$module]*") }
        if ($previous) { $options += @('--merge-with', $previous) }
        Invoke-Coverlet @options
        $previous = "$stem.json"
        $report = Get-Content -Raw -LiteralPath "$stem.cobertura.xml"
        if (-not (Test-Path -LiteralPath $previous -PathType Leaf)) {
            throw "Missing Coverlet JSON for $name."
        }
        $trxPath = Join-Path $out "$name.trx"
        [xml] $trx = Get-Content -Raw -LiteralPath $trxPath
        $results = $trx.TestRun.Results.UnitTestResult
        $passed = @($results | Where-Object outcome -eq 'Passed').Count
        $skipped = @($results | Where-Object outcome -eq 'NotExecuted').Count
        if ($passed -eq 0 -or $passed + $skipped -ne @($results).Count) {
            throw "$name did not complete successfully with tests executed."
        }
        $testResults[$name] = @{
            passed = $passed
            skipped = $skipped
            trxSha256 = (Get-FileHash -LiteralPath $trxPath -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }

    $packages = @($report.coverage.packages.package.name | Sort-Object)
    if (Compare-Object @($assemblies | Sort-Object) $packages -CaseSensitive) {
        throw "Unexpected coverage packages: $($packages -join ', ')."
    }
    if ((Get-CleanHead) -cne $head) { throw 'Travel HEAD changed during coverage collection.' }

    $receipt = Join-Path $out 'coverage-receipt.json'
    $cobertura = "$stem.cobertura.xml"
    $hash = (Get-FileHash -LiteralPath $cobertura -Algorithm SHA256).Hash.ToLowerInvariant()
    $coverletHash = (Get-FileHash -LiteralPath $previous -Algorithm SHA256).Hash.ToLowerInvariant()
    $modules = Get-Content -Raw -LiteralPath $previous | ConvertFrom-Json -AsHashtable
    $assemblyBranches = [ordered]@{}
    foreach ($assembly in $assemblies) {
        $module = $modules["$assembly.dll"]
        if ($module -isnot [hashtable]) { throw "Missing Coverlet JSON module for $assembly." }
        $count = [ordered]@{ covered = 0L; total = 0L }
        foreach ($document in $module.Values) {
            foreach ($class in $document.Values) {
                foreach ($method in $class.Values) {
                    foreach ($branch in $method.Branches) {
                        $count.total++
                        if ($branch.Hits -gt 0) { $count.covered++ }
                    }
                }
            }
        }
        $assemblyBranches[$assembly] = $count
    }
    $lines = [ordered]@{ covered = [long] $report.coverage.'lines-covered'; total = [long] $report.coverage.'lines-valid' }
    $branches = [ordered]@{ covered = [long] $report.coverage.'branches-covered'; total = [long] $report.coverage.'branches-valid' }
    [ordered]@{
        schemaVersion = 2
        repository = 'Jamula/Travel'
        commitOid = $head
        classification = if ($run) { 'HOSTED_SYNTHETIC_NOT_LIVE' } else { 'LOCAL_SYNTHETIC_NOT_LIVE' }
        completedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        producer = @{ tool = 'coverlet.console'; version = $coverletVersion; dotnetSdk = $sdk.Version.ToString() }
        run = $run
        configuration = 'Release'
        assemblies = $packages
        cobertura = [IO.Path]::GetFileName($cobertura)
        coberturaSha256 = $hash
        coverlet = [IO.Path]::GetFileName($previous)
        coverletSha256 = $coverletHash
        assemblyBranches = $assemblyBranches
        tests = $testResults
        lines = $lines
        branches = $branches
        floorPercent = 95
        floors = @{ lines = 95; branches = 95 }
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $receipt -Encoding utf8

    Write-Output "Coverage receipt: $receipt"
    if ($env:GITHUB_STEP_SUMMARY) {
        $artifact = if ($run) { "travel-coverage-$($run.attempt)" } else { 'travel-coverage-<run-attempt>' }
        @(
            '### Exact-head synthetic .NET coverage'
            ''
            '| Metric | Evidence |'
            '| --- | ---: |'
            "| Commit | $head |"
            "| Lines | $($lines.covered)/$($lines.total) |"
            "| Branches | $($branches.covered)/$($branches.total) |"
            '| Independent floors | 95% lines; 95% branches |'
            '| Native GitHub rule | 98% minimum; zero drop (separate from this producer) |'
            ''
            "See the ``$artifact`` artifact for the receipt, raw reports and negative gate fixtures."
        ) | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
    }
    if ($run) { & "$PSScriptRoot/verify.ps1" -Receipt $receipt -ExpectedCommit $head -CurrentRun }
    else { & "$PSScriptRoot/verify.ps1" -Receipt $receipt -ExpectedCommit $head }
} finally {
    Pop-Location
    if ($toolPath -and (Test-Path -LiteralPath $toolPath -PathType Container)) {
        Remove-Item -LiteralPath $toolPath -Recurse -Force
    }
}
