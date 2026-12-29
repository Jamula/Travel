param(
    [string]$ResourceGroup = 'rg-travel',
    [string]$SiteName = 'travel-web',
    [string]$PreviewSiteName = 'travel-web-preview',
    [string]$CosmosAccountName,
    [string]$Database = 'travel',
    [string]$Container = 'data',
    [string]$PreviewContainer = 'preview-data',
    [string]$PreviewOrigin,
    [string[]]$AllowedOrigins = @('https://travel.jamula.net'),
    [string]$SettingsLockUri
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'app-settings-lock.ps1')
if ([string]::IsNullOrWhiteSpace($CosmosAccountName)) {
    $accounts = @(az cosmosdb list --resource-group $ResourceGroup --query '[].name' -o json | ConvertFrom-Json)
    if ($LASTEXITCODE -ne 0 -or $accounts.Count -ne 1) { throw 'Specify -CosmosAccountName when the resource group does not contain exactly one Cosmos account.' }
    $CosmosAccountName = $accounts[0]
}

$endpoint = az cosmosdb show --name $CosmosAccountName --resource-group $ResourceGroup --query documentEndpoint -o tsv
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($endpoint)) { throw 'Cosmos endpoint could not be resolved.' }

function Set-TravelSettings {
    param([string]$Name, [string]$DataContainer, [string[]]$Origins)
    $settings = @("Travel__DataProvider=cosmos", "Travel__CosmosEndpoint=$endpoint", "Travel__CosmosDatabase=$Database", "Travel__CosmosContainer=$DataContainer")
    $originKeys = @()
    for ($index = 0; $index -lt $Origins.Count; $index++) {
        $key = "Travel__AllowedOrigins__$index"
        $originKeys += $key
        $settings += "$key=$($Origins[$index])"
    }

    Invoke-TravelAppSettingsLock -ResourceGroup $ResourceGroup -SiteName $Name -LockUri $SettingsLockUri -Action {
    $currentJson = az staticwebapp appsettings list --name $Name --resource-group $ResourceGroup --output json
    if ($LASTEXITCODE -ne 0 -or -not $currentJson) { throw "Azure app settings could not be read for $Name." }
    try { $currentSettings = ConvertFrom-Json -InputObject ($currentJson -join "`n") } catch { throw "Azure app settings could not be read for $Name." }
    if ($null -eq $currentSettings -or $currentSettings -isnot [pscustomobject]) { throw "Azure app settings could not be read for $Name." }
    if ($null -ne $currentSettings.PSObject.Properties['properties']) {
        $currentSettings = $currentSettings.properties
        if ($null -eq $currentSettings -or $currentSettings -isnot [pscustomobject]) { throw "Azure app settings could not be read for $Name." }
    }
    $obsoleteOrigins = @($currentSettings.PSObject.Properties.Name | Where-Object {
        $_ -match '^Travel__AllowedOrigins__[0-9]+$' -and $originKeys -notcontains $_
    })
    if ($obsoleteOrigins.Count -gt 0) {
        az staticwebapp appsettings delete --name $Name --resource-group $ResourceGroup --setting-names @obsoleteOrigins --output none
        if ($LASTEXITCODE -ne 0) { throw "Obsolete Azure origin settings could not be removed for $Name." }
    }
    az staticwebapp appsettings set --name $Name --resource-group $ResourceGroup --setting-names @settings --output none
    if ($LASTEXITCODE -ne 0) { throw "Azure app settings could not be updated for $Name." }
    }
}

$productionHost = az staticwebapp show --name $SiteName --resource-group $ResourceGroup --query defaultHostname -o tsv
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($productionHost)) { throw 'Production Azure hostname could not be resolved.' }
if ([string]::IsNullOrWhiteSpace($PreviewOrigin)) {
    $previewHost = az staticwebapp show --name $PreviewSiteName --resource-group $ResourceGroup --query defaultHostname -o tsv
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($previewHost)) { throw 'Preview Azure hostname could not be resolved; supply -PreviewOrigin.' }
    $PreviewOrigin = "https://$previewHost"
}
if ($PreviewOrigin -eq "https://$productionHost") { throw 'Preview and production must use distinct Azure apps and origins.' }
Set-TravelSettings $SiteName $Container (@("https://$productionHost") + $AllowedOrigins)
Set-TravelSettings $PreviewSiteName $PreviewContainer @($PreviewOrigin)

Write-Output "Configured isolated Cosmos containers for $SiteName and $PreviewSiteName without changing existing secrets."
