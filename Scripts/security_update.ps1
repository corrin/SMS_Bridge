#requires -Version 5.1
[CmdletBinding()]
param([switch]$Apply)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
$root = 'C:\Program Files\SMS_Bridge_Service'
$data = 'C:\ProgramData\SMS_Bridge'
$secure = 'C:\Program Files\SMS_Bridge_Security'
$api = 'https://api.github.com/repos/corrin/SMS_Bridge'
$workflow = '.github/workflows/servicing.yml'
$workflowBlob = '8b187ca974330b1c293bb1ec1bf5f6244495b599'
$build = '1.0.0+bbfbeeb6'
$previousBuild = '1.0.0+d6e81dd5'
$packages = @(
    'Microsoft.NETCore.App.Runtime.win-x64'
    'Microsoft.AspNetCore.App.Runtime.win-x64'
    'Microsoft.Extensions.Hosting.WindowsServices'
    'System.ServiceProcess.ServiceController'
)
$result = [ordered]@{ status='failed'; stage='inventory'; installedVersion=$null; version=$null; releaseUtc=$null; verifiedUtc=$null }

function Read-BridgeBuild($Directory) {
    (Get-Item "$Directory\SMS_Bridge.dll").VersionInfo.ProductVersion
}

function Read-BridgeVersion($Directory) {
    $libs = (Get-Content -LiteralPath "$Directory\SMS_Bridge.deps.json" -Raw | ConvertFrom-Json).libraries.PSObject.Properties.Name
    $runtime = (Get-Content -LiteralPath "$Directory\SMS_Bridge.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
    $v = $runtime.includedFrameworks[0].version
    if ($v -notmatch '^10\.0\.[0-9]{1,6}\z' -or $runtime.tfm -ne 'net10.0' -or
        $runtime.includedFrameworks.Count -ne 2 -or $runtime.includedFrameworks[1].version -ne $v -or
        $libs.Count -ne 5 -or 'SMS_Bridge/1.0.0' -notin $libs -or
        (Read-BridgeBuild $Directory) -notin $build,$previousBuild) { throw 'Unsupported release' }
    foreach ($i in 0..3) {
        $prefix = if ($i -lt 2) { 'runtimepack.' } else { '' }
        if ("$prefix$($packages[$i])/$v" -notin $libs) { throw 'Unexpected dependency' }
    }
    foreach ($file in 'SMS_Bridge.exe','coreclr.dll','Microsoft.AspNetCore.dll','Microsoft.Extensions.Hosting.WindowsServices.dll','System.ServiceProcess.ServiceController.dll') {
        if (!(Test-Path -LiteralPath "$Directory\$file" -PathType Leaf)) { throw 'Incomplete service' }
    }
    foreach ($file in 'System.Private.CoreLib.dll','Microsoft.AspNetCore.dll','Microsoft.Extensions.Hosting.WindowsServices.dll','System.ServiceProcess.ServiceController.dll') {
        if (((Get-Item "$Directory\$file").VersionInfo.ProductVersion -split '[+-]')[0] -ne $v) { throw 'Assembly version mismatch' }
    }
    return $v
}

function Get-PublicJson([string]$Uri) {
    Invoke-RestMethod -Uri $Uri -TimeoutSec 25 -MaximumRedirection 0 -UseBasicParsing
}

# The four approved Microsoft packages have stable, three-part servicing versions.
function Test-Affected([version]$Version, [string]$Range) {
    # Stable x.y.z sorts after every x.y.z prerelease.
    $Range = $Range -replace '^[\[(](\d+\.\d+\.\d+)-[\w.-]+,','[$1,' -replace ',\s*(\d+\.\d+\.\d+)-[\w.-]+[\])]$',',$1)'
    if ($Range -match '^\[(\d+\.\d+\.\d+)\]$') { return $Version -eq [version]$Matches[1] }
    if ($Range -notmatch '^([\[(])\s*(\d+\.\d+\.\d+)?\s*,\s*(\d+\.\d+\.\d+)?\s*([\])])$') { throw 'Unsupported advisory interval' }
    if ($Matches[2]) {
        $low = [version]$Matches[2]
        if ($Version -lt $low -or ($Version -eq $low -and $Matches[1] -eq '(')) { return $false }
    }
    if ($Matches[3]) {
        $high = [version]$Matches[3]
        if ($Version -gt $high -or ($Version -eq $high -and $Matches[4] -eq ')')) { return $false }
    }
    return $true
}

function Get-SecurityPlan([version]$Installed) {
    $versions = (Get-PublicJson 'https://api.nuget.org/v3-flatcontainer/microsoft.netcore.app.runtime.win-x64/index.json').versions
    if ($Installed.ToString() -notin $versions) { throw 'Runtime feed incomplete' }
    $fixes = @($versions | Where-Object { $_ -match '^10\.0\.\d+$' -and [version]$_ -gt $Installed } |
        ForEach-Object { [version]$_ })
    $pages = Get-PublicJson 'https://api.nuget.org/v3/vulnerabilities/index.json'
    if ('base' -notin $pages.'@name') { throw 'Advisory index incomplete' }
    $ranges = @()
    foreach ($page in $pages) {
        if ($page.'@id' -notmatch '^https://api\.nuget\.org/v3-vulnerabilities/') { throw 'Advisory source' }
        $advisories = Get-PublicJson $page.'@id'
        if (!$advisories -or ($page.'@name' -eq 'base' -and !$advisories.PSObject.Properties.Count)) { throw 'Empty advisory data' }
        foreach ($name in $packages) {
            foreach ($item in $advisories.$name) { $ranges += $item.versions }
        }
    }
    $ranges = @($ranges | Sort-Object -Unique)
    foreach ($range in $ranges) {
        if (!(Test-Affected $Installed $range)) { continue }
        if (!$fixes.Count) { throw 'No servicing fix available' }
    }
    if (!$fixes.Count) { return }
    $sorted = @($fixes | Sort-Object -Unique)
    $target = $sorted[-1].ToString()
    foreach ($range in $ranges) {
        if (Test-Affected $target $range) { throw 'Target still affected' }
    }
    $first = $sorted[0].ToString()
    $leaf = Get-PublicJson "https://api.nuget.org/v3/registration5-gz-semver2/microsoft.netcore.app.runtime.win-x64/$first.json"
    if (!$leaf.published -or !$leaf.listed) { throw 'Release publication unavailable' }
    $result.releaseUtc = ([datetimeoffset]$leaf.published).UtcDateTime.ToString('o')
    $result.version = $target
}

function Get-GitHub([string]$Path) {
    Get-PublicJson "$api/$Path"
}

function Get-BridgeRelease($Version) {
    $tag = "bridge-bbfbeeb-v$Version"
    $release = Get-GitHub "releases/tags/$tag"
    if ($release.tag_name -cne $tag -or !$release.immutable -or $release.draft -or $release.prerelease -or
        $release.body -cnotmatch '^Bridge source bbfbeeb6a6dc27d94cfb989ad3af097f1dbd2d15\. Workflow run (\d+)\.\s*$') { throw 'Release identity' }
    return $release
}

function Get-TestedPackage($Directory, $Version) {
    $result.stage = 'release'
    $release = Get-BridgeRelease $Version
    $tag = $release.tag_name
    $runId = [regex]::Match($release.body,'Workflow run (\d+)').Groups[1].Value
    $run = Get-GitHub "actions/runs/$runId"
    $head = $run.head_sha
    if ($head -notmatch '^[a-f0-9]{40}$' -or $run.head_branch -ne 'master' -or
        $run.event -notin 'schedule','push','workflow_dispatch' -or $run.conclusion -ne 'success' -or
        $run.path -ne $workflow -or $run.head_repository.full_name -ne 'corrin/SMS_Bridge' -or
        (Get-GitHub "contents/${workflow}?ref=$head").sha -ne $workflowBlob) { throw 'Workflow identity' }
    $asset = @($release.assets | Where-Object { $_.name -ceq 'bridge.zip' })
    if ($asset.Count -ne 1 -or $asset[0].digest -cnotmatch '^sha256:([a-f0-9]{64})$') { throw 'Asset identity' }
    $digest = $Matches[1]
    $jobs = (Get-GitHub "actions/runs/$runId/jobs").jobs
    if (!($jobs | Where-Object { $_.name -ceq "Publish $digest" -and $_.conclusion -eq 'success' })) { throw 'Unverified digest' }
    $result.stage = 'artifact'
    $zip = "$Directory.zip"
    try {
        Invoke-WebRequest -UseBasicParsing -Uri "https://github.com/corrin/SMS_Bridge/releases/download/$tag/bridge.zip" -OutFile $zip -TimeoutSec 300
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $digest) { throw 'Digest mismatch' }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $Directory)
    } finally {
        if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    }
    if ((Read-BridgeVersion $Directory) -ne $Version -or (Read-BridgeBuild $Directory) -ne $build) { throw 'Package version' }
}

