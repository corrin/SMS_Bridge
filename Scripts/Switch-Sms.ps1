#Requires -RunAsAdministrator
param([Parameter(Position=0)][ValidateSet('Gateway','CallCentre','Status')][string]$Mode = 'Status')

$ErrorActionPreference = 'Stop'
$data = 'C:\ProgramData\SMS_Bridge'
$root = 'C:\Program Files\SMS_Bridge_Service'
$config = "$data\smsgate.json"
$callback = 'https://office.massey-smiles.co.nz/smsgateway/webhooks/smsgate'
$taskName = 'SMS bridge'
$serviceName = 'SMS_Bridge'
$map = Join-Path "$data\msg_guids" ($env:COMPUTERNAME + '_principle_sms_map.json')

function Assert-QueueDrained {
    if (Test-Path $map) {
        $records = Get-Content $map -Raw | ConvertFrom-Json
        if ($records | Where-Object { $_.Delivery -and $_.Delivery.Status -in 0,1,'Pending','AwaitingResult' }) {
            throw 'Pending or unconfirmed texts. Check the queue and handset before switching.'
        }
    }
}

function Read-GatewaySecret([string]$Prompt) {
    $secret = Read-Host $Prompt -AsSecureString
    if (!$secret.Length) { throw 'Missing credential.' }
    return [Net.NetworkCredential]::new('', $secret).Password
}

function Initialize-Gateway {
    if (!(Test-Path $config)) {
        $url = (Read-Host 'Phone local server URL including scheme and port').TrimEnd('/')
        if ($url -notmatch '^https?://[^/?#@]+$') { throw 'Enter a local server URL including http:// or https://' }
        $gateway = @{
            Url = $url
            Username = Read-Host 'Gateway username'
            Password = Read-GatewaySecret 'Gateway password'
            SigningKey = Read-GatewaySecret 'Signing key configured on the phone'
        }
        $null = Get-BridgeHook $gateway
        New-Item $config -ItemType File | Out-Null
        icacls $config /inheritance:r /grant:r 'SYSTEM:F' 'Administrators:F' '*S-1-5-19:R' | Out-Null
        if ($LASTEXITCODE) { throw 'Cannot secure gateway settings.' }
        @{ SmsSettings = @{Provider='SmsGate'}; Providers = @{SmsGate=$gateway} } |
            ConvertTo-Json -Depth 4 | Set-Content $config -Encoding UTF8
    }
    if (Get-Service $serviceName -ErrorAction SilentlyContinue) { return }
    $zip = Join-Path $env:TEMP ([guid]::NewGuid().ToString() + '.zip')
    try {
        Invoke-WebRequest -UseBasicParsing 'https://github.com/corrin/SMS_Bridge/releases/download/fa7a6c4/SMS_Bridge-fa7a6c4.zip' -OutFile $zip
        if ((Get-FileHash $zip).Hash -ne '59EBF44463465BD7290F37BA3C82CDDF2EF5D45D82B1B4CDB53EF1FCFE7CEFF6') {
            throw 'Package checksum failed.'
        }
        Expand-Archive -LiteralPath $zip -DestinationPath $root -Force
    } finally {
        if (Test-Path $zip) { Remove-Item -LiteralPath $zip }
    }
    icacls $data /grant '*S-1-5-19:(OI)(CI)M' | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot grant access to bridge data.' }
    icacls "$data\install-settings.json" /grant '*S-1-5-19:R' | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot grant access to existing settings.' }
    New-Service -Name $serviceName -BinaryPathName ('"' + $root + '\SMS_Bridge.exe"') -StartupType Disabled | Out-Null
    sc.exe config $serviceName obj= 'NT AUTHORITY\LocalService' | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot register gateway service.' }
    sc.exe failure $serviceName reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot configure service recovery.' }
}

function Invoke-PhoneHooks($Gateway, $Method, $Suffix = '', $Body = $null) {
    $auth = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("$($Gateway.Username):$($Gateway.Password)"))
    $uri = $Gateway.Url.TrimEnd('/') + '/webhooks' + $Suffix
    Invoke-RestMethod -Uri $uri -Method $Method -Headers @{Authorization="Basic $auth"} -MaximumRedirection 0 -TimeoutSec 8 -ContentType application/json -Body $Body
}

function Get-BridgeHook($Gateway, $EventName = 'sms:received') {
    $hooks = Invoke-PhoneHooks $Gateway GET
    $incoming = @($hooks | Where-Object { $_.event -eq $EventName })
    if ($incoming.Count -gt 1 -or ($incoming.Count -and $incoming[0].url -cne $callback)) {
        throw 'Unexpected SMS webhook configuration. Check the phone.'
    }
    if ($incoming.Count) { return $incoming[0] }
}

