param(
    [string]$ResourceGroup = 'rg-travel',
    [string]$SiteName = 'travel-web',
    [string]$PrincipalName = 'Travel Cosmos API',
    [string]$CosmosAccountName = 'travel-bvww5at5dkdf4',
    [string]$Database = 'travel',
    [string]$Container = 'data',
    [switch]$Preview,
    [int]$CredentialYears = 1
)

$ErrorActionPreference = 'Stop'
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
$credentialSettings = @("AZURE_TENANT_ID=$tenant", "AZURE_CLIENT_ID=$appId", "Travel__CosmosClientCertificate=$protectedCertificate")
az staticwebapp appsettings set --name $SiteName --resource-group $ResourceGroup --setting-names @credentialSettings --output none --only-show-errors
if ($LASTEXITCODE -ne 0) { throw 'Protected Azure app settings could not be updated.' }
$principalParameter = if ($Preview) { 'previewCosmosPrincipalId' } else { 'cosmosPrincipalId' }
$siteParameter = if ($Preview) { 'previewSiteName' } else { 'siteName' }
$containerParameter = if ($Preview) { 'previewCosmosContainerName' } else { 'cosmosContainerName' }
az deployment group create --name travel-cosmos --resource-group $ResourceGroup --template-file (Join-Path $PSScriptRoot 'main.bicep') --parameters "cosmosAccountName=$CosmosAccountName" "cosmosDatabaseName=$Database" "$principalParameter=$principalId" "$siteParameter=$SiteName" "$containerParameter=$Container" --output none --only-show-errors
if ($LASTEXITCODE -ne 0) { throw 'Cosmos data role could not be assigned; retry after Microsoft Entra propagation.' }
Write-Output "Configured $PrincipalName with container-scoped Cosmos access for $SiteName. The credential is stored only in Azure app settings."