function Assert-ServiceIdentity {
    $svc = Get-CimInstance Win32_Service -Filter "Name='SMS_Bridge'"
    if (!$svc -or $svc.StartName -ne 'NT AUTHORITY\LocalService' -or $svc.PathName.Trim('"') -ne "$root\SMS_Bridge.exe") {
        throw 'Unexpected service identity'
    }
    return $svc
}

function Get-Health {
    $svc = Assert-ServiceIdentity
    if ($svc.State -ne 'Running') { throw 'Not running' }
    $listeners = @(Get-NetTCPConnection -State Listen -LocalPort 5170)
    if (!$listeners.Count -or ($listeners | Where-Object { $_.OwningProcess -ne $svc.ProcessId -or $_.LocalAddress -notin '127.0.0.1','::1' })) {
        throw 'Unexpected listener'
    }
    $settings = [IO.File]::ReadAllText("$data\install-settings.json") | ConvertFrom-Json
    if ($settings.SMS_REVIEW_KEY) {
        $private = @(Get-NetTCPConnection -State Listen -LocalPort 5171)
        if ($private.Count -ne 1 -or $private[0].LocalAddress -ne '127.0.0.1' -or
            $private[0].OwningProcess -ne $svc.ProcessId) { throw 'Unexpected review listener' }
    }
    $key = $settings.BRIDGE_API_KEY
    if (!$key) { throw 'Missing key' }
    $options = @{ Headers=@{'X-API-Key'=$key}; TimeoutSec=8; MaximumRedirection=0; UseBasicParsing=$true }
    $url = 'http://127.0.0.1:5170/smsgateway'
    if ((Invoke-RestMethod "$url/gateway-status" @options) -ne "Gateway is up and running. Build: $(Read-BridgeBuild $root)") { throw 'Build mismatch' }
    Invoke-RestMethod "$url/phone-status" @options
}

