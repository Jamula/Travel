param(
    [string]$ResourceGroup = 'rg-travel',
    [string]$SiteName = 'travel-web',
    [Parameter(Mandatory = $true)][string]$PublicOrigin,
    [Parameter(Mandatory = $true)][string]$Audience,
    [Parameter(Mandatory = $true)][string]$Issuer,
    [string]$JwksUri,
    [string]$TokenAudience,
    [string[]]$Scopes = @(),
    [hashtable]$ScopeGrants = @{},
    [string[]]$Algorithms = @('RS256')
)

$ErrorActionPreference = 'Stop'
function Test-Uri([string]$Value) {
    $uri = $null
    if (-not [uri]::TryCreate($Value, [UriKind]::Absolute, [ref]$uri)) { return $false }
    return $uri.Scheme -eq 'https' -and -not $uri.UserInfo -and -not $uri.Query -and -not $uri.Fragment
}
function Assert([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

Assert (Test-Uri $PublicOrigin) 'PublicOrigin must be an explicit HTTPS origin without credentials, query or fragment.'
Assert (([uri]$PublicOrigin).AbsolutePath -eq '/') 'PublicOrigin must not contain a path.'
Assert (Test-Uri $Issuer) 'Issuer must be an explicit HTTPS URL without credentials, query or fragment.'
Assert ($Audience -eq $PublicOrigin.TrimEnd('/') -or $Audience -eq ($PublicOrigin.TrimEnd('/') + '/mcp') -or $Audience -eq ($PublicOrigin.TrimEnd('/') + '/api/mcp')) 'Audience must be the public origin or its /mcp or /api/mcp resource.'
Assert (-not $JwksUri -or (Test-Uri $JwksUri)) 'JwksUri must be HTTPS without credentials, query or fragment.'
if ($TokenAudience) {
    $guid = [guid]::Empty
    Assert (([guid]::TryParse($TokenAudience, [ref]$guid)) -or (Test-Uri $TokenAudience) -or ($TokenAudience -match '^api://[^?#\s]+$')) 'TokenAudience must be an exact GUID or safe absolute URI.'
}
Assert ($Algorithms.Count -gt 0 -and @($Algorithms | Where-Object { $_ -notin @('RS256','ES256','PS256') }).Count -eq 0) 'Algorithms must be RS256, ES256 or PS256.'
Assert ($Scopes.Count -le 64 -and @($Scopes | Where-Object { $_ -notmatch '^[\x21\x23-\x5B\x5D-\x7E]+$' }).Count -eq 0) 'Scopes must be valid OAuth scope tokens.'
Assert ($ScopeGrants.Count -le 64) 'At most 64 explicit scope mappings are supported.'
foreach ($key in $ScopeGrants.Keys) {
    Assert ($key -match '^[\x21\x23-\x5B\x5D-\x7E]+$' -and $ScopeGrants[$key] -in @('read','write')) 'ScopeGrants must map valid scope tokens to read or write.'
}
foreach ($scope in $Scopes) {
    Assert ($scope -in @('read','write','travel:read','travel:write') -or $ScopeGrants.ContainsKey($scope)) 'Advertised scopes must be built in or explicitly mapped.'
}

$settings = @(
    "Travel__McpPublicOrigin=$PublicOrigin",
    "Travel__McpAuthorizationServers__0=$Issuer",
    "Travel__McpOAuthAudience=$Audience",
    "Travel__McpOAuthIssuers__0__Issuer=$Issuer"
)
if ($JwksUri) { $settings += "Travel__McpOAuthIssuers__0__JwksUri=$JwksUri" }
if ($TokenAudience) { $settings += "Travel__McpOAuthIssuers__0__TokenAudience=$TokenAudience" }
for ($index = 0; $index -lt $Algorithms.Count; $index++) { $settings += "Travel__McpOAuthIssuers__0__Algorithms__$index=$($Algorithms[$index])" }
for ($index = 0; $index -lt $Scopes.Count; $index++) { $settings += "Travel__McpOAuthScopes__$index=$($Scopes[$index])" }
$index = 0
foreach ($key in $ScopeGrants.Keys) {
    $settings += "Travel__McpOAuthIssuers__0__ScopeMappings__$($index)__Scope=$key"
    $settings += "Travel__McpOAuthIssuers__0__ScopeMappings__$($index)__Grant=$($ScopeGrants[$key])"
    $index++
}

$currentJson = az staticwebapp appsettings list --name $SiteName --resource-group $ResourceGroup --output json
if ($LASTEXITCODE -ne 0 -or -not $currentJson) { throw "Azure app settings could not be read for $SiteName." }
$current = ConvertFrom-Json -InputObject ($currentJson -join "`n")
if ($null -ne $current.PSObject.Properties['properties']) { $current = $current.properties }
if ($null -eq $current -or $current -isnot [pscustomobject]) { throw "Azure app settings could not be read for $SiteName." }
$desired = @($settings | ForEach-Object { $_.Split('=', 2)[0] })
$obsolete = @($current.PSObject.Properties.Name | Where-Object {
    $_ -match '^Travel__Mcp(OAuthScopes__|OAuthIssuers__0__ScopeMappings__|OAuthIssuers__0__Algorithms__)' -and $desired -notcontains $_
})
if ($obsolete.Count -gt 0) {
    az staticwebapp appsettings delete --name $SiteName --resource-group $ResourceGroup --setting-names @obsolete --output none
    if ($LASTEXITCODE -ne 0) { throw "Obsolete MCP settings could not be removed for $SiteName." }
}
az staticwebapp appsettings set --name $SiteName --resource-group $ResourceGroup --setting-names @settings --output none
if ($LASTEXITCODE -ne 0) { throw "MCP OAuth settings could not be updated for $SiteName." }
Write-Output "Configured public MCP OAuth settings for $SiteName; existing unrelated settings and secrets were preserved."
