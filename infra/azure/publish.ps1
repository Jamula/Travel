$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$web = Join-Path $root 'artifacts\azure\web'
$api = Join-Path $root 'artifacts\azure\api'
if ($env:RESOLVED_SHA) { $commit = $env:RESOLVED_SHA } else {
  $commit = git -C $root rev-parse HEAD
  if ($LASTEXITCODE -ne 0) { throw 'Unable to identify the Azure package commit.' }
}
if ($commit -notmatch '^[0-9a-fA-F]{64}$') { throw 'A 64-character commit SHA is required for Azure packages.' }
$commit = $commit.ToLowerInvariant()

dotnet publish (Join-Path $root 'src\Travel.Web\Travel.Web.csproj') --configuration Release --output $web "-p:InformationalVersion=1.0.0+$commit" '-p:IncludeSourceRevisionInInformationalVersion=false'
if ($LASTEXITCODE -ne 0) { throw 'Travel web publish failed.' }

dotnet publish (Join-Path $root 'src\Travel.Azure\Travel.Azure.csproj') --configuration Release --output $api "-p:InformationalVersion=1.0.0+$commit" '-p:IncludeSourceRevisionInInformationalVersion=false'
if ($LASTEXITCODE -ne 0) { throw 'Travel Functions publish failed.' }

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'staticwebapp.config.json') -Destination (Join-Path $web 'wwwroot')
$build = @{ buildId = $commit } | ConvertTo-Json -Compress
$build | Set-Content -LiteralPath (Join-Path $web 'wwwroot\build.json') -Encoding utf8NoBOM
$build | Set-Content -LiteralPath (Join-Path $api 'build.json') -Encoding utf8NoBOM
