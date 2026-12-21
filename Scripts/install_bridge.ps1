# Installs or upgrades the SMS bridge on the server, in an elevated PowerShell as MSAdministrator:
#   Invoke-WebRequest https://raw.githubusercontent.com/corrin/SMS_Bridge/master/Scripts/install_bridge.ps1 -OutFile $env:TEMP\install_bridge.ps1; Set-ExecutionPolicy Bypass -Scope Process -Force; & $env:TEMP\install_bridge.ps1
# Use -Tag to pin an SMS Gateway release.
# See PRODUCTION.md for phone setup and rollback.
param([string]$Tag)
$ErrorActionPreference = 'Stop'
$root = 'C:\Program Files\SMS_Bridge_Service'
$data = 'C:\ProgramData\SMS_Bridge'
$settings = "$data\install-settings.json"
$gatewayFile = Join-Path $data 'smsgate.json'
# Principle reaches the bridge through the admin app's Caddy, which serves the sites in this folder.
$sites = 'C:\ProgramData\Caddy\sites'
if (-not (Test-Path $sites)) { throw "Install the admin app first (dental_practice_admin, scripts\install_server.ps1): its Caddy serves the bridge's address." }

# Settings: written once, kept on every upgrade.
New-Item -ItemType Directory -Force $data | Out-Null
if (-not (Test-Path $settings)) {
    $apiKey = Read-Host 'Principle API key'
    $webhookSecret = Read-Host "Principle webhook signing secret"
    if (-not $apiKey -or -not $webhookSecret) { throw 'Both values are needed; nothing changed.' }
    @{
        BRIDGE_API_KEY = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
        Principle = @{ API_KEY = $apiKey; WEBHOOK_SECRET = $webhookSecret }
        Hosting = @{ ListenUrl = 'http://localhost:5170' }
    } | ConvertTo-Json | Set-Content $settings -Encoding UTF8
}
if (-not (Test-Path $gatewayFile)) { throw 'Configure smsgate.json as described in PRODUCTION.md first.' }
$gatewaySettings = Get-Content $gatewayFile -Raw | ConvertFrom-Json
if ($gatewaySettings.SmsSettings.Provider -ne 'SmsGate') { throw 'Set SmsSettings.Provider to SmsGate in smsgate.json.' }
$gateway = $gatewaySettings.Providers.SmsGate
if (-not ($gateway.Url -and $gateway.Username -and $gateway.Password -and $gateway.SigningKey)) { throw 'Incomplete gateway settings.' }
$credentials = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("$($gateway.Username):$($gateway.Password)"))
$hooks = Invoke-RestMethod -Uri ($gateway.Url.TrimEnd('/') + '/webhooks') -Headers @{ Authorization = "Basic $credentials" } -TimeoutSec 10 -MaximumRedirection 0
$incoming = @($hooks | Where-Object { $_.event -eq 'sms:received' })
if ($incoming.Count -ne 1 -or $incoming[0].url -cne 'https://office.massey-smiles.co.nz/smsgateway/webhooks/smsgate') {
    throw 'Register exactly one local sms:received webhook as described in PRODUCTION.md.'
}
$pings = @($hooks | Where-Object { $_.event -eq 'system:ping' })
if (!$pings.Count) {
    $body = @{event='system:ping'; url=$incoming[0].url} | ConvertTo-Json
    $null = Invoke-RestMethod -Uri ($gateway.Url.TrimEnd('/') + '/webhooks') -Method Post -Headers @{ Authorization = "Basic $credentials" } -ContentType application/json -Body $body -TimeoutSec 10 -MaximumRedirection 0
} elseif ($pings.Count -ne 1 -or $pings[0].url -cne $incoming[0].url) {
    throw 'Check the system:ping webhook on the phone.'
}
$key = (Get-Content $settings -Raw | ConvertFrom-Json).BRIDGE_API_KEY