function Get-OverdueCount {
    $map = Join-Path $data "msg_guids\$($env:COMPUTERNAME)_principle_sms_map.json"
    if (!(Test-Path -LiteralPath $map)) { return 0 }
    $json = [IO.File]::ReadAllText($map)
    if ($json -notmatch '^\s*\[') { throw 'Invalid queue' }
    $ids = @{}
    $messages = @{}
    $count = 0
    foreach ($r in ($json | ConvertFrom-Json)) {
        $d = $r.Delivery
        if ($null -eq $d -or $d.Status -in 2,3,'Sent','Failed') { continue }
        if ($d.Status -notin 1,'AwaitingResult' -or !$r.PrincipleMessageId -or $messages.ContainsKey($r.PrincipleMessageId) -or
            $r.SmsBridgeId -notmatch '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$' -or
            [guid]$r.SmsBridgeId -eq [guid]::Empty -or $ids.ContainsKey($r.SmsBridgeId) -or
            ($d.GatewayAttempt -isnot [int] -and $d.GatewayAttempt -isnot [long]) -or
            $d.GatewayAttempt -lt 0 -or $d.GatewayAttempt -gt [int]::MaxValue -or
            $d.FinishedAt -or $d.PrincipleReported -or $d.SentAt -notmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)$' -or
            [datetimeoffset]$d.SentAt -gt [datetimeoffset]::UtcNow.AddMinutes(-15)) { throw 'Queue busy' }
        $ids[$r.SmsBridgeId] = $true
        $messages[$r.PrincipleMessageId] = $true
        $count++
    }
    if ($count) {
        if (([IO.File]::ReadAllText("$root\appsettings.json") | ConvertFrom-Json).SmsSettings.Provider -ne 'SmsGate') { throw 'Unsupported provider' }
        foreach ($name in 'install-settings.json','smsgate.json') {
            if (Test-Path -LiteralPath "$data\$name") {
                $override = ([IO.File]::ReadAllText("$data\$name") | ConvertFrom-Json).SmsSettings.Provider
                if ($null -ne $override -and $override -ne 'SmsGate') { throw 'Unsupported provider' }
            }
        }
    }
    return $count
}

