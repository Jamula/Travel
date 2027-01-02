#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $Receipt,
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string] $ExpectedCommit,
    [string] $ExpectedRun,
    [switch] $CurrentRun,
    [string] $ExpectedProducerRun,
    [string] $ExpectedProducerAttempt,
    [string] $ExpectedProducerJob,
    [switch] $CurrentProducer
)

$ErrorActionPreference = 'Stop'
$ExpectedCommit = $ExpectedCommit.ToLowerInvariant()
$supportedEvents = @('push', 'pull_request', 'workflow_dispatch')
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
if ($data.coverlet -isnot [string] -or $data.coverlet -cnotmatch '^[A-Za-z0-9][A-Za-z0-9_.-]*\.json$') {
    throw 'Missing or invalid Coverlet report filename.'
}
$coverlet = Join-Path (Split-Path -Parent $Receipt) $data.coverlet
if (-not (Test-Path -LiteralPath $coverlet -PathType Leaf)) { throw 'Missing Coverlet coverage report.' }
if ($data.coverletSha256 -isnot [string] -or $data.coverletSha256 -notmatch '^[0-9a-fA-F]{64}$') {
    throw 'Missing or invalid Coverlet coverage report SHA-256.'
}
if ((Get-FileHash -LiteralPath $coverlet -Algorithm SHA256).Hash -ine $data.coverletSha256) {
    throw 'Stale Coverlet coverage report: SHA-256 does not match the receipt.'
}
try { $modules = Get-Content -Raw -LiteralPath $coverlet | ConvertFrom-Json -AsHashtable }
catch { throw "Invalid Coverlet coverage report JSON: $($_.Exception.Message)" }
$testProjects = @($assemblies | ForEach-Object { "$_.Tests" })
if ($data.tests -isnot [hashtable] -or (Compare-Object $testProjects @($data.tests.Keys | Sort-Object) -CaseSensitive)) {
    throw 'Missing or invalid coverage test results.'
}
foreach ($project in $testProjects) {
    $expected = $data.tests[$project]
    if ($expected -isnot [hashtable] -or
        ($expected.passed -isnot [int] -and $expected.passed -isnot [long]) -or $expected.passed -le 0 -or
        ($expected.skipped -isnot [int] -and $expected.skipped -isnot [long]) -or $expected.skipped -lt 0 -or
        $expected.trxSha256 -isnot [string] -or $expected.trxSha256 -notmatch '^[0-9a-fA-F]{64}$') {
        throw "Missing or invalid coverage test results for $project."
    }
    $trx = Join-Path (Split-Path -Parent $Receipt) "$project.trx"
    if (-not (Test-Path -LiteralPath $trx -PathType Leaf)) { throw "Missing TRX test report for $project." }
    if ((Get-FileHash -LiteralPath $trx -Algorithm SHA256).Hash -ine $expected.trxSha256) {
        throw "Stale TRX test report for ${project}: SHA-256 does not match the receipt."
    }
    try { [xml] $testRun = Get-Content -Raw -LiteralPath $trx }
    catch { throw "Invalid TRX test report for ${project}: $($_.Exception.Message)" }
    $root = $testRun.DocumentElement
    if ($root.LocalName -cne 'TestRun') { throw "Invalid TRX test report for $project." }
    $summaries = $root.SelectNodes('*[local-name()="ResultSummary"]')
    if ($summaries.Count -ne 1 -or $summaries[0].GetAttribute('outcome') -cne 'Completed') {
        throw "TRX test run did not complete successfully for $project."
    }
    foreach ($info in $summaries[0].SelectNodes('*[local-name()="RunInfos"]/*[local-name()="RunInfo"]')) {
        if ($info.GetAttribute('outcome') -cnotin @('Warning', 'Informational')) {
            throw "TRX test run reported an error for $project."
        }
    }
    $outcomes = @($root.SelectNodes('*[local-name()="Results"]/*[local-name()="UnitTestResult"]') |
        ForEach-Object { $_.GetAttribute('outcome') })
    $passed = @($outcomes | Where-Object { $_ -ceq 'Passed' }).Count
    $skipped = @($outcomes | Where-Object { $_ -ceq 'NotExecuted' }).Count
    if ($passed -ne $expected.passed -or $skipped -ne $expected.skipped -or $passed + $skipped -ne $outcomes.Count) {
        throw "Inconsistent TRX test results for $project."
    }
    $counters = $summaries[0].SelectNodes('*[local-name()="Counters"]')
    if ($counters.Count -ne 1) { throw "Missing or duplicate TRX summary counters for $project." }
    $counter = $counters[0]
    if ($counter.GetAttribute('total') -cne "$($outcomes.Count)" -or
        $counter.GetAttribute('executed') -cne "$passed" -or $counter.GetAttribute('passed') -cne "$passed" -or
        $counter.GetAttribute('failed') -cne '0') {
        throw "Inconsistent TRX summary counters for $project."
    }
    # The pinned TRX logger can report zero here even with NotExecuted results.
    if ($counter.HasAttribute('notExecuted') -and $counter.GetAttribute('notExecuted') -cnotin @('0', "$skipped")) {
        throw "Inconsistent TRX summary counters for $project."
    }
    foreach ($field in 'error', 'timeout', 'aborted', 'inconclusive', 'passedButRunAborted', 'notRunnable', 'disconnected', 'inProgress', 'pending') {
        if ($counter.HasAttribute($field) -and $counter.GetAttribute($field) -cne '0') {
            throw "Inconsistent TRX summary counters for $project."
        }
    }
}
if ($data.assemblyBranches -isnot [hashtable] -or
    (Compare-Object $assemblies @($data.assemblyBranches.Keys | Sort-Object) -CaseSensitive)) {
    throw 'Missing or invalid receipt assembly branch counts.'
}
foreach ($assembly in $assemblies) {
    $count = $data.assemblyBranches[$assembly]
    if ($count -isnot [hashtable] -or
        ($count.covered -isnot [int] -and $count.covered -isnot [long]) -or
        ($count.total -isnot [int] -and $count.total -isnot [long]) -or
        $count.total -lt 0 -or $count.covered -lt 0 -or $count.covered -gt $count.total) {
        throw "Missing or invalid receipt assembly branch counts for $assembly."
    }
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
    $parsed = 0.0
    if ($value -is [string] -and $value -cmatch '^(0(\.\d+)?|1(\.0+)?)$' -and
        [double]::TryParse($value, [Globalization.NumberStyles]::AllowDecimalPoint, [Globalization.CultureInfo]::InvariantCulture, [ref] $parsed)) {
        return $parsed
    }
    throw 'Expected Cobertura coverage rate.'
}

