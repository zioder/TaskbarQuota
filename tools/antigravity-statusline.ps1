# Google Antigravity CLI runs this status line command and sends its session state as JSON.
$ErrorActionPreference = 'Stop'
$payload = [Console]::In.ReadToEnd() | ConvertFrom-Json
if ($payload.product -ne 'antigravity') {
    return
}

# Keep the model visible, even when the CLI has no percentage-based quota to publish.
$payload.model.id

# Save an account fingerprint for alerts without storing the email itself.
$accountId = $null
if (-not [string]::IsNullOrWhiteSpace($payload.email)) {
    $hasher = [Security.Cryptography.SHA256]::Create()
    try {
        $identity = [Text.Encoding]::UTF8.GetBytes($payload.email.Trim().ToUpperInvariant())
        $accountId = [BitConverter]::ToString($hasher.ComputeHash($identity)).Replace('-', '')
    } finally {
        $hasher.Dispose()
    }
}

# An empty quota object replaces any previous snapshot, including across account switches.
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

$directory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'TaskbarQuota'
[void][IO.Directory]::CreateDirectory($directory)
$destination = Join-Path $directory 'antigravity-quota.json'
$temporary = Join-Path $directory ([Guid]::NewGuid().ToString('N') + '.tmp')
try {
    $json = @{ quota = $buckets; plan_tier = $payload.plan_tier; account_id = $accountId } | ConvertTo-Json -Depth 4 -Compress
    [IO.File]::WriteAllText($temporary, $json)
    try {
        [IO.File]::Move($temporary, $destination)
    } catch [IO.IOException] {
        [IO.File]::Replace($temporary, $destination, [NullString]::Value)
    }
} finally {
    [IO.File]::Delete($temporary)
}
