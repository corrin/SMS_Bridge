#requires -Version 5.1
[CmdletBinding()]
param([switch]$Apply)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
$root = 'C:\Program Files\SMS_Bridge_Service'
$data = 'C:\ProgramData\SMS_Bridge'
$api = 'https://api.github.com/repos/corrin/SMS_Bridge'
$workflow = '.github/workflows/bridge-security.yml'
$workflowBlob = '62c7c360fdd5c65cd7157a31cfdde5022a09b88a'
$build = '1.0.0+34959cb3'
$packages = @(
    'Microsoft.NETCore.App.Runtime.win-x64'
    'Microsoft.AspNetCore.App.Runtime.win-x64'
    'Microsoft.Extensions.Hosting.WindowsServices'
    'System.ServiceProcess.ServiceController'
)
$result = [ordered]@{ status='failed'; stage='inventory'; installedVersion=$null; version=$null; releaseUtc=$null; verifiedUtc=$null }

function Read-BridgeVersion($Directory) {
    $libs = (Get-Content -LiteralPath "$Directory\SMS_Bridge.deps.json" -Raw | ConvertFrom-Json).libraries.PSObject.Properties.Name
    $runtime = (Get-Content -LiteralPath "$Directory\SMS_Bridge.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
    $v = $runtime.includedFrameworks[0].version
    if ($v -notmatch '^10\.0\.[0-9]{1,6}\z' -or $runtime.tfm -ne 'net10.0' -or
        $runtime.includedFrameworks.Count -ne 2 -or $runtime.includedFrameworks[1].version -ne $v -or
        $libs.Count -ne 5 -or 'SMS_Bridge/1.0.0' -notin $libs -or
        (Get-Item "$Directory\SMS_Bridge.dll").VersionInfo.ProductVersion -ne $build) { throw 'Unsupported release' }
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
    $releases = (Get-PublicJson 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json').releases
    $stable = @($releases | Where-Object { $_.'release-version' -match '^10\.0\.\d+$' })
    if ($Installed.ToString() -notin $stable.'release-version') { throw 'Runtime feed incomplete' }
    $fixes = @($stable | Where-Object { $_.security -eq $true -and [version]$_.'release-version' -gt $Installed } |
        ForEach-Object { [version]$_.'release-version' })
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
        if (!$versions) { $versions = (Get-PublicJson 'https://api.nuget.org/v3-flatcontainer/microsoft.netcore.app.runtime.win-x64/index.json').versions }
        $fixedVersion = $versions | Where-Object { $_ -match '^10\.0\.\d+$' -and [version]$_ -gt $Installed -and !(Test-Affected $_ $range) } |
            ForEach-Object { [version]$_ } | Sort-Object | Select-Object -First 1
        if (!$fixedVersion) { throw 'No servicing fix available' }
        $fixes += $fixedVersion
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
    Invoke-RestMethod -UseBasicParsing -Uri "$api/$Path" -Headers $auth -MaximumRedirection 0 -TimeoutSec 25
}

function Get-TestedPackage($Directory, $Version) {
    if (!$token) { throw 'Actions token absent' }
    $auth = @{Authorization="Bearer $token"; 'User-Agent'='SMS-Bridge-Security'}
    $head = (Get-GitHub 'commits/master').sha
    if ($head -notmatch '^[a-f0-9]{40}$' -or (Get-GitHub "contents/${workflow}?ref=$head").sha -ne $workflowBlob) { throw 'Workflow identity' }
    $id = [guid]::NewGuid().ToString('N')
    $body = @{ref='master'; inputs=@{request=$id; patch=$Version}} | ConvertTo-Json -Compress
    $endpoint = 'actions/workflows/bridge-security.yml'
    $null = Invoke-RestMethod -UseBasicParsing -Uri "$api/$endpoint/dispatches" -Headers $auth -Method Post -Body $body -ContentType 'application/json' -MaximumRedirection 0 -TimeoutSec 25
    $result.stage = 'ci'
    $deadline = [datetime]::UtcNow.AddMinutes(18)
    do {
        Start-Sleep -Seconds 15
        $runs = (Get-GitHub "$endpoint/runs?event=workflow_dispatch&branch=master&head_sha=$head&per_page=50").workflow_runs
        $run = @($runs | Where-Object { $_.display_title -ceq "Bridge $id" })
        if ($run.Count -gt 1) { throw 'Ambiguous run' }
        if ($run.Count -eq 1 -and $run[0].status -eq 'completed') { break }
    } while ([datetime]::UtcNow -lt $deadline)
    $run = $run[0]
    if ($run.conclusion -ne 'success' -or $run.head_sha -ne $head -or $run.path -ne $workflow -or
        $run.event -ne 'workflow_dispatch' -or $run.run_attempt -ne 1 -or $run.id -notmatch '^\d+$') { throw 'CI failed' }
    $result.stage = 'artifact'
    $artifact = @((Get-GitHub "actions/runs/$($run.id)/artifacts").artifacts | Where-Object { $_.name -ceq "bridge-$id" })
    if ($artifact.Count -ne 1 -or $artifact[0].expired -or $artifact[0].id -notmatch '^\d+$' -or
        $artifact[0].digest -notmatch '^sha256:[0-9a-f]{64}$') { throw 'Artifact identity' }
    $zip = "$Directory.zip"
    try {
        Invoke-WebRequest -UseBasicParsing -Uri "$api/actions/artifacts/$($artifact[0].id)/zip" -Headers $auth -OutFile $zip -TimeoutSec 120
        if ("sha256:$((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash)" -ne $artifact[0].digest) { throw 'Digest mismatch' }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $Directory)
    } finally {
        if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    }
    if ((Read-BridgeVersion $Directory) -ne $Version) { throw 'Package version' }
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
    $key = (Get-Content -LiteralPath "$data\install-settings.json" -Raw | ConvertFrom-Json).BRIDGE_API_KEY
    if (!$key) { throw 'Missing key' }
    $options = @{ Headers=@{'X-API-Key'=$key}; TimeoutSec=8; MaximumRedirection=0; UseBasicParsing=$true }
    $url = 'http://127.0.0.1:5170/smsgateway'
    if ((Invoke-RestMethod "$url/gateway-status" @options) -ne "Gateway is up and running. Build: $build") { throw 'Build mismatch' }
    Invoke-RestMethod "$url/phone-status" @options
}

function Assert-Drained {
    $map = Join-Path $data "msg_guids\$($env:COMPUTERNAME)_principle_sms_map.json"
    if (Test-Path -LiteralPath $map) {
        $records = Get-Content -LiteralPath $map -Raw | ConvertFrom-Json
        if ($records | Where-Object { $_.Delivery -and $_.Delivery.Status -in 0,1,'Pending','AwaitingResult' }) { throw 'Queue busy' }
    }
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
            if ($phone.up -eq $true -and $phone.detail -match '^Last ping \d+s ago') { return }
        } catch { }
        Start-Sleep -Seconds 5
    } while ([datetime]::UtcNow -lt $deadline)
    throw 'Health verification timed out'
}

