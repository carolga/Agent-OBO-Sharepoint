[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ResourceGroup,
    [string]$VmName = 'vm-obo-private-jump',
    [Parameter(Mandatory = $true)][string]$ApiBaseUrl,
    [Parameter(Mandatory = $true)][string]$TenantId,
    [Parameter(Mandatory = $true)][string]$BrowserClientId,
    [Parameter(Mandatory = $true)][string]$ApiClientId
)

$ErrorActionPreference = 'Stop'
$parsedId = [Guid]::Empty
if (-not [Guid]::TryParse($TenantId, [ref]$parsedId) -or
    -not [Guid]::TryParse($BrowserClientId, [ref]$parsedId) -or
    -not [Guid]::TryParse($ApiClientId, [ref]$parsedId)) {
    throw 'TenantId, BrowserClientId and ApiClientId must be Entra application IDs in GUID format.'
}
$apiUri = [Uri]$ApiBaseUrl
if (-not $apiUri.IsAbsoluteUri -or $apiUri.Scheme -ne 'https' -or
    $apiUri.UserInfo -or $apiUri.Query -or $apiUri.Fragment -or $apiUri.AbsolutePath -ne '/') {
    throw 'ApiBaseUrl must be an HTTPS origin without credentials, a path, query or fragment.'
}
$webRoot = Join-Path $PSScriptRoot '..\..\src\Underwriting.Web'
$archive = Join-Path ([IO.Path]::GetTempPath()) "obo-test-ui-$([Guid]::NewGuid().ToString('N')).zip"
$scriptFile = [IO.Path]::ChangeExtension($archive, '.ps1')