function Get-BranchCovered($rate, $total, $knownCovered = $null) {
    if ($null -eq $knownCovered) { throw 'Missing exact Coverlet branch coverage count.' }
    $truncated = if ($total -gt 0) { ([Math]::Floor(([double] $knownCovered / [double] $total) * 10000) / 100) / 100 } else { 0.0 }
    if ($total -gt 0 -and [Math]::Abs($rate - $truncated) -gt 0.000000000001D) {
        throw 'Invalid Cobertura branch coverage rate.'
    }
    return $knownCovered
}

function Get-LineDetail($nodes, [switch] $AllowDuplicate) {
    $detail = @{ lines = @{ covered = 0L; total = 0L }; branches = @{ covered = 0L; total = 0L }; byNumber = @{} }
    foreach ($line in $nodes) {
        $number = Get-RawInteger $line.GetAttribute('number')
        $hits = Get-RawInteger $line.GetAttribute('hits')
        if ($number -le 0 -or ($detail.byNumber.ContainsKey($number) -and -not $AllowDuplicate)) { throw 'Invalid or duplicate Cobertura coverage line.' }
        $branch = $line.GetAttribute('branch')
        $condition = $line.GetAttribute('condition-coverage')
        $branchCovered = $null
        $branchTotal = $null
        $conditions = @{}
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
            foreach ($element in $line.SelectNodes('conditions/condition')) {
                $offset = Get-RawInteger $element.GetAttribute('number')
                $coverage = $element.GetAttribute('coverage')
                if ($conditions.ContainsKey($offset) -or $coverage -isnot [string] -or
                    $coverage -cnotmatch '^(\d+(\.\d+)?)%$') { throw 'Invalid Cobertura branch condition detail.' }
                $percentage = [decimal]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture)
                if ($percentage -gt 100) { throw 'Invalid Cobertura branch condition detail.' }
                $conditions[$offset] = $percentage
            }
        }
        if (-not $detail.byNumber.ContainsKey($number)) { $detail.byNumber[$number] = [Collections.Generic.List[object]]::new() }
        $detail.byNumber[$number].Add(@{ hits = $hits; branchCovered = $branchCovered; branchTotal = $branchTotal; conditions = $conditions })
        $detail.lines.total++
        if ($hits -gt 0) { $detail.lines.covered++ }
    }
    return $detail
}

