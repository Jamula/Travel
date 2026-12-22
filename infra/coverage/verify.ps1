#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $Receipt,
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-f]{64}$')]
    [string] $ExpectedCommit
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Receipt -PathType Leaf)) {
    throw 'Missing coverage receipt.'
}
$data = Get-Content -Raw -LiteralPath $Receipt | ConvertFrom-Json -AsHashtable
if ($data.schemaVersion -ne 1 -or $data.repository -cne 'Jamula/Travel') {
    throw 'Invalid Travel coverage receipt.'
}
if ($data.commitOid -cne $ExpectedCommit) {
    throw "Stale coverage receipt: expected $ExpectedCommit, got $($data.commitOid)."
}
if ($data.floorPercent -ne 95) {
    throw 'Invalid Travel coverage floor.'
}
if (-not $data.assemblies -or
    (Compare-Object @('Travel.Api', 'Travel.Azure', 'Travel.Web') @($data.assemblies | Sort-Object) -CaseSensitive)) {
    throw 'Missing or invalid Travel coverage assemblies.'
}

$below = foreach ($metric in 'lines', 'branches') {
    $covered = $data[$metric].covered
    $total = $data[$metric].total
    if (($covered -isnot [long] -and $covered -isnot [int]) -or
        ($total -isnot [long] -and $total -isnot [int]) -or
        $total -le 0 -or $covered -lt 0 -or $covered -gt $total) {
        throw "Missing or invalid $metric coverage counts."
    }
    $percent = '{0:F2}' -f (100 * [decimal] $covered / $total)
    Write-Host "${metric}: $covered/$total ($percent%)"
    if (100 * [decimal] $covered -lt 95 * [decimal] $total) { $metric }
}
if ($below) {
    throw "Coverage below 95% for $($below -join ' and ')."
}
