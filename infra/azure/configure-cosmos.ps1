param(
    [string]$ResourceGroup = 'rg-travel',
    [string]$SiteName = 'travel-web',
    [string]$PreviewSiteName = 'travel-web-preview',
    [string]$CosmosAccountName,
    [string]$Database = 'travel',
    [string]$Container = 'data',
    [string]$PreviewContainer = 'preview-data',
    [string]$PreviewOrigin,
    [string[]]$AllowedOrigins = @('https://travel.jamula.net')
)

$ErrorActionPreference = 'Stop'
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
    for ($index = 0; $index -lt $Origins.Count; $index++) {
        $settings += "Travel__AllowedOrigins__$index=$($Origins[$index])"
    }
    az staticwebapp appsettings set --name $Name --resource-group $ResourceGroup --setting-names @settings --output none
    if ($LASTEXITCODE -ne 0) { throw "Azure app settings could not be updated for $Name." }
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
