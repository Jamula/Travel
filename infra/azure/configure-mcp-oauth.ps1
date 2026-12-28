[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$ResourceGroup = 'rg-travel',
    [string]$SiteName = 'travel-web',
    [string]$ConfigurationFile,
    [string]$PublicOrigin,
    [string]$Audience,
    [string]$Issuer,
    [string]$JwksUri,
    [string]$TokenAudience,
    [string[]]$Scopes = @(),
    [hashtable]$ScopeGrants = @{},
    [string[]]$Algorithms = @('RS256'),
    [string]$DiscoveryUrl
)

$ErrorActionPreference = 'Stop'
function Test-Uri([string]$Value) {
    $uri = $null
    if (-not [uri]::TryCreate($Value, [UriKind]::Absolute, [ref]$uri)) { return $false }
    return $uri.Scheme -eq 'https' -and $uri.Host -and -not $uri.UserInfo -and $Value -notmatch '[\s?#]'
}
function Test-TokenAudience([string]$Value) {
    if ($Value -match '\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z') { return $true }
    if ($Value.Length -gt 2048 -or $Value -match '[\s*?#\x00-\x1F\x7F-\x9F]') { return $false }
    $uri = $null
    if (-not [uri]::TryCreate($Value, [UriKind]::Absolute, [ref]$uri)) { return $false }
    return -not $uri.UserInfo -and (($uri.Scheme -in @('https','api') -and $uri.Host) -or ($uri.Scheme -eq 'urn' -and $Value.Length -gt 4))
}
function Test-Scope([string]$Value) {
    return $Value.Length -in 1..256 -and $Value -cmatch '\A[\x21\x23-\x5B\x5D-\x7E]+\z'
}
function Assert([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}
function Get-Settings([string]$Site, [string]$Group) {
    $id = az staticwebapp show --name $Site --resource-group $Group --query id --output tsv --only-show-errors
    if ($LASTEXITCODE -ne 0 -or -not $id) { throw "Azure static site could not be identified for $Site." }
    $manager = az cloud show --query endpoints.resourceManager -o tsv --only-show-errors
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($manager)) { throw "Azure Resource Manager could not be resolved." }
    $token = az account get-access-token --resource-type arm --query accessToken -o tsv --only-show-errors
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($token)) { throw "Azure Resource Manager access token could not be resolved." }
    $url = "$($manager.TrimEnd('/'))$id"
    $headers = @{ Authorization = "Bearer $token" }
    try {
        $response = Invoke-WebRequest -Method Post -Uri "$url/listAppSettings?api-version=2024-11-01" -Headers $headers -ErrorAction Stop -Verbose:$false -Debug:$false
        $document = [System.Text.Json.JsonDocument]::Parse([string]$response.Content)
        try {
            $root = $document.RootElement
            if ($root.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) { throw 'Invalid app settings.' }
            $properties = $root
            $wrapper = [System.Text.Json.JsonElement]::new()
            if ($root.TryGetProperty('properties', [ref]$wrapper)) { $properties = $wrapper }
            if ($properties.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) { throw 'Invalid app settings.' }
            $content = [ordered]@{}
            foreach ($property in $properties.EnumerateObject()) {
                if ($property.Value.ValueKind -eq [System.Text.Json.JsonValueKind]::String) { $content[$property.Name] = $property.Value.GetString() }
                elseif ($property.Value.ValueKind -eq [System.Text.Json.JsonValueKind]::Null) { $content[$property.Name] = $null }
                else { throw 'Invalid app setting value.' }
            }
            $content = [pscustomobject]$content
        } finally { $document.Dispose() }
        $etag = $response.Headers['ETag']
        if ($etag -is [array]) { $etag = $etag[0] }
    } catch {
        throw "Azure app settings could not be read for $Site."
    }
    if ([string]::IsNullOrWhiteSpace($etag)) { throw 'Azure did not return an ETag for app settings; refusing to overwrite a stale snapshot.' }
    return [pscustomobject]@{ Url = $url; Headers = $headers; Settings = $content; ETag = [string]$etag }
}
function Set-Settings($Snapshot, [System.Collections.Generic.Dictionary[string,object]]$Values) {
    $body = @{ properties = $Values } | ConvertTo-Json -Depth 5 -Compress
    $headers = @{} + $Snapshot.Headers
    $headers['If-Match'] = $Snapshot.ETag
    try {
        $null = Invoke-RestMethod -Method Put -Uri "$($Snapshot.Url)/config/appsettings?api-version=2024-11-01" -Headers $headers -ContentType 'application/json' -Body $body -ErrorAction Stop -Verbose:$false -Debug:$false
    } catch {
        throw 'MCP OAuth settings could not be updated; Azure rejected the write or the settings changed. Read the latest settings and retry.'
    } finally { $body = $null; $headers.Clear() }
}

