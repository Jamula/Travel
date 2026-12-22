#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args -join ' ') failed (exit $LASTEXITCODE)." }
}

function Get-CleanHead {
    $changes = @(git status --porcelain)
    if ($LASTEXITCODE -ne 0 -or $changes.Count -gt 0) {
        throw 'Coverage requires a clean Travel checkout.'
    }
    $head = git rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $head -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Could not resolve the full Travel commit OID.'
    }
    return $head
}

Push-Location (Join-Path $PSScriptRoot '..' '..')
try {
    if ($env:TRAVEL_TEST_COSMOS) { throw 'Unset TRAVEL_TEST_COSMOS to run synthetic tests only.' }
    $head = Get-CleanHead
    $sdks = @(Invoke-DotNet --list-sdks)
    $sdk = $sdks | ForEach-Object {
        if ($_ -match '^(10\.\d+\.\d+) \[(.+)\]$') {
            [pscustomobject]@{ Version = [version] $Matches[1]; Root = $Matches[2] }
        }
    } | Sort-Object Version -Descending | Select-Object -First 1
    if (-not $sdk) { throw 'Install a stable .NET 10 SDK before collecting Travel coverage.' }
    $sdkDll = Join-Path $sdk.Root $sdk.Version 'dotnet.dll'
    $manifest = Get-Content -Raw -LiteralPath '.config/dotnet-tools.json' | ConvertFrom-Json
    $coverletVersion = $manifest.tools.'coverlet.console'.version

    # A new directory prevents reuse of coverage from a different run.
    New-Item -ItemType Directory -Path $out | Out-Null
    Invoke-DotNet $sdkDll tool restore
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
        $options = @($sdkDll, 'tool', 'run', 'coverlet', $assembly, '--target', 'dotnet',
            '--targetargs', $targetArgs, '--output', $stem, '--format', 'json',
            '--format', 'cobertura')
        foreach ($module in $assemblies) { $options += @('--include', "[$module]*") }
        if ($previous) { $options += @('--merge-with', $previous) }
        Invoke-DotNet @options
        $previous = "$stem.json"
        $report = Get-Content -Raw -LiteralPath "$stem.cobertura.xml"
        if (-not (Test-Path -LiteralPath $previous -PathType Leaf)) {
            throw "Missing Coverlet JSON for $name."
        }
        [xml] $trx = Get-Content -Raw -LiteralPath (Join-Path $out "$name.trx")
        $results = $trx.TestRun.Results.UnitTestResult
        $passed = @($results | Where-Object outcome -eq 'Passed').Count
        $skipped = @($results | Where-Object outcome -eq 'NotExecuted').Count
        if ($passed -eq 0 -or $passed + $skipped -ne @($results).Count) {
            throw "$name did not complete successfully with tests executed."
        }
        $testResults[$name] = @{ passed = $passed; skipped = $skipped }
    }

    $packages = @($report.coverage.packages.package.name | Sort-Object)
    if (Compare-Object @($assemblies | Sort-Object) $packages -CaseSensitive) {
        throw "Unexpected coverage packages: $($packages -join ', ')."
    }
    if ((Get-CleanHead) -cne $head) { throw 'Travel HEAD changed during coverage collection.' }

    $receipt = Join-Path $out 'coverage-receipt.json'
    [ordered]@{
        schemaVersion = 1
        repository = 'Jamula/Travel'
        commitOid = $head
        classification = 'LOCAL_SYNTHETIC_NOT_LIVE'
        completedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        producer = @{ tool = 'coverlet.console'; version = $coverletVersion; dotnetSdk = $sdk.Version.ToString() }
        configuration = 'Release'
        assemblies = $packages
        cobertura = [IO.Path]::GetFileName("$stem.cobertura.xml")
        tests = $testResults
        lines = @{ covered = [long] $report.coverage.'lines-covered'; total = [long] $report.coverage.'lines-valid' }
        branches = @{ covered = [long] $report.coverage.'branches-covered'; total = [long] $report.coverage.'branches-valid' }
        floorPercent = 95
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $receipt -Encoding utf8

    Write-Output "Coverage receipt: $receipt"
    & "$PSScriptRoot/verify.ps1" -Receipt $receipt -ExpectedCommit $head
} finally {
    Pop-Location
}
