function Invoke-TravelAppSettingsLock {
    param([string]$ResourceGroup, [string]$SiteName, [string]$LockUri, [scriptblock]$Action)
    $id = "$($ResourceGroup.ToLowerInvariant())/$($SiteName.ToLowerInvariant())"
    $hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($id))).Replace('-', '')
    $mutexName = "Global\TravelAzureSettings-$hash"
    $mutex = [Threading.Mutex]::new($false, $mutexName)
    $held = $false
    try {
        try { $held = $mutex.WaitOne([TimeSpan]::FromSeconds(30)) }
        catch [Threading.AbandonedMutexException] { $held = $true }
        if (-not $held) { throw 'An Azure app-settings writer is already running on this host; retry after it finishes.' }
        if (-not $LockUri) { return & $Action }
        $uri = $null
        if (-not [uri]::TryCreate($LockUri, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or $uri.UserInfo -or $uri.Query -or $uri.Fragment -or $uri.Host -notmatch '\.blob\.core\.windows\.net$') {
            throw 'SettingsLockUri must be an HTTPS Azure Blob URL without credentials, query or fragment.'
        }
        $parts = $uri.AbsolutePath.TrimStart('/').Split('/', 2)
        if ($parts.Count -ne 2 -or -not $parts[0] -or -not $parts[1]) { throw 'SettingsLockUri must contain a container and blob name.' }
        $account = $uri.Host.Split('.')[0]
        $container = [uri]::UnescapeDataString($parts[0])
        $blob = [uri]::UnescapeDataString($parts[1])
        $lease = [guid]::NewGuid().ToString()
        az storage blob lease acquire --account-name $account --container-name $container --blob-name $blob --lease-duration -1 --proposed-lease-id $lease --auth-mode login --output none --only-show-errors
        if ($LASTEXITCODE -ne 0) { throw 'Azure app-settings lock could not be acquired; no settings were changed.' }
        try { return & $Action }
        finally {
            az storage blob lease release --account-name $account --container-name $container --blob-name $blob --lease-id $lease --auth-mode login --output none --only-show-errors
            if ($LASTEXITCODE -ne 0) { Write-Warning 'Azure app-settings lock could not be released; an operator must inspect the lease before retrying.' }
        }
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
        $wrapper = @($root.EnumerateObject() | Where-Object { $_.Name -ceq 'properties' })
        if ($wrapper.Count -gt 0) {
            if ($wrapper.Count -ne 1 -or $wrapper[0].Value.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'Invalid app settings.' }
            $root = $wrapper[0].Value
        }
        if ($root.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'Invalid app settings.' }
        $settings = [System.Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
        foreach ($property in $root.EnumerateObject()) {
            if ($property.Value.ValueKind -eq [Text.Json.JsonValueKind]::String) { $settings[$property.Name] = $property.Value.GetString() }
            elseif ($property.Value.ValueKind -eq [Text.Json.JsonValueKind]::Null) { $settings[$property.Name] = $null }
            else { throw 'Invalid app setting value.' }
        }
        return $settings
    } finally { if ($null -ne $document) { $document.Dispose() } }
}