if ($ConfigurationFile) {
    $fields = @('publicOrigin','audience','issuer','jwksUri','tokenAudience','scopes','scopeGrants','algorithms','discoveryUrl')
    $overrides = @('PublicOrigin','Audience','Issuer','JwksUri','TokenAudience','Scopes','ScopeGrants','Algorithms','DiscoveryUrl') |
        Where-Object { $PSBoundParameters.ContainsKey($_) }
    Assert ($overrides.Count -eq 0) 'Do not combine ConfigurationFile with explicit OAuth parameters.'
    $config = Get-Content -LiteralPath $ConfigurationFile -Raw | ConvertFrom-Json -AsHashtable
    Assert ($config -is [hashtable]) 'ConfigurationFile must contain a public OAuth settings object.'
    Assert (@($config.Keys | Where-Object { $_ -cnotin $fields }).Count -eq 0) 'ConfigurationFile contains an unsupported setting; credentials must not be supplied.'
    foreach ($key in @('publicOrigin','audience','issuer','jwksUri','tokenAudience','discoveryUrl')) {
        if ($config.ContainsKey($key)) {
            Assert ($config[$key] -is [string]) "Configuration $key must be a string."
            if ($key -in @('jwksUri','tokenAudience','discoveryUrl')) {
                Assert (-not [string]::IsNullOrWhiteSpace($config[$key])) "Configuration $key must not be empty when present; omit it to remove the setting."
            }
        }
    }
    $PublicOrigin = $config.publicOrigin; $Audience = $config.audience; $Issuer = $config.issuer
    $JwksUri = $config.jwksUri; $TokenAudience = $config.tokenAudience; $DiscoveryUrl = $config.discoveryUrl
    if ($config.ContainsKey('scopes')) {
        Assert ($config.scopes -is [array]) 'Configuration scopes must be an array.'
        Assert (@($config.scopes | Where-Object { $_ -isnot [string] }).Count -eq 0) 'Configuration scopes must contain strings.'
        $Scopes = @($config.scopes)
    }
    if ($config.ContainsKey('scopeGrants')) {
        Assert ($config.scopeGrants -is [hashtable]) 'Configuration scopeGrants must be an object.'
        $ScopeGrants = $config.scopeGrants
    }
    if ($config.ContainsKey('algorithms')) {
        Assert ($config.algorithms -is [array]) 'Configuration algorithms must be an array.'
        Assert (@($config.algorithms | Where-Object { $_ -isnot [string] }).Count -eq 0) 'Configuration algorithms must contain strings.'
        $Algorithms = @($config.algorithms)
    }
}
foreach ($key in @('JwksUri','TokenAudience','DiscoveryUrl')) {
    if ($PSBoundParameters.ContainsKey($key)) {
        Assert (-not [string]::IsNullOrWhiteSpace((Get-Variable $key -ValueOnly))) "$key must not be empty when supplied."
    }
}
Assert (Test-Uri $PublicOrigin) 'PublicOrigin must be an explicit HTTPS origin without credentials, query or fragment.'
Assert (([uri]$PublicOrigin).AbsolutePath -ceq '/' -and $PublicOrigin -ceq ([uri]$PublicOrigin).GetLeftPart([UriPartial]::Authority)) 'PublicOrigin must be the exact canonical origin without a path or trailing slash.'
Assert (Test-Uri $Issuer) 'Issuer must be an explicit HTTPS URL without credentials, query or fragment.'
Assert ($Audience -ceq $PublicOrigin -or $Audience -ceq ($PublicOrigin + '/mcp') -or $Audience -ceq ($PublicOrigin + '/api/mcp')) 'Audience must be the public origin or its /mcp or /api/mcp resource.'
Assert (-not $JwksUri -or (Test-Uri $JwksUri)) 'JwksUri must be HTTPS without credentials, query or fragment.'
Assert (-not $TokenAudience -or (Test-TokenAudience $TokenAudience)) 'TokenAudience must be an exact GUID or safe absolute URI.'
Assert (-not $DiscoveryUrl -or (Test-Uri $DiscoveryUrl)) 'DiscoveryUrl must be HTTPS without credentials, query or fragment.'
if ($DiscoveryUrl) {
    Assert (-not [string]::IsNullOrWhiteSpace($JwksUri)) 'DiscoveryUrl requires an explicit JwksUri pin; the API does not use custom discovery URLs.'
    $issuerOrigin = ([uri]$Issuer).GetLeftPart([UriPartial]::Authority)
    $pinOrigin = ([uri]$JwksUri).GetLeftPart([UriPartial]::Authority)
    Assert (([uri]$DiscoveryUrl).GetLeftPart([UriPartial]::Authority) -in @($issuerOrigin, $pinOrigin)) 'DiscoveryUrl must be on the issuer or pinned JWKS origin.'
}
Assert ($Algorithms.Count -gt 0 -and @($Algorithms | Where-Object { $_ -cnotin @('RS256','ES256','PS256') }).Count -eq 0 -and @($Algorithms | Sort-Object -Unique -CaseSensitive).Count -eq $Algorithms.Count) 'Algorithms must be distinct values from RS256, ES256 or PS256.'
Assert ($Scopes.Count -le 64 -and @($Scopes | Where-Object { -not (Test-Scope $_) }).Count -eq 0 -and @($Scopes | Sort-Object -Unique -CaseSensitive).Count -eq $Scopes.Count) 'Scopes must be distinct valid OAuth scope tokens (at most 64).'
Assert ($ScopeGrants.Count -le 64) 'At most 64 explicit scope mappings are supported.'
foreach ($key in $ScopeGrants.Keys) {
    Assert ((Test-Scope $key) -and $ScopeGrants[$key] -cin @('read','write')) 'ScopeGrants must map valid scope tokens to read or write.'
    if ($key -cin @('read','write','travel:read','travel:write')) {
        $expected = if ($key -cin @('read','travel:read')) { 'read' } else { 'write' }
        Assert ($ScopeGrants[$key] -ceq $expected) 'Built-in scope mappings must preserve their read or write grant.'
    }
}
foreach ($scope in $Scopes) {
    $mapping = @($ScopeGrants.Keys | Where-Object { [string]::Equals($_, $scope, [StringComparison]::Ordinal) })
    Assert ($scope -cin @('read','write','travel:read','travel:write') -or $mapping.Count -eq 1) 'Advertised scopes must be built in or explicitly mapped with exact case.'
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

if ($WhatIfPreference) {
    Write-Output "Would configure $($settings.Count) public MCP OAuth settings for $SiteName; Azure was not contacted."
    return
}
$desired = @($settings | ForEach-Object { $_.Split('=', 2)[0] })
if ($PSCmdlet.ShouldProcess($SiteName, 'Replace public MCP OAuth settings and remove obsolete settings')) {
    $snapshot = Get-Settings $SiteName $ResourceGroup
    $current = $snapshot.Settings
    $obsolete = @($current.PSObject.Properties.Name | Where-Object {
        ($_ -imatch '^Travel__McpOAuthScopes__' -or $_ -imatch '^Travel__McpOAuthIssuers__0__(ScopeMappings__|ScopeGrants__|Algorithms__)' -or
            $_ -in @('Travel__McpOAuthIssuers__0__JwksUri','Travel__McpOAuthIssuers__0__TokenAudience')) -and $desired -inotcontains $_
    })
    $values = [System.Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($property in $current.PSObject.Properties) {
        if ($property.Name -in $obsolete) { continue }
        $values[$property.Name] = $property.Value
    }
    foreach ($setting in $settings) {
        $key, $value = $setting.Split('=', 2)
        $values.Remove($key) | Out-Null
        $values.Add($key, $value)
    }
    Set-Settings $snapshot $values
    Write-Output "Configured public MCP OAuth settings for $SiteName; existing unrelated settings and secrets were preserved."
}
