# Google Antigravity CLI runs this status line command and sends its session state as JSON.
$ErrorActionPreference = 'Stop'
$payload = [Console]::In.ReadToEnd() | ConvertFrom-Json
if ($payload.product -ne 'antigravity' -or $null -eq $payload.quota) {
    return
}

# Save quota only. The status line also sends conversation details and the account email.
$buckets = [ordered]@{}
foreach ($bucket in $payload.quota.PSObject.Properties) {
    if ($bucket.Value.disabled -eq $true -or $null -eq $bucket.Value.remaining_fraction) {
        continue
    }

    $buckets[$bucket.Name] = @{
        remaining_fraction = $bucket.Value.remaining_fraction
        reset_time = $bucket.Value.reset_time
    }
}
if ($buckets.Count -eq 0) {
    return
}

$directory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'TaskbarQuota'
[void][IO.Directory]::CreateDirectory($directory)
$destination = Join-Path $directory 'antigravity-quota.json'
$temporary = Join-Path $directory ([Guid]::NewGuid().ToString('N') + '.tmp')
try {
    $json = @{ quota = $buckets; plan_tier = $payload.plan_tier } | ConvertTo-Json -Depth 4 -Compress
    [IO.File]::WriteAllText($temporary, $json)
    try {
        [IO.File]::Move($temporary, $destination)
    } catch [IO.IOException] {
        [IO.File]::Replace($temporary, $destination, [NullString]::Value)
    }
} finally {
    [IO.File]::Delete($temporary)
}

# Keep the normal CLI prompt usable with this custom status line.
$payload.model.id