function Restore-Bridge {
    $result.stage = 'recovery'
    $null = Assert-ServiceIdentity
    if (Test-Path -LiteralPath "$root.pending") {
        $previous = Read-BridgeVersion "$root.pending"
        Stop-Bridge
        if (Test-Path -LiteralPath $root) { [IO.Directory]::Move($root, "$root.failed.$([guid]::NewGuid().ToString('N'))") }
        [IO.Directory]::Move("$root.pending", $root)
    } else {
        $previous = Read-BridgeVersion $root
    }
    Start-Bridge
    Wait-Healthy $previous
    if (Test-Path -LiteralPath "$root.switch") { Remove-Item -LiteralPath "$root.switch" }
    $result.installedVersion = $previous
    $result.status = 'rolled_back'
}

function Install-BridgePatch($Directory, $Version) {
    $result.stage = 'preflight'
    if (!(Get-Health).up) { throw 'Unhealthy service' }
    Assert-Drained
    if ((Read-BridgeVersion $root) -ne $result.installedVersion -or (Test-Path -LiteralPath "$root.pending")) { throw 'State changed' }
    $result.stage = 'swap'
    [IO.File]::WriteAllText("$root.switch", $Version)
    try {
        Stop-Bridge
        Assert-Drained
        [IO.Directory]::Move($root, "$root.pending")
        [IO.Directory]::Move($Directory, $root)
        Start-Bridge
        $result.stage = 'verify'
        Wait-Healthy $Version
        [IO.Directory]::Move("$root.pending", "$root.backup.$([guid]::NewGuid().ToString('N'))")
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
    if ($result.version -eq $result.installedVersion) {
        $result.status = 'current'
        return
    }
    if (!$Apply) {
        $result.status = 'available'
        return
    }
    $result.stage = 'dispatch'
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
    $token = $env:SMS_BRIDGE_ACTIONS_TOKEN
    $env:SMS_BRIDGE_ACTIONS_TOKEN = $null
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-BridgeSecurity
    } catch { $result.status = 'failed' }
    $result | ConvertTo-Json -Compress
    if ($result.status -in 'current','verified') { exit 0 }
    if ($result.status -eq 'available') { exit 2 }
    exit 1
}