function Test-PhoneHealth($Phone) {
    if ((Read-BridgeBuild $root) -eq $build) {
        if ($Phone.operationalUp -isnot [bool] -or !$Phone.operationalUp -or !$Phone.lastPingAt -or !$Phone.observedAt) { return $false }
        $seen = [datetimeoffset]$Phone.observedAt
        $ping = [datetimeoffset]$Phone.lastPingAt
        return ($seen -ge $ping -and ($seen - $ping).TotalSeconds -lt 600 -and
            [math]::Abs(([datetimeoffset]::UtcNow - $seen).TotalSeconds) -lt 30)
    }
    if ($Phone.up -isnot [bool]) { return $false }
    if ($Phone.up) { return $Phone.detail -match '^Last ping \d+s ago' }
    # The legacy status combines a healthy signed ping and overdue lookups into one warning.
    if ($Phone.detail -cnotmatch '^Last ping ([0-9]{1,3})s ago, (?:last incoming SMS [A-Za-z]{3} \d\d:\d\d|waiting for first incoming SMS), texts: ([1-9]\d*) SMS awaiting confirmation over 15 minutes\. Check handset before resending\z') { return $false }
    return ([int]$Matches[1] -lt 600 -and [int]$Matches[2] -eq (Get-OverdueCount))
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

function Assert-PrivateStage {
    $admins = @(Get-BridgeAdmins)
    foreach ($path in $secure,"$secure\install-settings.review.json") {
        Assert-PlainPath $path
        $acl = Get-Acl -LiteralPath $path
        if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $admins -or
            ($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) |
                Where-Object { $_.IdentityReference.Value -notin $admins -and $_.AccessControlType -eq 'Allow' })) { throw 'Unprotected staging' }
    }
    foreach ($suffix in 'next','pending','discard') {
        if (Test-Path -LiteralPath "$secure\install-settings.json.$suffix") { throw 'Settings recovery pending' }
    }
    Assert-PlainPath "$data\install-settings.json"
    if (!(Get-Acl -LiteralPath "$data\install-settings.json").AreAccessRulesProtected) { throw 'Settings require protected permissions' }
}

function Get-SettingsAccess {
    (Get-Acl -LiteralPath "$data\install-settings.json").GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
}

