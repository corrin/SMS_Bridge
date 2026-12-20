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
    '*/vulnerabilities/index.json' { return [pscustomobject]@{'@name'='base';'@id'='https://api.nuget.org/v3-vulnerabilities/base'} }
        '*/v3-vulnerabilities/base' { return [pscustomobject]@{'system.serviceprocess.servicecontroller'=$advisory} }
        '*/10.0.17.json' { return @{published='2026-12-09T19:01:00Z';listed=$true} }
        '*/index.json' { return @{versions=$versions} }
        default { throw 'Unexpected request' }
    }
}
function Assert-ServiceIdentity { @{State='Running'} }
function Read-BridgeVersion($Directory) { Get-Content "$Directory\version" }
function Read-BridgeBuild($Directory) {
    if (Test-Path "$Directory\legacy") { return $previousBuild }
    return $build
}
function Get-Health { @{up=$true} }
function Stop-Bridge { $script:stops++ }
function Start-Bridge { $script:starts++ }
function Wait-Healthy($Version) {
    if ($Version -ne (Read-BridgeVersion $root) -or ($Version -eq $broken -and (Read-BridgeBuild $root) -eq $build)) { throw 'Unhealthy' }
}
function Get-GitHub($Path) {
    switch -Wildcard ($Path) {
        'releases/tags/*' {
            $script:requests++
            return @{tag_name="bridge-d6e81dd-v$Version";immutable=$immutable;published_at='2026-12-21T01:00:00Z';body='Bridge source d6e81dd58312cec9fe5a072932e500fd634bd708. Workflow run 12.'
                assets=@(@{name='bridge.zip';digest="sha256:$digest"})}
        }
        'contents/*' { return @{sha=$blob} }
        'actions/runs/12' { return @{head_sha=('a'*40);path=$workflow;head_branch='master';event='push';conclusion='success';head_repository=@{full_name='corrin/SMS_Bridge'}} }
        'actions/runs/12/jobs' { return @{jobs=@(@{name="Publish $jobDigest";conclusion='success'})} }
        default { throw 'Unexpected GitHub path' }
    }
}
function Invoke-WebRequest { Copy-Item "$base\package.zip" $zip }
function Run-Case {
    $result.status='failed'
    $result.releaseUtc=$null
    $result.stage='inventory'
    $script:failure=$null
    try { Invoke-BridgeSecurity } catch { $script:failure=$_.Exception.Message }
}
try {
    $starts=$stops=$requests=0
    $Apply=$false
    $versions=@('10.0.16','11.0.0','10.0.17-preview.1')
    $advisory=$null
    Run-Case
    Assert-Case ($result.status -eq 'current' -and $result.verifiedUtc) 'verified current, preview and major ignored'
    $versions+='10.0.17'
    Run-Case
    Assert-Case ($result.status -eq 'available' -and $result.version -eq '10.0.17' -and $result.releaseUtc -and !$requests) 'routine servicing discovery'
    $advisory=@{versions='[10.0.0-rc.1, 10.0.18)'}
    Run-Case
    Assert-Case ($failure -eq 'Target still affected') 'vulnerable servicing release'
    $advisory=$null
    $Apply=$true
    $immutable=$false
    Run-Case
    Assert-Case ($failure -eq 'Release identity') 'mutable release'
    $immutable=$true
    $blob='wrong'
    Run-Case
    Assert-Case ($failure -eq 'Workflow identity') 'workflow pin'
    $blob=$workflowBlob
    $digest='b'*64
    $jobDigest='c'*64
    Run-Case
    Assert-Case ($failure -eq 'Unverified digest') 'mismatched publisher'
    $jobDigest=$digest
    '10.0.17' | Set-Content "$base\version"
    Compress-Archive "$base\version" "$base\package.zip"
    Run-Case
    Assert-Case ($failure -eq 'Digest mismatch' -and !$stops) 'artifact digest'
    $jobDigest=$digest=(Get-FileHash "$base\package.zip").Hash.ToLowerInvariant()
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
    'old' | Set-Content "$root\legacy"
    $Apply=$false
    Run-Case
    Assert-Case ($result.status -eq 'available' -and $result.releaseUtc -and $result.installedVersion -eq $result.version) 'source-only update'
    $Apply=$true
    $broken='10.0.17'
    Run-Case
    Assert-Case ($result.status -eq 'rolled_back' -and (Read-BridgeBuild $root) -eq $previousBuild) 'old source restored on failure'
    $broken=$null
    Run-Case
    Assert-Case ($result.status -eq 'verified') 'source-only installation'
    Run-Case
    Assert-Case ($result.status -eq 'current' -and (Read-BridgeBuild $root) -eq $build) 'source upgrade with unchanged runtime'
} finally {
    if ([IO.Path]::GetFullPath($base).StartsWith((Join-Path $env:TEMP 'bridge-test-'))) {
        Remove-Item -LiteralPath $base -Recurse -Force
    }
}