# The release
$release = Invoke-RestMethod ('https://api.github.com/repos/corrin/SMS_Bridge/releases/' + $(if ($Tag) { "tags/$Tag" } else { 'latest' }))
# Downloaded and unpacked before the running bridge is stopped, so a bad download leaves it running.
# ZipFile, not Expand-Archive: the Archive module doesn't load in a WinRM session.
$zip = "$env:TEMP\SMS_Bridge.zip"
$staged = "$env:TEMP\SMS_Bridge-release"
Invoke-WebRequest $release.assets[0].browser_download_url -OutFile $zip
if (Test-Path $staged) { Remove-Item -Recurse -Force $staged }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $staged)
if (-not (Test-Path "$staged\SMS_Bridge.exe")) { throw "The release has no SMS_Bridge.exe; the running bridge is untouched." }
if ((Get-Content "$staged\appsettings.json" -Raw | ConvertFrom-Json).SmsSettings.Provider -ne 'SmsGate') { throw 'Select an SMS Gateway release.' }
$service = Get-Service SMS_Bridge -ErrorAction SilentlyContinue
$legacy = Get-ScheduledTask -TaskName 'SMS bridge' -ErrorAction SilentlyContinue
if ($service -and $service.Status -ne 'Stopped') { Stop-Service SMS_Bridge }
if ($legacy) {
    Disable-ScheduledTask -TaskName 'SMS bridge' | Out-Null
    Stop-ScheduledTask -TaskName 'SMS bridge'
    Start-Sleep -Seconds 3
}
if (Get-Process SMS_Bridge -ErrorAction SilentlyContinue) { throw 'Another bridge is still running.' }
$map = "$data\msg_guids\${env:COMPUTERNAME}_principle_sms_map.json"
if ((-not $service -or $service.StartType -eq "Disabled") -and (Test-Path $map)) {
    $records = Get-Content $map -Raw | ConvertFrom-Json
    if ($records | Where-Object { $_.Delivery -and $_.Delivery.Status -in 0,1,'Pending','AwaitingResult' }) {
        throw 'Pending or unconfirmed messages. Follow rollback in PRODUCTION.md to drain the old queue.'
    }
}
icacls $data /grant '*S-1-5-19:(OI)(CI)M' | Out-Null
if ($LASTEXITCODE) { throw 'Cannot grant service access to bridge data.' }
foreach ($file in $settings,$gatewayFile) {
    icacls $file /inheritance:r /grant:r 'SYSTEM:F' 'Administrators:F' '*S-1-5-19:R' | Out-Null
    if ($LASTEXITCODE) { throw "Cannot secure $file" }
}
New-Item -ItemType Directory -Force $root | Out-Null
Get-ChildItem $root -Force | Remove-Item -Recurse -Force
Copy-Item "$staged\*" $root -Recurse -Force
Remove-Item -Recurse -Force $staged, $zip

if (-not $service) {
    New-Service -Name SMS_Bridge -BinaryPathName ('"' + $root + '\SMS_Bridge.exe"') -StartupType Manual | Out-Null
}
sc.exe config SMS_Bridge obj= 'NT AUTHORITY\LocalService' start= auto | Out-Null
if ($LASTEXITCODE) { throw 'Service configuration failed' }
sc.exe failure SMS_Bridge reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
if ($LASTEXITCODE) { throw 'Service recovery configuration failed' }

# HTTPS for office.massey-smiles.co.nz, the address Principle's webhook is registered against.
$site = @'
office.massey-smiles.co.nz {
	encode zstd gzip
	log {
		output file C:/ProgramData/Caddy/logs/office-access.log {
			roll_size 10mb
			roll_keep 30
		}
		format json
	}
	header {
		Strict-Transport-Security "max-age=31536000; includeSubDomains"
		X-Content-Type-Options "nosniff"
		-Server
	}
	reverse_proxy 127.0.0.1:5170 {
		header_up X-Real-IP {remote_host}
	}
}
'@
$sitePath = "$sites\sms-bridge.caddy"
if (-not (Test-Path $sitePath) -or (Get-Content $sitePath -Raw).Trim() -ne $site.Trim()) {
    Set-Content $sitePath $site -Encoding ASCII
    # A site Caddy can't load would stop the admin app's HTTPS at Caddy's next start.
    # Caddy logs to stderr, which Windows PowerShell 5.1 turns into an error under 'Stop'.
    & { $ErrorActionPreference = 'Continue'; caddy validate --config C:\ProgramData\Caddy\Caddyfile --adapter caddyfile --envfile C:\ProgramData\Caddy\caddy.env 2>&1 | Out-Null }
    if ($LASTEXITCODE) { Remove-Item $sitePath; throw 'Caddy refused the bridge site; nothing changed in Caddy.' }
    Restart-Service caddy
}