function Enable-StagedReview {
    $stage = "$secure\install-settings.review.json"
    if (!(Test-Path -LiteralPath $stage)) { return }
    Assert-PrivateStage
    Protect-MessageStore
    $settings = "$data\install-settings.json"
    $raw = [IO.File]::ReadAllText($settings)
    $config = $raw | ConvertFrom-Json
    $extra = [IO.File]::ReadAllText($stage) | ConvertFrom-Json
    if ($extra.SMS_REVIEW_KEY -isnot [string] -or @($extra.PSObject.Properties).Count -ne 1 -or $extra.SMS_REVIEW_KEY -cnotmatch '^[a-fA-F0-9]{32,128}\z' -or
        $extra.SMS_REVIEW_KEY -eq $config.BRIDGE_API_KEY -or $config.PSObject.Properties['SMS_REVIEW_KEY']) { throw 'Invalid review settings' }
    $candidate = $raw.Insert($raw.IndexOf('{') + 1, ('"SMS_REVIEW_KEY":"' + $extra.SMS_REVIEW_KEY + '",'))
    $null = $candidate | ConvertFrom-Json
    $access = Get-SettingsAccess
    $next = "$secure\install-settings.json.next"
    $file = [IO.File]::Open($next,'CreateNew','Write','None')
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($candidate)
        $file.Write($bytes,0,$bytes.Length)
        $file.Flush($true)
    } finally { $file.Dispose() }
    [IO.File]::Replace($next, $settings, "$secure\install-settings.json.pending")
    if ((Get-SettingsAccess) -ne $access) { throw 'Settings access changed' }
}

function Assert-Drained {
    $null = Get-OverdueCount
    # Direct sends only exist in memory. Defer a restart during recent send activity.
    $cutoff = [datetimeoffset]::Now.AddMinutes(-2)
    $logs = Get-ChildItem -LiteralPath "$data\od_logs" -Filter 'SMS_Log_*.log' -File | Sort-Object Name -Descending | Select-Object -First 2
    if (!$logs -or $logs[0].LastWriteTimeUtc -lt $cutoff.UtcDateTime) { throw 'No recent log' }
    foreach ($file in $logs) {
        if ($file.LastWriteTimeUtc -lt $cutoff.UtcDateTime) { continue }
        foreach ($line in (Get-Content -LiteralPath $file.FullName -Tail 1000)) {
            if ($line -notmatch '"(MessageQueued|SendFailed|MessageSent|SaveReceivedMessages)"') { continue }
            if ([datetimeoffset]($line | ConvertFrom-Json).Timestamp -ge $cutoff) { throw 'Bridge busy' }
        }
    }
}

function Stop-Bridge {
    $svc = Get-Service SMS_Bridge
    if ($svc.Status -ne 'Stopped' -and $svc.Status -ne 'StopPending') { $svc.Stop() }
    $svc.WaitForStatus('Stopped', [timespan]::FromSeconds(40))
}

function Start-Bridge {
    $svc = Get-Service SMS_Bridge
    if ($svc.Status -eq 'Stopped') { $svc.Start() }
    $svc.WaitForStatus('Running', [timespan]::FromSeconds(40))
}

function Wait-Healthy($Version) {
    if ((Read-BridgeVersion $root) -ne $Version) { throw 'Installed version mismatch' }
    $deadline = [datetime]::UtcNow.AddMinutes(6)
    do {
        try {
            $phone = Get-Health
            if (Test-PhoneHealth $phone) { return }
        } catch { }
        Start-Sleep -Seconds 5
    } while ([datetime]::UtcNow -lt $deadline)
    throw 'Health verification timed out'
}

function Complete-ReviewSettings {
    if (Test-Path -LiteralPath "$secure\install-settings.json.pending") {
        Remove-Item -LiteralPath "$secure\install-settings.review.json" -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath "$secure\install-settings.json.pending"
    }
}

function Restore-Bridge {
    $result.stage = 'recovery'
    $null = Assert-ServiceIdentity
    if (Test-Path -LiteralPath "$root.pending") {
        $previous = Read-BridgeVersion "$root.pending"
        Stop-Bridge
        if (Test-Path -LiteralPath "$secure\install-settings.json.pending") {
            [IO.File]::Replace("$secure\install-settings.json.pending","$data\install-settings.json","$secure\install-settings.json.discard")
            Remove-Item -LiteralPath "$secure\install-settings.json.discard"
        }
        if (Test-Path -LiteralPath $root) { [IO.Directory]::Move($root, "$root.failed.$([guid]::NewGuid().ToString('N'))") }
        [IO.Directory]::Move("$root.pending", $root)
    } else {
        $previous = Read-BridgeVersion $root
    }
    Start-Bridge
    Wait-Healthy $previous
    Complete-ReviewSettings
    if (Test-Path -LiteralPath "$root.switch") { Remove-Item -LiteralPath "$root.switch" }
    $result.installedVersion = $previous
    $result.status = 'rolled_back'
}

