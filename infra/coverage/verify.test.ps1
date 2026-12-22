#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$dir = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "travel-coverage-test-$([guid]::NewGuid())")
$receipt = Join-Path $dir.FullName 'fixture.json'
$head = 'a' * 64

function Test-Receipt($line, $branch, $commit, $expectedError) {
    if ($null -ne $line) {
        @{
            schemaVersion = 1
            repository = 'Jamula/Travel'
            commitOid = $commit
            floorPercent = 95
            assemblies = @('Travel.Web', 'Travel.Api', 'Travel.Azure')
            lines = @{ covered = $line; total = 10000 }
            branches = @{ covered = $branch; total = 10000 }
        } | ConvertTo-Json | Set-Content -LiteralPath $receipt
    }
    $failure = $null
    try { & "$PSScriptRoot/verify.ps1" -Receipt $receipt -ExpectedCommit $head }
    catch { $failure = $_.Exception.Message }
    if ($failure -cne $expectedError) {
        throw "Expected [$expectedError], got [$failure]."
    }
}

try {
    Test-Receipt $null $null $head 'Missing coverage receipt.'
    Test-Receipt 9500 9500 $head $null
    Test-Receipt 9499 9500 $head 'Coverage below 95% for lines.'
    Test-Receipt 9500 9499 $head 'Coverage below 95% for branches.'
    Test-Receipt 9500 $null $head 'Missing or invalid branches coverage counts.'
    $stale = 'b' * 64
    Test-Receipt 9500 9500 $stale "Stale coverage receipt: expected $head, got $stale."
} finally {
    if (Test-Path -LiteralPath $receipt) { Remove-Item -LiteralPath $receipt }
    Remove-Item -LiteralPath $dir.FullName
}