function Test-LineMultiplicity($classEntries, $methodEntries) {
    if ($classEntries.Count -ne $methodEntries.Count) { throw 'Inconsistent Cobertura class coverage lines.' }
    $counts = @{}
    foreach ($entry in $methodEntries) {
        $key = Get-LineMultiplicityKey $entry
        $counts[$key]++
    }
    foreach ($entry in $classEntries) {
        $key = Get-LineMultiplicityKey $entry
        if (-not $counts.ContainsKey($key) -or $counts[$key] -le 0) { throw 'Inconsistent Cobertura class coverage lines.' }
        $counts[$key]--
    }
}

function Get-LineMultiplicityKey($entry) {
    $conditions = @($entry.conditions.Keys | Sort-Object | ForEach-Object {
        "$_=$($entry.conditions[$_].ToString('G29', [Globalization.CultureInfo]::InvariantCulture))"
    }) -join ','
    return "$($entry.hits)|$($entry.branchCovered)|$($entry.branchTotal)|$conditions"
}

function Get-DocumentKey($path, $assembly) {
    if ($path -isnot [string] -or [string]::IsNullOrWhiteSpace($path)) { throw 'Missing or invalid coverage document.' }
    $path = $path.Replace('\', '/').TrimStart('/')
    $marker = "$assembly/"
    $index = $path.LastIndexOf($marker, [StringComparison]::OrdinalIgnoreCase)
    if ($index -ge 0 -and ($index -eq 0 -or $path[$index - 1] -eq '/')) { return $path.Substring($index) }
    if ($path.StartsWith('src/', [StringComparison]::OrdinalIgnoreCase)) { return $path.Substring(4) }
    return $path
}

function Get-MethodKey($document, $class, $method, $signature) {
    if ($class -isnot [string] -or [string]::IsNullOrWhiteSpace($class) -or
        $method -isnot [string] -or [string]::IsNullOrWhiteSpace($method)) { throw 'Missing or invalid coverage method identity.' }
    if ($signature -isnot [string]) { $signature = '()' }
    if (-not $signature) { $signature = '()' }
    return "$document|$class|$method|$signature"
}

function Get-CoberturaMethodKey($key, $rawMethods) {
    if ($rawMethods.ContainsKey($key)) { return $key }
    $suffix = '|(System.Runtime.InteropServices.InAttribute))'
    if (-not $key.EndsWith($suffix, [StringComparison]::Ordinal)) { return $key }
    $prefix = $key.Substring(0, $key.Length - $suffix.Length) + '|'
    $candidates = @($rawMethods.Keys | Where-Object {
        $_.StartsWith($prefix, [StringComparison]::Ordinal) -and
        $_.Substring($prefix.Length) -cmatch '^\([^,()]+& modreq\(System\.Runtime\.InteropServices\.InAttribute\)\)$'
    })
    if ($candidates.Count -gt 1) { throw "Ambiguous Coverlet coverage method: $key." }
    if ($candidates.Count -eq 1) { return $candidates[0] }
    return $key
}

function Get-RawMethodIdentity($key) {
    if ($key -isnot [string]) { throw 'Missing or invalid Coverlet method identity.' }
    $index = $key.IndexOf('::', [StringComparison]::Ordinal)
    if ($index -lt 0) { throw 'Missing or invalid Coverlet method identity.' }
    $tail = $key.Substring($index + 2)
    $open = $tail.IndexOf('(')
    if ($open -le 0 -or -not $tail.EndsWith(')')) { throw 'Missing or invalid Coverlet method identity.' }
    return @{ name = $tail.Substring(0, $open); signature = $tail.Substring($open) }
}

function Get-RawClassBranches($raw, $key) {
    if ($raw.classes.ContainsKey($key)) { return $raw.classes[$key] }
    if ($key -match '^([^|]+)\|\|(.+)$') {
        $assembly = $Matches[1]
        $class = $Matches[2]
        $count = $null
        foreach ($rawKey in $raw.classes.Keys) {
            if ($rawKey.StartsWith("$assembly|") -and $rawKey.EndsWith("|$class")) {
                if (-not $count) { $count = @{ covered = 0L; total = 0L } }
                $count.covered += $raw.classes[$rawKey].covered
                $count.total += $raw.classes[$rawKey].total
            }
        }
        if ($count) { return $count }
    }
    throw "Missing exact Coverlet class branch coverage: $key."
}

function Get-CoberturaDetail($report, $raw) {
    $detail = @{ lines = @{ covered = 0L; total = 0L }; branches = @{ covered = 0L; total = 0L }; assemblies = @{}; assemblyLines = @{}; methods = @{}; hidden = @{} }
    foreach ($package in $report.coverage.packages.package) {
        $classes = @($package.SelectNodes('classes/class'))
        if (-not $classes.Count) { throw "Missing or invalid Cobertura coverage detail for $($package.name)." }
        $packageLines = 0L
        $packageCoveredLines = 0L
        $packageBranches = 0L
        $packageBranchCovered = 0L
        foreach ($class in $classes) {
            $methods = @($class.SelectNodes('methods/method'))
            $document = if ($class.HasAttribute('filename')) { Get-DocumentKey $class.GetAttribute('filename') $package.name } else { $null }
            $classKey = "$($package.name)|$document|$($class.GetAttribute('name'))"
            $classLines = Get-LineDetail @($class.SelectNodes('lines/line')) -AllowDuplicate
            $methodLines = @{}
            $methodComplexity = 0L
            $complexities = 0
            $methodBranches = @{ covered = 0L; total = 0L }
            $methodRawBranches = @{ covered = 0L; total = 0L }
            foreach ($method in $methods) {
                $methodDetail = Get-LineDetail @($method.SelectNodes('lines/line'))
                $key = Get-MethodKey $document $class.GetAttribute('name') $method.GetAttribute('name') $method.GetAttribute('signature')
                $key = "$($package.name)|$key"
                # Coverlet 6.0.4 truncates a single in-parameter signature in Cobertura but preserves it in JSON.
                $key = Get-CoberturaMethodKey $key $raw.methods
                if ($detail.methods.ContainsKey($key)) { throw 'Duplicate Cobertura coverage method identity.' }
                $detail.methods[$key] = @{ lines = $methodDetail.byNumber; hidden = @{ covered = 0L; total = 0L } }
                if (-not $raw.methods.ContainsKey($key)) { throw "Missing Coverlet coverage method: $key." }
                $rawMethod = $raw.methods[$key].all
                $methodRawBranches.covered += $rawMethod.covered
                $methodRawBranches.total += $rawMethod.total
                foreach ($number in $methodDetail.byNumber.Keys) {
                    if (-not $methodLines.ContainsKey($number)) { $methodLines[$number] = [Collections.Generic.List[object]]::new() }
                    foreach ($line in $methodDetail.byNumber[$number]) { $methodLines[$number].Add($line) }
                }
                if ($method.HasAttribute('complexity')) {
                    $complexities++
                    $complexity = Get-RawInteger $method.GetAttribute('complexity')
                    $methodComplexity += $complexity
                    $branches = if ($complexity -gt 1) { $complexity } else { 0L }
                    if ($methodDetail.branches.total -gt $branches) { throw 'Inconsistent Cobertura method branch coverage detail.' }
                    if ($branches -ne $rawMethod.total) { throw 'Inconsistent Cobertura method branch coverage total.' }
                    $covered = $rawMethod.covered
                    if ($branches -gt 0 -and $method.HasAttribute('branch-rate')) {
                        $null = Get-BranchCovered (Get-Rate $method.GetAttribute('branch-rate')) $branches $covered
                    } elseif ($methodDetail.branches.total -ne $branches) {
                        throw 'Missing Cobertura method branch coverage detail.'
                    }
                    if ($covered -lt $methodDetail.branches.covered -or
                        $covered -gt $methodDetail.branches.covered + $branches - $methodDetail.branches.total) {
                        throw 'Inconsistent Cobertura method branch coverage detail.'
                    }
                    $detail.methods[$key].hidden.covered = $covered - $methodDetail.branches.covered
                    $detail.methods[$key].hidden.total = $branches - $methodDetail.branches.total
                    $methodBranches.covered += $covered
                    $methodBranches.total += $branches
                }
            }
            if ($complexities -and $complexities -ne $methods.Count) { throw 'Missing Cobertura method branch complexity.' }
            if ($classLines.lines.total) {
                $lineDetail = $classLines
                foreach ($number in $methodLines.Keys) {
                    if (-not $classLines.byNumber.ContainsKey($number)) { throw 'Inconsistent Cobertura class coverage lines.' }
                    Test-LineMultiplicity $classLines.byNumber[$number] $methodLines[$number]
                }
                if ($methodLines.Count -and $classLines.byNumber.Count -ne $methodLines.Count) {
                    throw 'Inconsistent Cobertura class coverage lines.'
                }
            } else {
                $lineDetail = @{ lines = @{ covered = 0L; total = 0L }; branches = @{ covered = 0L; total = 0L } }
                foreach ($entries in $methodLines.Values) {
                    foreach ($line in $entries) {
                        $lineDetail.lines.total++
                        if ($line.hits -gt 0) { $lineDetail.lines.covered++ }
                        if ($null -ne $line.branchTotal) {
                            $lineDetail.branches.total += $line.branchTotal
                            $lineDetail.branches.covered += $line.branchCovered
                        }
                    }
                }
            }
            $packageLines += $lineDetail.lines.total
            $packageCoveredLines += $lineDetail.lines.covered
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
                        $rawClass = Get-RawClassBranches $raw $classKey
                        $extraCovered = $rawClass.covered - $methodRawBranches.covered
                        if ($rawClass.total - $methodRawBranches.total -ne $extra) { throw 'Inconsistent Cobertura class branch coverage total.' }
                        if ($extraCovered -lt 0 -or $extraCovered -gt $extra) { throw 'Inconsistent Cobertura class branch coverage detail.' }
                        $classCovered = $branches.covered + $extraCovered
                        $null = Get-BranchCovered (Get-Rate $class.GetAttribute('branch-rate')) ($branches.total + $extra) $classCovered
                        $branches.covered += $extraCovered
                        $branches.total += $extra
                        $detail.hidden[$classKey] = @{ covered = $extraCovered; total = $extra }
                    }
                }
            } elseif (-not $methods.Count -and -not $branches.total -and $class.HasAttribute('complexity') -and
                $class.HasAttribute('branch-rate')) {
                # Coverlet emits branch-only compiler-generated methods as a class with complexity and a rate.
                $branches.total = Get-RawInteger $class.GetAttribute('complexity')
                if ($branches.total -gt 1) {
                    $rawClass = Get-RawClassBranches $raw $classKey
                    if ($rawClass.total -ne $branches.total) { throw 'Inconsistent Cobertura class branch coverage total.' }
                    $branches.covered = Get-BranchCovered (Get-Rate $class.GetAttribute('branch-rate')) $branches.total $rawClass.covered
                }
                elseif ($branches.total -eq 1) { $branches.total = 0 }
                if ($branches.total -gt 0) { $detail.hidden[$classKey] = @{ covered = $branches.covered; total = $branches.total } }
            }
            if ($branches.total -gt 0 -and $class.HasAttribute('branch-rate')) {
                $null = Get-BranchCovered (Get-Rate $class.GetAttribute('branch-rate')) $branches.total $branches.covered
            }
            $packageBranches += $branches.total
            $packageBranchCovered += $branches.covered
            $detail.branches.covered += $branches.covered
            $detail.branches.total += $branches.total
        }
        if (-not $packageLines) { throw "Missing or invalid Cobertura coverage detail for $($package.name)." }
        $detail.assemblies[$package.name] = @{ covered = $packageBranchCovered; total = $packageBranches }
        $detail.assemblyLines[$package.name] = @{ covered = $packageCoveredLines; total = $packageLines }
    }
    return $detail
}