function Install-BridgePatch($Directory, $Version) {
    $result.stage = 'preflight'
    if (Test-Path -LiteralPath "$secure\install-settings.json.pending") { throw 'Settings recovery pending' }
    $phone = Get-Health
    if (Test-Path -LiteralPath "$secure\install-settings.review.json") { Assert-PrivateStage }
    if (!(Test-PhoneHealth $phone)) { throw 'Unhealthy service' }
    Assert-Drained
    if ((Read-BridgeVersion $root) -ne $result.installedVersion -or (Test-Path -LiteralPath "$root.pending")) { throw 'State changed' }
    $result.stage = 'swap'
    [IO.File]::WriteAllText("$root.switch", $Version)
    try {
        Stop-Bridge
        Assert-Drained
        [IO.Directory]::Move($root, "$root.pending")
        [IO.Directory]::Move($Directory, $root)
        if ((Read-BridgeBuild $root) -ne $build) { throw 'Installed source mismatch' }
        Enable-StagedReview
        Start-Bridge
        $result.stage = 'verify'
        Wait-Healthy $Version
        [IO.Directory]::Move("$root.pending", "$root.backup.$([guid]::NewGuid().ToString('N'))")
        Complete-ReviewSettings
        Remove-Item -LiteralPath "$root.switch"
        $result.installedVersion = $Version
        $result.verifiedUtc = [datetime]::UtcNow.ToString('o')
        $result.status = 'verified'
    } catch {
        $result.failedStage = $result.stage
        Restore-Bridge
    }
}

function Invoke-BridgeSecurity {
    $service = Assert-ServiceIdentity
    if ((Test-Path -LiteralPath "$root.pending") -or (Test-Path -LiteralPath "$root.switch")) {
        $result.stage = 'interrupted'
        if ($Apply) { Restore-Bridge }
        return
    }
    if ($service.State -ne 'Running') { throw 'Service not running' }
    $result.installedVersion = Read-BridgeVersion $root
    $result.version = $result.installedVersion
    $result.stage = 'discovery'
    Get-SecurityPlan $result.installedVersion
    if ($result.version -eq $result.installedVersion -and (Read-BridgeBuild $root) -eq $build) {
        if (!(Test-PhoneHealth (Get-Health))) { throw 'Unhealthy service' }
        $result.verifiedUtc = [datetime]::UtcNow.ToString('o')
        $result.status = 'current'
        return
    }
    if (!$result.releaseUtc) {
        $result.stage = 'release'
        $published = (Get-BridgeRelease $result.version).published_at
        if (!$published) { throw 'Missing publication time' }
        $result.releaseUtc = ([datetimeoffset]$published).UtcDateTime.ToString('o')
    }
    if (!$Apply) {
        $result.status = 'available'
        return
    }
    $dir = "$root.stage.$([guid]::NewGuid().ToString('N'))"
    try {
        Get-TestedPackage $dir $result.version
        Install-BridgePatch $dir $result.version
    } finally {
        if ((Test-Path -LiteralPath $dir) -and [IO.Path]::GetFullPath($dir).StartsWith("$root.stage.")) {
            Remove-Item -LiteralPath $dir -Recurse -Force
        }
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-BridgeSecurity
    } catch { $result.status = 'failed' }
    $result | ConvertTo-Json -Compress
    if ($result.status -in 'current','verified') { exit 0 }
    if ($result.status -eq 'available') { exit 2 }
    exit 1
}
