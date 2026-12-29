# Read-only diagnostic for a locally running Train Sim World 5/6/7 session.
# Run as the interactive game user. Never prints the DTG key or invokes unknown functions.
[CmdletBinding()]
param(
    [ValidateSet(5,6,7)][int]$GameVersion = 7,
    [ValidateSet('Steam','Epic')][string]$Store = 'Steam',
    [ValidateRange(10,250)][int]$MaxRequests = 80,
    [ValidateRange(50,1000)][int]$DelayMs = 125,
    [string]$OutputPath = ''
)
$ErrorActionPreference = 'Stop'
$base = 'http://127.0.0.1:31270'
$suffix = if ($Store -eq 'Epic') { 'EGS' } else { '' }
$root = Join-Path ([Environment]::GetFolderPath('MyDocuments')) "My Games\TrainSimWorld$GameVersion$suffix"
$paths = @(
    (Join-Path $root 'Saved\Config\CommAPIKey.txt'),
    (Join-Path $root 'Saved\Config\WindowsNoEditor\CommAPIKey.txt')
)
$keys = @($paths | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
    ForEach-Object { (Get-Content -LiteralPath $_ -Raw).Trim() } |
    Where-Object { $_ -and $_ -notmatch '\s' -and $_ -notmatch '^(none|not available|placeholder)$' } |
    Select-Object -Unique)
if ($keys.Count -ne 1) { throw 'Expected one unambiguous API key for the selected game/store. Check the local configuration.' }
$headers = @{ DTGCommKey = $keys[0] }
$keys = $null
$script:requests = 0
$observations = New-Object System.Collections.Generic.List[object]

function Get-ApiObject([string]$Path) {
    if ($script:requests -ge $MaxRequests) { return $null }
    $script:requests++
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        $obj = Invoke-RestMethod -Uri ($base + $Path) -Method Get -Headers $headers -TimeoutSec 3
        $watch.Stop()
        if ($obj.Result -eq $false -or $obj.Result -in @('Error','Failure','Failed')) {
            $observations.Add([pscustomobject]@{ path=$Path; status='api_error'; elapsedMs=$watch.ElapsedMilliseconds })
            return $null
        }
        $observations.Add([pscustomobject]@{ path=$Path; status='ok'; elapsedMs=$watch.ElapsedMilliseconds })
        return $obj
    } catch {
        $watch.Stop()
        # Do not report server bodies, exception messages, user paths or request headers.
        $statusCode = $null
        try { if ($_.Exception.Response) { $statusCode = [int]$_.Exception.Response.StatusCode } } catch {}
        $observations.Add([pscustomobject]@{ path=$Path; status='unavailable'; httpStatus=$statusCode; elapsedMs=$watch.ElapsedMilliseconds })
        return $null
    } finally {
        Start-Sleep -Milliseconds $DelayMs
    }
}

function Get-SafeDescriptors($items, [int]$Cap) {
    @($items | Select-Object -First $Cap | ForEach-Object {
        if ($null -eq $_) { return }
        $name = if ($_ -is [string]) { $_ } elseif ($_.Name) { $_.Name } elseif ($_.Node) { $_.Node } else { $_.Path }
        if ([string]::IsNullOrWhiteSpace($name)) { return }
        [pscustomobject]@{
            name = ([string]$name).Substring(0,[Math]::Min(256,([string]$name).Length))
            writable = if ($null -ne $_.Writable) { $_.Writable } else { $null }
            type = if ($_.Type) { [string]$_.Type } elseif ($_.NodeType) { [string]$_.NodeType } else { $null }
        }
    })
}

# Only these explicit read-only functions/fields are sampled. All other discovered
# endpoints are listed as metadata, not invoked. No PATCH, POST, DELETE or subscription.
$info = Get-ApiObject '/info'
if (-not $info) { throw 'Local TSW /info is unavailable. Launch the selected game with -HTTPAPI and verify credentials.' }
$meta = if ($info.Meta) { $info.Meta } else { $info }
$metaSummary = [ordered]@{
    gameName = $meta.GameName
    gameBuild = $meta.GameBuildNumber
    apiVersion = $meta.APIVersion
    # Instance identifiers are intentionally not exported.
}