function Get-CoverletCounts($modules) {
    if ($modules -isnot [hashtable]) { throw 'Missing or invalid Coverlet JSON modules.' }
    $expected = @($assemblies | ForEach-Object { "$_.dll" } | Sort-Object)
    if (Compare-Object $expected @($modules.Keys | Sort-Object) -CaseSensitive) { throw 'Missing or invalid Coverlet JSON assemblies.' }
    $counts = @{ methods = @{}; classes = @{} }
    foreach ($assembly in $assemblies) {
        $module = $modules["$assembly.dll"]
        if ($module -isnot [hashtable] -or -not $module.Count) { throw "Missing or invalid Coverlet JSON detail for $assembly." }
        $count = @{ lines = @{ covered = 0L; total = 0L }; branches = @{ covered = 0L; total = 0L } }
        $methods = 0
        foreach ($documentPath in $module.Keys) {
            $document = $module[$documentPath]
            if ($document -isnot [hashtable]) { throw "Missing or invalid Coverlet JSON detail for $assembly." }
            $documentKey = Get-DocumentKey $documentPath $assembly
            foreach ($className in $document.Keys) {
                $class = $document[$className]
                if ($class -isnot [hashtable]) { throw "Missing or invalid Coverlet JSON detail for $assembly." }
                $classKey = "$assembly|$documentKey|$className"
                if (-not $counts.classes.ContainsKey($classKey)) { $counts.classes[$classKey] = @{ covered = 0L; total = 0L } }
                foreach ($methodKey in $class.Keys) {
                    $method = $class[$methodKey]
                    if ($method -isnot [hashtable] -or -not $method.Contains('Lines') -or $method.Lines -isnot [hashtable]) {
                        throw "Missing or invalid Coverlet JSON line detail for $assembly."
                    }
                    if (-not $method.Contains('Branches') -or $method.Branches -isnot [array]) {
                        throw "Missing or invalid Coverlet JSON branch detail for $assembly."
                    }
                    $methods++
                    $identity = Get-RawMethodIdentity $methodKey
                    $key = "$assembly|$(Get-MethodKey $documentKey $className $identity.name $identity.signature)"
                    if ($counts.methods.ContainsKey($key)) { throw "Duplicate Coverlet coverage method identity for $assembly." }
                    $entry = @{ lines = @{}; branches = @{}; hidden = @{ covered = 0L; total = 0L }; all = @{ covered = 0L; total = 0L }; class = $classKey }
                    $counts.methods[$key] = $entry
                    foreach ($line in $method.Lines.Keys) {
                        $hits = $method.Lines[$line]
                        if ($line -isnot [string] -or $line -cnotmatch '^[1-9]\d*$' -or
                            ($hits -isnot [int] -and $hits -isnot [long]) -or $hits -lt 0) {
                            throw "Missing or invalid Coverlet JSON line detail for $assembly."
                        }
                        $entry.lines[[long] $line] = $hits
                        $count.lines.total++
                        if ($hits -gt 0) { $count.lines.covered++ }
                    }
                    $identities = @{}
                    foreach ($branch in $method.Branches) {
                        if ($branch -isnot [hashtable] -or -not $branch.Contains('Hits') -or
                            ($branch.Hits -isnot [int] -and $branch.Hits -isnot [long]) -or $branch.Hits -lt 0) {
                            throw "Missing or invalid Coverlet JSON branch detail for $assembly."
                        }
                        foreach ($field in @('Line', 'Offset', 'EndOffset', 'Path', 'Ordinal')) {
                            if (-not $branch.Contains($field) -or ($branch[$field] -isnot [int] -and $branch[$field] -isnot [long]) -or $branch[$field] -lt 0) {
                                throw "Missing or invalid Coverlet JSON branch identity for $assembly."
                            }
                        }
                        $identity = "$($branch.Line)|$($branch.Offset)|$($branch.EndOffset)|$($branch.Path)|$($branch.Ordinal)"
                        if ($identities.ContainsKey($identity)) { throw "Duplicate Coverlet JSON branch identity for $assembly." }
                        $identities[$identity] = $true
                        $count.branches.total++
                        $entry.all.total++
                        $counts.classes[$classKey].total++
                        if ($branch.Hits -gt 0) {
                            $count.branches.covered++
                            $entry.all.covered++
                            $counts.classes[$classKey].covered++
                        }
                        if (-not $entry.lines.ContainsKey([long] $branch.Line)) {
                            $entry.hidden.total++
                            if ($branch.Hits -gt 0) { $entry.hidden.covered++ }
                        } else {
                            $groupKey = "$($branch.Line)|$($branch.Offset)"
                            if (-not $entry.branches.ContainsKey($groupKey)) { $entry.branches[$groupKey] = @{ covered = 0L; total = 0L } }
                            $entry.branches[$groupKey].total++
                            if ($branch.Hits -gt 0) { $entry.branches[$groupKey].covered++ }
                        }
                    }
                }
            }
        }
        if (-not $methods) { throw "Missing or invalid Coverlet JSON detail for $assembly." }
        $counts[$assembly] = $count
    }
    return $counts
}