function Get-BridgeAdmins {
    'S-1-5-18'
    'S-1-5-32-544'
    (Get-LocalGroupMember -SID 'S-1-5-32-544').SID.Value
}

function Get-BridgeSid {
    ([Security.Principal.NTAccount]'NT SERVICE\SMS_Bridge').Translate([Security.Principal.SecurityIdentifier]).Value
}

function Assert-PlainPath($Path) {
    if ((Get-Item -Force -LiteralPath $Path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected reparse point' }
}

function Protect-MessageStore {
    $path = "$data\msg_guids"
    $admins = @(Get-BridgeAdmins)
    $sid = Get-BridgeSid
    $trusted = $admins + $sid
    Assert-PlainPath $data
    if (!(Test-Path -LiteralPath $path)) { $null = New-Item -ItemType Directory -Path $path }
    Assert-PlainPath $path
    $acl = Get-Acl -LiteralPath $path
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin ($trusted + 'S-1-5-19')) { throw 'Unexpected store owner' }
    # Validate each directory before walking it. The service owns its messages and receipt files.
    $dirs = @($path)
    for ($i=0; $i -lt $dirs.Count; $i++) {
        foreach ($entry in (Get-ChildItem -LiteralPath $dirs[$i] -Force)) {
            Assert-PlainPath $entry.FullName
            if ($entry.PSIsContainer) {
                if ($i -ne 0 -or $entry.Name -notin 'receipts','reviews') { throw 'Unexpected store directory' }
                $dirs += $entry.FullName
            }
            $child = Get-Acl -LiteralPath $entry.FullName
            if ($child.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin ($trusted + 'S-1-5-19') -or
                $child.AreAccessRulesProtected -or $child.GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier]).Count) {
                throw 'Unexpected store permissions'
            }
            if ($entry.Name -eq 'reviews' -and !$acl.AreAccessRulesProtected) { throw 'Unprotected review directory' }
        }
    }
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($rule in $acl.GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier])) {
        if ($rule.IdentityReference.Value -notin $trusted) { throw 'Unexpected explicit store access' }
    }
    foreach ($principal in 'S-1-5-18','S-1-5-32-544',$sid) {
        $rights = if ($principal -eq $sid) { 'Modify' } else { 'FullControl' }
        $acl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]$principal,$rights,'ContainerInherit,ObjectInherit','None','Allow'))
    }
    [IO.Directory]::SetAccessControl($path,$acl)
    if (!(Test-Path -LiteralPath "$path\reviews")) { $null = New-Item -ItemType Directory -Path "$path\reviews" }
    foreach ($dir in $path,"$path\reviews") {
        Assert-PlainPath $dir
        $rules = (Get-Acl -LiteralPath $dir).GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])
        if ($rules | Where-Object { $_.IdentityReference.Value -notin $trusted }) { throw 'Unexpected message access' }
        if (!($rules | Where-Object { $_.IdentityReference.Value -eq $sid -and $_.AccessControlType -eq 'Allow' -and
            ($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::Modify) -eq [Security.AccessControl.FileSystemRights]::Modify })) { throw 'Service lacks message access' }
    }
}
sc.exe sidtype SMS_Bridge unrestricted | Out-Null
if ($LASTEXITCODE) { throw 'Cannot enable service SID' }
Protect-MessageStore
Start-Service SMS_Bridge
$status = $null; $deadline = (Get-Date).AddMinutes(1)
while (-not $status -and (Get-Date) -lt $deadline) { Start-Sleep 3; try { $status = Invoke-RestMethod http://localhost:5170/smsgateway/gateway-status -Headers @{ 'X-API-Key' = $key } } catch { } }
if (-not $status) { throw "The bridge didn't answer; see $data\od_logs" }
$phone = Invoke-RestMethod http://localhost:5170/smsgateway/phone-status -Headers @{ 'X-API-Key' = $key }
Write-Host "$status`nPhone: $($phone.detail)" -ForegroundColor $(if ($phone.up) { 'Green' } else { 'Yellow' })
if (-not $phone.up) { throw 'Check the phone before resuming reminders.' }
Write-Host "Done: $($release.tag_name)." -ForegroundColor Green
