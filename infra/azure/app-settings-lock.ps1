function Invoke-TravelAppSettingsLock {
    param([string]$ResourceGroup, [string]$SiteName, [string]$LockUri, [scriptblock]$Action)
    if ($LockUri) {
        $uri = $null
        if (-not [uri]::TryCreate($LockUri, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or $uri.UserInfo -or $uri.Query -or $uri.Fragment -or $uri.Host -notmatch '\.blob\.core\.windows\.net$') {
            throw 'SettingsLockUri must be an HTTPS Azure Blob URL without credentials, query or fragment.'
        }
        $lease = az storage blob lease acquire --blob-url $LockUri --lease-duration -1 --auth-mode login --query leaseId -o tsv --only-show-errors
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($lease)) { throw 'Azure app-settings lock could not be acquired; no settings were changed.' }
        try { return & $Action }
        finally {
            az storage blob lease release --blob-url $LockUri --lease-id $lease --auth-mode login --output none --only-show-errors
            if ($LASTEXITCODE -ne 0) { Write-Warning 'Azure app-settings lock could not be released; an operator must inspect the lease before retrying.' }
        }
    }
    $id = "$($ResourceGroup.ToLowerInvariant())/$($SiteName.ToLowerInvariant())"
    $hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($id))).Replace('-', '')
    $mutex = [Threading.Mutex]::new($false, "TravelAzureSettings-$hash")
    $held = $false
    try {
        $held = $mutex.WaitOne([TimeSpan]::FromSeconds(30))
        if (-not $held) { throw 'An Azure app-settings writer is already running on this host; retry after it finishes.' }
        return & $Action
    } finally {
        if ($held) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}

function Read-TravelAppSettingsJson {
    param([string]$Json)
    $document = $null
    try {
        $document = [Text.Json.JsonDocument]::Parse($Json)
        $root = $document.RootElement
        if ($root.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'Invalid app settings.' }
        $wrapper = @($root.EnumerateObject() | Where-Object { $_.Name -eq 'properties' })
        if ($wrapper.Count -eq 1 -and $wrapper[0].Value.ValueKind -eq [Text.Json.JsonValueKind]::Object) { $root = $wrapper[0].Value }
        if ($root.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'Invalid app settings.' }
        $settings = @{}
        foreach ($property in $root.EnumerateObject()) {
            if ($property.Value.ValueKind -ne [Text.Json.JsonValueKind]::String) { throw 'Invalid app setting value.' }
            $settings[$property.Name] = $property.Value.GetString()
        }
        return $settings
    } finally { if ($null -ne $document) { $document.Dispose() } }
}