function Test-MethodCoverage($xml, $raw) {
    $hidden = @{}
    foreach ($key in @($xml.methods.Keys | Sort-Object)) {
        if (-not $raw.methods.ContainsKey($key)) { throw "Missing Coverlet coverage method: $key." }
    }
    foreach ($key in @($raw.methods.Keys | Sort-Object)) {
        $method = $raw.methods[$key]
        if (-not $xml.methods.ContainsKey($key)) {
            if ($method.lines.Count) { throw "Missing Cobertura coverage method: $key." }
            if ($method.hidden.total) {
                if (-not $hidden.ContainsKey($method.class)) { $hidden[$method.class] = @{ covered = 0L; total = 0L } }
                $hidden[$method.class].covered += $method.hidden.covered
                $hidden[$method.class].total += $method.hidden.total
            }
            continue
        }
        $expected = $xml.methods[$key]
        if ($expected.lines.Count -ne $method.lines.Count) { throw "Stale Cobertura method line counts: $key." }
        foreach ($number in @($expected.lines.Keys | Sort-Object)) {
            if (-not $method.lines.ContainsKey($number) -or $expected.lines[$number].Count -ne 1 -or
                $expected.lines[$number][0].hits -ne $method.lines[$number]) {
                throw "Stale Cobertura method line hits: $key line $number."
            }
        }
        foreach ($number in @($method.lines.Keys | Sort-Object)) {
            if (-not $expected.lines.ContainsKey($number)) { throw "Stale Cobertura method line counts: $key line $number." }
        }
        $expectedGroups = @{}
        foreach ($number in $expected.lines.Keys) {
            $line = $expected.lines[$number][0]
            foreach ($offset in $line.conditions.Keys) { $expectedGroups["$number|$offset"] = $line.conditions[$offset] }
        }
        if ($expectedGroups.Count -ne $method.branches.Count) { throw "Stale Cobertura method branch identities: $key." }
        foreach ($group in @($expectedGroups.Keys | Sort-Object { [long] ($_.Split('|')[0]) }, { [long] ($_.Split('|')[1]) })) {
            if (-not $method.branches.ContainsKey($group)) { throw "Stale Cobertura method branch identities: $key." }
            $count = $method.branches[$group]
            if ([Math]::Abs(100 * [decimal] $count.covered / $count.total - $expectedGroups[$group]) -gt 0.01D) {
                throw "Stale Cobertura method branch hits: $key branch $group."
            }
        }
        foreach ($number in @($expected.lines.Keys | Sort-Object)) {
            $line = $expected.lines[$number][0]
            if ($null -eq $line.branchTotal) { continue }
            $count = @{ covered = 0L; total = 0L }
            foreach ($group in $method.branches.Keys) {
                if ($group.StartsWith("$number|")) {
                    $count.covered += $method.branches[$group].covered
                    $count.total += $method.branches[$group].total
                }
            }
            if ($count.covered -ne $line.branchCovered -or $count.total -ne $line.branchTotal) {
                throw "Stale Cobertura method source-line branch hits: $key line $number."
            }
        }
        if ($expected.hidden.covered -ne $method.hidden.covered -or $expected.hidden.total -ne $method.hidden.total) {
            throw "Stale Cobertura method line-less branch counts: $key."
        }
    }
    foreach ($key in $xml.hidden.Keys) {
        $count = $hidden[$key]
        if (-not $count -and $key -match '^([^|]+)\|\|(.+)$') {
            $assembly = $Matches[1]
            $class = $Matches[2]
            foreach ($rawKey in $hidden.Keys) {
                if ($rawKey.StartsWith("$assembly|") -and $rawKey.EndsWith("|$class")) {
                    if (-not $count) { $count = @{ covered = 0L; total = 0L } }
                    $count.covered += $hidden[$rawKey].covered
                    $count.total += $hidden[$rawKey].total
                }
            }
        }
        if (-not $count -or $count.covered -ne $xml.hidden[$key].covered -or $count.total -ne $xml.hidden[$key].total) {
            throw "Stale Cobertura class line-less branch counts: $key."
        }
    }
    foreach ($key in $hidden.Keys) {
        if (-not $xml.hidden.ContainsKey($key)) {
            $first = $key.IndexOf('|')
            $second = if ($first -ge 0) { $key.IndexOf('|', $first + 1) } else { -1 }
            if ($second -lt 0 -or -not $xml.hidden.ContainsKey("$($key.Substring(0, $first))||$($key.Substring($second + 1))")) {
                throw "Missing Cobertura class line-less branch detail: $key."
            }
        }
    }
}