$catalog = New-Object System.Collections.Generic.List[object]
$work = New-Object System.Collections.Generic.Queue[string]
foreach ($path in @('', 'CurrentDrivableActor', 'DriverInput', 'DriverAid', 'CurrentFormation', 'Timetable', 'TimeOfDay', 'WeatherManager', 'VirtualRailDriver')) {
    $work.Enqueue($path)
}
$seen = New-Object 'System.Collections.Generic.HashSet[string]'
while ($work.Count -gt 0 -and $script:requests -lt ($MaxRequests - 5)) {
    $node = $work.Dequeue()
    if (-not $seen.Add($node)) { continue }
    $url = if ($node) { '/list/' + $node } else { '/list' }
    $data = Get-ApiObject $url
    if (-not $data) { continue }
    $container = if ($data.Values -and ($data.Values.Nodes -or $data.Values.Endpoints)) { $data.Values } else { $data }
    $children = @(Get-SafeDescriptors $container.Nodes 200)
    $endpoints = @(Get-SafeDescriptors $container.Endpoints 200)
    $catalog.Add([pscustomobject]@{
        node=$node
        nodeCount=@($container.Nodes).Count
        endpointCount=@($container.Endpoints).Count
        children=$children
        endpoints=$endpoints
        truncated=(@($container.Nodes).Count -gt 200 -or @($container.Endpoints).Count -gt 200)
    })
    # Bounded one-level exploration of cab controls only. No timetable-wide traversal.
    if ($node -in @('CurrentDrivableActor','DriverInput')) {
        foreach ($child in ($children | Select-Object -First 30)) {
            if ($child.name -match '^[A-Za-z0-9_ .()\-]{1,128}$') {
                $work.Enqueue($node + '/' + [Uri]::EscapeDataString($child.name))
            }
        }
    }
}

$samples = New-Object System.Collections.Generic.List[object]
foreach ($path in @('/get/CurrentDrivableActor.ObjectClass','/get/CurrentDrivableActor.Function.IS_GetActiveCab',
    '/get/CurrentDrivableActor.Function.HUD_GetSpeed','/get/DriverAid.Data','/get/TimeOfDay.data')) {
    $value = Get-ApiObject $path
    if ($null -eq $value) { continue }
    # Capture field names/types only. No player identifiers, coordinates or raw route/game data.
    $fields = @($value.Values.PSObject.Properties | Select-Object -First 100 | ForEach-Object {
        [pscustomobject]@{ name=$_.Name; type=if ($null -eq $_.Value) { 'null' } else { $_.Value.GetType().Name } }
    })
    $samples.Add([pscustomobject]@{ path=$path; fields=$fields })
}

$report = [ordered]@{
    schemaVersion=1
    capturedAtUtc=[DateTime]::UtcNow.ToString('o')
    selectedGameVersion=$GameVersion
    selectedStore=$Store
    game=$metaSummary
    mode='read-only bounded catalog'
    requestCount=$script:requests
    requestLimit=$MaxRequests
    remainingNodes=$work.Count
    catalog=@($catalog.ToArray())
    sampleFieldSchemas=@($samples.ToArray())
    observations=@($observations.ToArray())
    notes=@('No write operations were issued.', 'Node listings are session-specific and not exhaustive.', 'No runtime units or writable semantics are asserted.')
}
if (-not $OutputPath) {
    $directory = Join-Path $env:APPDATA 'TrainDeck\catalogs'
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    $OutputPath = Join-Path $directory ("tsw-api-{0:yyyyMMdd-HHmmss}-{1}.json" -f (Get-Date),[Guid]::NewGuid().ToString('N').Substring(0,8))
}
$report | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $OutputPath -Encoding UTF8
Write-Host "Read-only API catalog saved: $OutputPath"
Write-Host "Requests: $script:requests / $MaxRequests; nodes captured: $($catalog.Count)"