function Set-BridgeHook($Gateway, [bool]$Enabled, $EventName) {
    $hook = Get-BridgeHook $Gateway $EventName
    if ($Enabled -and !$hook) {
        $body = @{event=$EventName; url=$callback} | ConvertTo-Json
        $null = Invoke-PhoneHooks $Gateway POST '' $body
    } elseif (!$Enabled -and $hook) {
        if (!$hook.id) { throw 'Missing webhook ID.' }
        $null = Invoke-PhoneHooks $Gateway DELETE ('/' + [uri]::EscapeDataString($hook.id))
    }
    if ([bool](Get-BridgeHook $Gateway $EventName) -ne $Enabled) { throw "Phone did not confirm $EventName webhook change." }
}

function Stop-BridgeHosts {
    Disable-ScheduledTask -TaskName $taskName | Out-Null
    Stop-ScheduledTask -TaskName $taskName
    if (Get-Service $serviceName -ErrorAction SilentlyContinue) {
        Set-Service $serviceName -StartupType Disabled
        Stop-Service $serviceName
    }
    $until = (Get-Date).AddSeconds(15)
    while (Get-Process SMS_Bridge -ErrorAction SilentlyContinue) {
        if ((Get-Date) -gt $until) { throw 'Bridge process still running. No second process started.' }
        Start-Sleep -Milliseconds 500
    }
}

function Start-BridgeMode($Target) {
    if ($Target -eq 'Gateway') {
        Set-BridgeHook $gateway $true 'system:ping'
        Set-BridgeHook $gateway $true 'sms:received'
        Set-Service $serviceName -StartupType Automatic
        Start-Service $serviceName
    } else {
        try {
            Set-BridgeHook $gateway $false 'sms:received'
            Set-BridgeHook $gateway $false 'system:ping'
        } catch {
            Write-Warning 'Cannot unregister gateway. Stop the phone gateway and clear its old webhook before reactivation. Reconcile replies manually.'
        }
        Enable-ScheduledTask -TaskName $taskName | Out-Null
        Start-ScheduledTask -TaskName $taskName
    }
}

function Test-BridgeReady {
    $until = (Get-Date).AddSeconds(45)
    do {
        try {
            $result = Invoke-RestMethod http://localhost:5170/smsgateway/phone-status -Headers @{'X-API-Key'=$key} -TimeoutSec 6
            if ($result.up) { Write-Host $result.detail; return }
        } catch { }
        Start-Sleep -Seconds 2
    } until ((Get-Date) -gt $until)
    throw 'Bridge or phone not ready. Check phone-status and the bridge logs.'
}

$lock = [Threading.Mutex]::new($false, 'Global\SMS_Bridge_Switch')
if (!$lock.WaitOne(0)) { throw 'Another switch is in progress.' }
try {
    $task = Get-ScheduledTask -TaskName $taskName
    $svc = Get-Service $serviceName -ErrorAction SilentlyContinue
    $previous = 'Stopped'
    if ($task.State -eq 'Running') { $previous = 'CallCentre' }
    if ($svc -and $svc.Status -eq 'Running') {
        if ($previous -eq 'CallCentre') { throw 'Both hosts appear active. Inspect before switching.' }
        $previous = 'Gateway'
    }
    Write-Host "Active bridge: $previous"
    if ($Mode -eq 'Status') { return }
    $key = (Get-Content "$data\install-settings.json" -Raw | ConvertFrom-Json).BRIDGE_API_KEY
    if (!$key) { throw 'Existing bridge settings required.' }
    if ($Mode -eq $previous) { Test-BridgeReady; return }
    if ($Mode -eq 'CallCentre' -and !(Get-Process explorer -IncludeUserName -ErrorAction SilentlyContinue |
        Where-Object { $_.UserName -match '\\MSAdministrator$' })) {
        throw 'Sign in as MSAdministrator for the desktop bridge.'
    }
    Assert-QueueDrained
    if ($Mode -eq 'Gateway') { Initialize-Gateway }
    $gateway = $null
    if (Test-Path $config) { $gateway = (Get-Content $config -Raw | ConvertFrom-Json).Providers.SmsGate }
    if ($Mode -eq 'Gateway') {
        $null = Get-BridgeHook $gateway 'system:ping'
        $hook = Get-BridgeHook $gateway
        if ($hook -and $previous -eq 'CallCentre') { throw 'Remove the stale gateway webhook and check queued replies on the phone first.' }
    }
    $attempted = $false
    try {
        Stop-BridgeHosts
        Assert-QueueDrained
        $attempted = $true
        Start-BridgeMode $Mode
        Test-BridgeReady
        Write-Host "Active bridge: $Mode"
    } catch {
        $problem = $_
        Stop-BridgeHosts
        if ($previous -ne 'Stopped') {
            if ($attempted) { Assert-QueueDrained }
            Start-BridgeMode $previous
            Test-BridgeReady
            Write-Warning "Restored $previous."
        }
        throw $problem
    }
} finally {
    $lock.ReleaseMutex()
    $lock.Dispose()
}