function Get-RunMetadata {
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_SERVER_URL -cne 'https://github.com' -or
        $env:GITHUB_REPOSITORY -cne 'Jamula/Travel' -or $env:GITHUB_RUN_ID -notmatch '^[1-9]\d*$' -or
        $env:GITHUB_RUN_ATTEMPT -notmatch '^[1-9]\d*$' -or -not $env:GITHUB_WORKFLOW -or
        -not $env:GITHUB_JOB -or $env:GITHUB_EVENT_NAME -cnotin $supportedEvents -or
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
        $run.event -isnot [string] -or $run.event -cnotin $supportedEvents -or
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
        } elseif ($key -eq 'event') {
            if ($expected[$key] -isnot [string] -or $expected[$key] -cnotin $supportedEvents -or $expected[$key] -cne $data.run[$key]) {
                throw 'Missing or stale GitHub Actions coverage provenance.'
            }
        } elseif ($expected[$key] -isnot [string] -or $expected[$key] -cne $data.run[$key]) {
            throw 'Missing or stale GitHub Actions coverage provenance.'
        }
    }
}

$producerFields = @(@('ExpectedProducerRun', 'ExpectedProducerAttempt', 'ExpectedProducerJob') |
    Where-Object { $PSBoundParameters.ContainsKey($_) })
