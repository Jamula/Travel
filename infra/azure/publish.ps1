$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$web = Join-Path $root 'artifacts\azure\web'
$api = Join-Path $root 'artifacts\azure\api'

dotnet publish (Join-Path $root 'src\Travel.Web\Travel.Web.csproj') --configuration Release --output $web
if ($LASTEXITCODE -ne 0) { throw 'Travel web publish failed.' }

dotnet publish (Join-Path $root 'src\Travel.Azure\Travel.Azure.csproj') --configuration Release --output $api
if ($LASTEXITCODE -ne 0) { throw 'Travel Functions publish failed.' }

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'staticwebapp.config.json') -Destination (Join-Path $web 'wwwroot')
