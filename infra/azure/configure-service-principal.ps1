param(
    [string]$ResourceGroup = 'rg-travel',
    [string]$SiteName = 'travel-web',
    [string]$PrincipalName = 'Travel Cosmos API',
    [string]$CosmosAccountName = 'travel-bvww5at5dkdf4',
    [string]$Database = 'travel',
    [string]$Container = 'data',
    [switch]$Preview,
    [int]$CredentialYears = 1,
    [string]$SettingsLockUri
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'app-settings-lock.ps1')
if ($CredentialYears -lt 1 -or $CredentialYears -gt 2) { throw 'CredentialYears must be between 1 and 2.' }
if ($Preview -and -not $PSBoundParameters.ContainsKey('SiteName')) { $SiteName = 'travel-web-preview' }
if ($Preview -and $PrincipalName -eq 'Travel Cosmos API') { $PrincipalName = 'Travel Cosmos Preview' }
if ($Preview -and -not $PSBoundParameters.ContainsKey('Container')) { $Container = 'preview-data' }

$tenant = az account show --query tenantId -o tsv
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($tenant)) { throw 'Microsoft Entra tenant could not be resolved.' }
$apps = @(az ad app list --display-name $PrincipalName --query '[].appId' -o json | ConvertFrom-Json)
if ($LASTEXITCODE -ne 0 -or $apps.Count -gt 1) { throw 'Specify a unique -PrincipalName for the Travel service principal.' }
if ($apps.Count -eq 0) {
    $appId = az ad app create --display-name $PrincipalName --sign-in-audience AzureADMyOrg --query appId -o tsv
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($appId)) { throw 'Travel Entra application could not be created.' }
} else {
    $appId = $apps[0]
}
$principals = @(az ad sp list --display-name $PrincipalName --query '[].id' -o json | ConvertFrom-Json)
if ($LASTEXITCODE -ne 0 -or $principals.Count -gt 1) { throw 'Travel service principal is not unique.' }
if ($principals.Count -eq 0) {
    $principalId = az ad sp create --id $appId --query id -o tsv
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($principalId)) { throw 'Travel service principal could not be created.' }
} else {
    $principalId = $principals[0]
}
Invoke-TravelAppSettingsLock -ResourceGroup $ResourceGroup -SiteName $SiteName -LockUri $SettingsLockUri -Action {
$rsa = [System.Security.Cryptography.RSA]::Create(2048)
try {
    $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new("CN=$PrincipalName", $rsa, [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $request.CertificateExtensions.Add([System.Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new([System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature, $true))
    $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddYears($CredentialYears))
    $publicCertificate = [Convert]::ToBase64String($certificate.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    $protectedCertificate = [Convert]::ToBase64String($certificate.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Pfx))
} finally {
    $rsa.Dispose()
}
$certificateEnd = $certificate.NotAfter.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
az ad app credential reset --id $appId --append --cert $publicCertificate --end-date $certificateEnd --display-name 'Travel Cosmos runtime' --output none --only-show-errors
if ($LASTEXITCODE -ne 0) { throw 'Travel runtime certificate could not be registered.' }
$siteId = az staticwebapp show --name $SiteName --resource-group $ResourceGroup --query id -o tsv --only-show-errors
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($siteId)) { throw 'Azure static site could not be resolved.' }
$resourceManager = az cloud show --query endpoints.resourceManager -o tsv --only-show-errors
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($resourceManager)) { throw 'Azure Resource Manager could not be resolved.' }
$accessToken = az account get-access-token --resource-type arm --query accessToken -o tsv --only-show-errors
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($accessToken)) { throw 'Azure Resource Manager access token could not be resolved.' }
$siteUrl = "$($resourceManager.TrimEnd('/'))$siteId"
$headers = @{ Authorization = "Bearer $accessToken" }
try {
    $currentSettings = Invoke-RestMethod -Method Post -Uri "$siteUrl/listAppSettings?api-version=2024-11-01" -Headers $headers -ErrorAction Stop -Verbose:$false -Debug:$false
    if ($null -eq $currentSettings) { throw 'Missing app settings.' }
    if ($null -ne $currentSettings.PSObject.Properties['properties']) { $currentSettings = $currentSettings.properties }
    if ($null -eq $currentSettings -or $currentSettings -isnot [pscustomobject]) { throw 'Invalid app settings.' }
} catch {
    throw 'Azure app settings could not be read; no credential settings were changed.'
}
$settings = @{}
foreach ($property in $currentSettings.PSObject.Properties) { $settings[$property.Name] = $property.Value }
$currentSettings = $null
$settings['AZURE_TENANT_ID'] = $tenant
$settings['AZURE_CLIENT_ID'] = $appId
$settings['Travel__CosmosClientCertificate'] = $protectedCertificate
try {
    # Keep the private key in memory; az rest and CLI setting arguments can expose request bodies in diagnostics.
    $body = @{ properties = $settings } | ConvertTo-Json -Depth 4 -Compress
    $null = Invoke-RestMethod -Method Put -Uri "$siteUrl/config/appsettings?api-version=2024-11-01" -Headers $headers -ContentType 'application/json' -Body $body -ErrorAction Stop -Verbose:$false -Debug:$false
} catch {
    throw 'Protected Azure app settings could not be updated.'
} finally {
    $protectedCertificate = $null
    $body = $null
    $null = $settings.Remove('Travel__CosmosClientCertificate')
}
}
$principalParameter = if ($Preview) { 'previewCosmosPrincipalId' } else { 'cosmosPrincipalId' }
$siteParameter = if ($Preview) { 'previewSiteName' } else { 'siteName' }
$containerParameter = if ($Preview) { 'previewCosmosContainerName' } else { 'cosmosContainerName' }
$environment = if ($Preview) { 'preview' } else { 'production' }
az deployment group create --name travel-cosmos --resource-group $ResourceGroup --template-file (Join-Path $PSScriptRoot 'main.bicep') --parameters "cosmosAccountName=$CosmosAccountName" "cosmosDatabaseName=$Database" "deploymentEnvironment=$environment" "$principalParameter=$principalId" "$siteParameter=$SiteName" "$containerParameter=$Container" --output none --only-show-errors
if ($LASTEXITCODE -ne 0) { throw 'Cosmos data role could not be assigned; retry after Microsoft Entra propagation.' }
Write-Output "Configured $PrincipalName with container-scoped Cosmos access for $SiteName. The credential is stored only in Azure app settings."