if ($CurrentProducer) { $CurrentRun = $true }
if ($CurrentRun -and ($PSBoundParameters.ContainsKey('ExpectedRun') -or $producerFields.Count)) {
    throw 'Use either ExpectedRun or CurrentRun, not both.'
}
if ($producerFields.Count -and $PSBoundParameters.ContainsKey('ExpectedRun')) {
    throw 'Use either ExpectedRun or producer fields, not both.'
}
$producerExpected = @{}
if ($producerFields.Count) {
    if ($PSBoundParameters.ContainsKey('ExpectedProducerRun')) {
        if ($ExpectedProducerRun -cnotmatch '^[1-9]\d*$') { throw 'Invalid expected GitHub Actions coverage producer.' }
        $producerExpected.id = $ExpectedProducerRun
    }
    if ($PSBoundParameters.ContainsKey('ExpectedProducerAttempt')) {
        $attempt = 0L
        if ($ExpectedProducerAttempt -cnotmatch '^[1-9]\d*$' -or -not [long]::TryParse($ExpectedProducerAttempt, [ref] $attempt)) {
            throw 'Invalid expected GitHub Actions coverage producer.'
        }
        $producerExpected.attempt = $attempt
    }
    if ($PSBoundParameters.ContainsKey('ExpectedProducerJob')) {
        if ($ExpectedProducerJob -cnotmatch '^[A-Za-z0-9_.-]+$') { throw 'Invalid expected GitHub Actions coverage producer.' }
        $producerExpected.job = $ExpectedProducerJob
    }
}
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
if ($CurrentRun -or $PSBoundParameters.ContainsKey('ExpectedRun') -or $producerFields.Count) {
    if ($data.classification -ceq 'LOCAL_SYNTHETIC_NOT_LIVE' -or $null -eq $data.run) {
        throw 'Missing or stale GitHub Actions coverage provenance.'
    }
    if ($CurrentRun) { Test-ExpectedRun (Get-RunMetadata) }
    elseif ($producerFields.Count) { Test-ExpectedRun $producerExpected }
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
$coverletCounts = Get-CoverletCounts $modules
try { $detail = Get-CoberturaDetail $report $coverletCounts }
catch { throw "Missing or invalid Cobertura coverage detail: $($_.Exception.Message)" }
$rawLines = @{ covered = 0L; total = 0L }
foreach ($assembly in $assemblies) {
    $rawLines.covered += $coverletCounts[$assembly].lines.covered
    $rawLines.total += $coverletCounts[$assembly].lines.total
}
if ($detail.lines.covered -ne $data.lines.covered -or $detail.lines.total -ne $data.lines.total) {
    throw 'Stale Cobertura lines coverage detail: does not match report totals.'
}
if ($rawLines.covered -ne $data.lines.covered -or $rawLines.total -ne $data.lines.total) {
    throw 'Stale Coverlet lines coverage counts: receipt does not match Coverlet.'
}
foreach ($assembly in $assemblies) {
    $rawCount = $coverletCounts[$assembly].branches
    $receiptCount = $data.assemblyBranches[$assembly]
    $xmlCount = $detail.assemblies[$assembly]
    if ($receiptCount.covered -ne $rawCount.covered -or $receiptCount.total -ne $rawCount.total) {
        throw "Stale receipt assembly branch counts for ${assembly}: does not match Coverlet."
    }
    if ($xmlCount.covered -ne $rawCount.covered -or $xmlCount.total -ne $rawCount.total) {
        throw "Stale Cobertura assembly branch counts for ${assembly}: does not match Coverlet."
    }
    $rawLineCount = $coverletCounts[$assembly].lines
    $xmlLineCount = $detail.assemblyLines[$assembly]
    if ($xmlLineCount.covered -ne $rawLineCount.covered -or $xmlLineCount.total -ne $rawLineCount.total) {
        throw "Stale Cobertura assembly line counts for ${assembly}: does not match Coverlet."
    }
}
Test-MethodCoverage $detail $coverletCounts
if ($detail.branches.covered -ne $data.branches.covered -or $detail.branches.total -ne $data.branches.total) {
    throw 'Stale Cobertura branches coverage detail: does not match report totals.'
}
if ($below) {
    throw "Coverage below 95% for $($below -join ' and ')."
}