try {
    Compress-Archive -LiteralPath @(
        (Join-Path $webRoot 'package.json'),
        (Join-Path $webRoot 'package-lock.json'),
        (Join-Path $webRoot 'index.html'),
        (Join-Path $webRoot 'vite.config.js'),
        (Join-Path $webRoot 'src')
    ) -DestinationPath $archive
    $payload = [Convert]::ToBase64String([IO.File]::ReadAllBytes($archive))
    $target = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($apiUri.GetLeftPart([UriPartial]::Authority)))
    $tenant = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($TenantId))
    $browser = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($BrowserClientId))
    $api = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("api://$ApiClientId/access_as_user"))
    $remoteScript = @'
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$root = 'C:\ProgramData\obo-poc-test-ui'
$tools = 'C:\ProgramData\obo-poc-tools'
$taskName = 'OBO POC test UI'
$startup = Join-Path $root 'start-test-ui.ps1'
$target = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__TARGET__'))
$existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
if ($existing -and (@($existing.Actions).Count -ne 1 -or $existing.Actions[0].Arguments -notlike "*`"$startup`"*")) {
    throw "Refusing to replace an unrelated scheduled task named $taskName."
}
if (-not $existing -and (Get-NetTCPConnection -State Listen -LocalPort 5173 -ErrorAction SilentlyContinue)) {
    throw 'Port 5173 is already used by another process.'
}

$health = Invoke-WebRequest -UseBasicParsing -Uri "$target/readiness" -TimeoutSec 120
if ($health.StatusCode -ne 200) { throw 'Private API is not ready.' }

New-Item -ItemType Directory -Path $root,$tools -Force | Out-Null
$node = Get-Command node.exe -ErrorAction SilentlyContinue
$nodeExe = if ($node) { $node.Source } else { $null }
if (-not $nodeExe -or [int]((& $nodeExe --version).TrimStart('v').Split('.')[0]) -lt 24) {
    $manifest = (Invoke-WebRequest -UseBasicParsing 'https://nodejs.org/dist/latest-v24.x/SHASUMS256.txt').Content
    $match = [regex]::Match($manifest, '^([a-fA-F0-9]{64})\s+(node-v24\.\d+\.\d+-win-x64\.zip)\r?$', 'Multiline')
    if (-not $match.Success) { throw 'Official Node.js manifest has no Windows x64 LTS archive.' }
    $zipName = $match.Groups[2].Value
    $nodeDirectory = Join-Path $tools ([IO.Path]::GetFileNameWithoutExtension($zipName))
    $nodeExe = Join-Path $nodeDirectory 'node.exe'
    if (-not (Test-Path -LiteralPath $nodeExe)) {
        $download = Join-Path $tools $zipName
        try {
            Invoke-WebRequest -UseBasicParsing "https://nodejs.org/dist/latest-v24.x/$zipName" -OutFile $download
            if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $match.Groups[1].Value) {
                throw 'Node.js archive checksum does not match the official manifest.'
            }
            Expand-Archive -LiteralPath $download -DestinationPath $tools
        } finally {
            if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
        }
    }
}
$npm = Join-Path (Split-Path $nodeExe) 'npm.cmd'
if (-not (Test-Path -LiteralPath $npm)) { throw 'The selected Node.js runtime has no npm.cmd.' }
$env:PATH = "$(Split-Path $nodeExe);$env:PATH"
$env:API_PROXY_TARGET = $target
$env:VITE_TENANT_ID = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__TENANT__'))
$env:VITE_BROWSER_CLIENT_ID = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__BROWSER__'))
$env:VITE_API_SCOPE = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__API__'))

if ($existing) {
    Stop-ScheduledTask -TaskName $taskName
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        if (-not (Get-NetTCPConnection -State Listen -LocalPort 5173 -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Seconds 1
    }
    if (Get-NetTCPConnection -State Listen -LocalPort 5173 -ErrorAction SilentlyContinue) {
        throw 'The existing test UI did not stop; refusing to overwrite its files.'
    }
}
$bundle = Join-Path $root 'web-source.zip'
try {
    [IO.File]::WriteAllBytes($bundle, [Convert]::FromBase64String('__PAYLOAD__'))
    Expand-Archive -LiteralPath $bundle -DestinationPath $root -Force
} finally {
    if (Test-Path -LiteralPath $bundle) { Remove-Item -LiteralPath $bundle }
}
Set-Location $root
& $npm ci --no-audit --no-fund
if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }
& $npm run build
if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed.' }

$startScript = @"
`$ErrorActionPreference = 'Stop'
`$env:API_PROXY_TARGET = '$target'
Set-Location '$root'
& '$nodeExe' '$root\node_modules\vite\bin\vite.js' preview --host localhost --port 5173 --strictPort
exit `$LASTEXITCODE
"@
[IO.File]::WriteAllText($startup, $startScript)
& icacls.exe $root /grant '*S-1-5-19:(OI)(CI)M' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not grant the local service account access to the test UI.' }
& icacls.exe $tools /grant '*S-1-5-19:(OI)(CI)RX' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not grant the local service account access to the runtime.' }
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$startup`""
$trigger = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\LOCAL SERVICE' -LogonType ServiceAccount
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName $taskName
for ($attempt = 0; $attempt -lt 30; $attempt++) {
    if (Get-NetTCPConnection -State Listen -LocalPort 5173 -ErrorAction SilentlyContinue) { break }
    Start-Sleep -Seconds 1
}
$listeners = @(Get-NetTCPConnection -State Listen -LocalPort 5173 -ErrorAction Stop)
if ($listeners | Where-Object { $_.LocalAddress -notin @('127.0.0.1','::1') }) {
    Stop-ScheduledTask -TaskName $taskName
    throw 'Test UI bound a non-loopback address and has been stopped.'
}
$page = Invoke-WebRequest -UseBasicParsing 'http://localhost:5173/' -TimeoutSec 30
$callback = Invoke-WebRequest -UseBasicParsing 'http://localhost:5173/auth/callback' -TimeoutSec 30
if ($page.StatusCode -ne 200 -or $callback.StatusCode -ne 200) { throw 'Test UI or sign-in callback is unavailable.' }
try {
    Invoke-WebRequest -UseBasicParsing 'http://localhost:5173/api/agents/prompt/sessions/test' -TimeoutSec 120 | Out-Null
    throw 'Unauthenticated session request was unexpectedly accepted.'
} catch [Net.WebException] {
    if (-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 401) { throw }
}
Write-Output 'OBO_TEST_UI_READY: http://localhost:5173/ on the RDP VM; private API proxy returns expected 401 without a user token.'
'@
    $remoteScript = $remoteScript.Replace('__TARGET__', $target).Replace('__PAYLOAD__', $payload).Replace('__TENANT__', $tenant).Replace('__BROWSER__', $browser).Replace('__API__', $api)
    [IO.File]::WriteAllText($scriptFile, $remoteScript)
    $resultJson = az vm run-command invoke --resource-group $ResourceGroup --name $VmName `
        --command-id RunPowerShellScript --scripts "@$scriptFile" --output json
    if ($LASTEXITCODE -ne 0) { throw 'VM test UI deployment command failed.' }
    $result = ($resultJson -join "`n") | ConvertFrom-Json
    $messages = ($result.value | ForEach-Object { $_.message }) -join "`n"
    Write-Output $messages
    if ($messages -notmatch 'OBO_TEST_UI_READY:') {
        throw 'VM did not report a ready test UI; inspect the deployment output.'
    }
} finally {
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
    if (Test-Path -LiteralPath $scriptFile) { Remove-Item -LiteralPath $scriptFile }
}
