#requires -Version 5.1
. "$PSScriptRoot\..\Scripts\security_update.ps1"
$base = Join-Path $env:TEMP ("bridge-test-" + [guid]::NewGuid().ToString('N'))
$root = "$base\service"
$data = "$base\data"
$null = New-Item -ItemType Directory "$data\msg_guids","$data\od_logs",$root
$log = "$data\od_logs\SMS_Log_test.log"
$map = "$data\msg_guids\$($env:COMPUTERNAME)_principle_sms_map.json"
'{}' | Set-Content $log
'10.0.16' | Set-Content "$root\version"
function Assert-Case($Condition, $Name) {
    if (!$Condition) { throw "Failed: $Name ($failure)" }
    "Passed: $Name"
}
function Get-PublicJson($Uri) {
    switch -Wildcard ($Uri) {
        '*/releases.json' { return @{releases=@(
            @{'release-version'='10.0.16';security=$true},
            @{'release-version'='10.0.17';security=$security},
            @{'release-version'='10.0.18';security=$false})} }
        '*/vulnerabilities/index.json' { return [pscustomobject]@{'@name'='base';'@id'='https://api.nuget.org/v3-vulnerabilities/base'} }
        '*/v3-vulnerabilities/base' { return [pscustomobject]@{'system.serviceprocess.servicecontroller'=$advisory} }
        '*/10.0.17.json' { return @{published='2026-12-09T19:01:00Z';listed=$true} }
        '*/index.json' { return @{versions=@('10.0.16','10.0.17','10.0.18')} }
        default { throw 'Unexpected request' }
    }
}
function Assert-ServiceIdentity { @{State='Running'} }
function Read-BridgeVersion($Directory) { Get-Content "$Directory\version" }
function Get-Health { @{up=$true} }
function Stop-Bridge { $script:stops++ }
function Start-Bridge { $script:starts++ }
function Wait-Healthy($Version) {
    if ($Version -ne (Read-BridgeVersion $root) -or $Version -eq $broken) { throw 'Unhealthy' }
}
function Start-Sleep { }
function Get-GitHub($Path) {
    switch -Wildcard ($Path) {
        'commits/master' { return @{sha=('a'*40)} }
        'contents/*' { return @{sha=$blob} }
        '*/runs[?]*' { return @{workflow_runs=@([pscustomobject]@{head_sha=$head;path=$workflow;display_title="Bridge $id";event='workflow_dispatch';id=12;run_attempt=1;status='completed';conclusion='success'})} }
        '*/artifacts' { return @{artifacts=@([pscustomobject]@{name="bridge-$id";id=13;digest="sha256:$digest"})} }
        default { throw 'Unexpected GitHub path' }
    }
}
function Invoke-RestMethod { $script:dispatches++ }
function Invoke-WebRequest { Copy-Item "$base\package.zip" $zip }
function Run-Case {
    $result.status='failed'
    $result.releaseUtc=$null
    $result.stage='inventory'
    $script:failure=$null
    try { Invoke-BridgeSecurity } catch { $script:failure=$_.Exception.Message }
}
try {
    $starts=$stops=$dispatches=0
    $token='fake'
    $Apply=$false
    $security=$false
    $advisory=$null
    Run-Case
    Assert-Case ($result.status -eq 'current') 'routine updates ignored'
    $advisory=@{versions='[10.0.0-rc.1, 10.0.17)'}
    Run-Case
    Assert-Case ($result.status -eq 'available' -and $result.version -eq '10.0.17' -and $result.releaseUtc -and !$dispatches) 'transitive NuGet fix, discovery only'
    $advisory=$null
    $security=$true
    Run-Case
    Assert-Case ($result.status -eq 'available' -and $result.version -eq '10.0.17') 'runtime security fix'
    $Apply=$true
    $blob='wrong'
    Run-Case
    Assert-Case (!$dispatches -and $failure -eq 'Workflow identity') 'workflow pin'
    $blob=$workflowBlob
    $digest='b'*64
    '10.0.17' | Set-Content "$base\version"
    Compress-Archive "$base\version" "$base\package.zip"
    Run-Case
    Assert-Case ($failure -eq 'Digest mismatch' -and !$stops) 'artifact digest'
    $digest=(Get-FileHash "$base\package.zip").Hash
    '[{"Delivery":{"Status":"Pending"}}]' | Set-Content $map
    Run-Case
    Assert-Case (!$stops -and $failure -eq 'Queue busy') 'persisted queue'
    '[]' | Set-Content $map
    @{Timestamp=[datetimeoffset]::Now.ToString('o');EventType='MessageQueued'} | ConvertTo-Json -Compress | Set-Content $log
    Run-Case
    Assert-Case (!$stops -and $failure -eq 'Bridge busy') 'recent direct activity'
    '{}' | Set-Content $log
    $broken='10.0.17'
    Run-Case
    Assert-Case ($result.status -eq 'rolled_back' -and $starts -eq 2 -and (Read-BridgeVersion $root) -eq '10.0.16') 'rollback'
    [IO.Directory]::Move($root,"$root.pending")
    Run-Case
    Assert-Case ($result.status -eq 'rolled_back' -and (Read-BridgeVersion $root) -eq '10.0.16') 'interrupted swap'
    $broken=$null
    Run-Case
    Assert-Case ($result.status -eq 'verified' -and $result.verifiedUtc -and (Read-BridgeVersion $root) -eq '10.0.17') 'verified installation'
} finally {
    if ([IO.Path]::GetFullPath($base).StartsWith((Join-Path $env:TEMP 'bridge-test-'))) {
        Remove-Item -LiteralPath $base -Recurse -Force
    }
}
