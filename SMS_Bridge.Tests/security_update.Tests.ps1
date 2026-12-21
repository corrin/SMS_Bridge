#requires -Version 5.1
. "$PSScriptRoot\..\Scripts\security_update.ps1"
$base = Join-Path $env:TEMP ("bridge-test-" + [guid]::NewGuid().ToString('N'))
$root = "$base\service"
$data = "$base\data"
$secure = "$base\secure"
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
function Get-Health {
    if ($script:health) { return $script:health }
    @{up=$true;operationalUp=$true;observedAt=[datetimeoffset]::UtcNow.ToString('o');lastPingAt=[datetimeoffset]::UtcNow.AddSeconds(-12).ToString('o')}
}
function Stop-Bridge { $script:stops++ }
function Start-Bridge { $script:starts++ }
function Wait-Healthy($Version) {
    if ($Version -ne (Read-BridgeVersion $root) -or ($Version -eq $broken -and (Read-BridgeBuild $root) -eq $build)) { throw 'Unhealthy' }
}
function Get-GitHub($Path) {
    switch -Wildcard ($Path) {
        'releases/tags/*' {
            $script:requests++
            return @{tag_name="bridge-bbfbeeb-v$Version";immutable=$immutable;published_at='2026-12-21T01:00:00Z';body='Bridge source bbfbeeb6a6dc27d94cfb989ad3af097f1dbd2d15. Workflow run 12.'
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
    '{"SmsSettings":{"Provider":"SmsGate"}}' | Set-Content "$base\appsettings.json"
    Compress-Archive "$base\version","$base\appsettings.json" "$base\package.zip"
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
    $settings = "$data\install-settings.json"
    function Get-BridgeSid { [Security.Principal.WindowsIdentity]::GetCurrent().User.Value }
    function Get-BridgeAdmins { 'S-1-5-18'; 'S-1-5-32-544'; Get-BridgeSid }
    $null = New-Item -ItemType Directory $secure
    $acl = Get-Acl $secure
    $acl.SetAccessRuleProtection($true,$false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.SecurityIdentifier](Get-BridgeSid),'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl $secure $acl
    $stage = "$secure\install-settings.review.json"
    '{"BRIDGE_API_KEY":"synthetic","Hosting":{},"Principle":{}}' | Set-Content $settings
    $protected = Get-Acl $settings
    $protected.SetAccessRuleProtection($true,$false)
    $protected.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.SecurityIdentifier](Get-BridgeSid),'FullControl','Allow'))
    $protected.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.SecurityIdentifier]'S-1-5-19','Read','Allow'))
    Set-Acl $settings $protected
    $original = (Get-FileHash $settings).Hash
    $accessBefore = Get-SettingsAccess
    @{ SMS_REVIEW_KEY=('a'*64) } | ConvertTo-Json | Set-Content $stage
    $one = @{ PrincipleMessageId='first'; SmsBridgeId=[guid]::NewGuid().ToString()
        Delivery=@{Status=1; GatewayAttempt=0; SentAt=[datetimeoffset]::UtcNow.AddMinutes(-20).ToString('o')} }
    $two = @{ PrincipleMessageId='second'; SmsBridgeId=[guid]::NewGuid().ToString()
        Delivery=@{Status='AwaitingResult'; GatewayAttempt=2; SentAt=[datetimeoffset]::UtcNow.AddMinutes(-18).ToString('o')} }
    $before = $stops
    $warning = 'Last ping 22s ago, last incoming SMS Mon 13:55, texts: 2 SMS awaiting confirmation over 15 minutes. Check handset before resending'
    $health = @{up=$false;detail=$warning}
    foreach ($bad in @(@{Status=1;GatewayAttempt=1;SentAt=[datetimeoffset]::UtcNow.ToString('o')},
                       @{Status=1;SentAt=$one.Delivery.SentAt},@{Status=1;GatewayAttempt=1},@{Status=0})) {
        @($one,(@{PrincipleMessageId='second';SmsBridgeId=$two.SmsBridgeId;Delivery=$bad})) | ConvertTo-Json -Depth 5 | Set-Content $map
        Run-Case
        Assert-Case ($failure -eq 'Queue busy' -and $stops -eq $before) 'active or ambiguous attempt'
    }
    @($one,$two) | ConvertTo-Json -Depth 5 | Set-Content $map
    $mapHash = (Get-FileHash $map).Hash
    foreach ($bad in $warning.Replace('22s','600s'),$warning.Replace('2 SMS','3 SMS'),$warning.Replace('texts:', 'bridge: stuck, texts:')) {
        $health.detail=$bad
        Run-Case
        Assert-Case ($failure -eq 'Unhealthy service' -and $stops -eq $before) 'legacy outage or direct send'
    }
    $health.detail=$warning
    $temp = "$secure\install-settings.json.next"
    'occupied' | Set-Content $temp
    Run-Case
    Assert-Case ($failure -eq 'Settings recovery pending' -and $stops -eq $before -and (Get-Content $temp) -eq 'occupied') 'pre-existing staging file rejected'
    Remove-Item -LiteralPath $temp
    $null = New-Item -ItemType Directory "$data\msg_guids\reviews"
    $blocked = $false
    try { Protect-MessageStore } catch { $blocked = $_.Exception.Message -eq 'Unprotected review directory' }
    Assert-Case $blocked 'pre-existing unprotected review directory rejected'
    Remove-Item -LiteralPath "$data\msg_guids\reviews"
    $null = New-Item -ItemType Directory "$data\msg_guids\receipts"
    'synthetic' | Set-Content "$data\msg_guids\receipts\sample"
    [IO.Directory]::Move($root,"$root.pending")
    Enable-StagedReview
    Assert-Case ((Test-Path "$secure\install-settings.json.pending") -and (Get-FileHash $settings).Hash -ne $original) 'settings activated'
    Assert-Case ((Get-SettingsAccess) -eq $accessBefore) 'settings DACL preserved'
    Assert-Case ((Get-Acl "$data\msg_guids").AreAccessRulesProtected -and (Test-Path "$data\msg_guids\reviews")) 'review storage protected'
    Run-Case
    Assert-Case ($result.status -eq 'rolled_back' -and (Get-FileHash $settings).Hash -eq $original) 'interrupted settings swap'
    Assert-Case ((Get-SettingsAccess) -eq $accessBefore) 'settings DACL restored'
    $rules = (Get-Acl "$data\msg_guids\receipts\sample").GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])
    Assert-Case (!($rules | Where-Object { $_.IdentityReference.Value -notin (Get-BridgeAdmins) })) 'receipt inherits private permissions'
    $broken='10.0.17'
    Run-Case
    Assert-Case ($result.status -eq 'rolled_back' -and (Read-BridgeBuild $root) -eq $previousBuild) 'old source restored on failure'
    Assert-Case ((Get-FileHash $settings).Hash -eq $original -and (Test-Path $stage)) 'original settings restored'
    $broken=$null
    Run-Case
    Assert-Case ($result.status -eq 'verified') 'source-only installation'
    Assert-Case (!(Test-Path $stage) -and !(Test-Path "$secure\install-settings.json.pending") -and ((Get-Content $settings -Raw | ConvertFrom-Json).SMS_REVIEW_KEY -eq ('a'*64))) 'one restart settings migration'
    Assert-Case ((Get-FileHash $map).Hash -eq $mapHash) 'both overdue attempts unchanged without later send or review'
    $health=@{up=$false;operationalUp=$false;observedAt=[datetimeoffset]::UtcNow.ToString('o');lastPingAt=[datetimeoffset]::UtcNow.AddSeconds(-186).ToString('o')}
    Run-Case
    Assert-Case ($failure -eq 'Unhealthy service') 'real operational outage'
    $health.operationalUp=$true
    Run-Case
    Assert-Case ($result.status -eq 'current' -and (Read-BridgeBuild $root) -eq $build) 'source upgrade with unchanged runtime'
    $health.lastPingAt = $null
    $before = $stops
    try { Install-BridgePatch 'unused' '10.0.17' } catch { $failure = $_.Exception.Message }
    Assert-Case ($failure -eq 'Unhealthy service' -and $before -eq $stops) 'no restart without signed ping'
    $health.lastPingAt = [datetimeoffset]::UtcNow.AddMinutes(-11).ToString('o')
    Assert-Case (!(Test-PhoneHealth $health)) 'expired structured ping'
    $health.lastPingAt = [datetimeoffset]::UtcNow.AddSeconds(-186).ToString('o')
    $failure = $null
    Assert-Drained
    Assert-Case ((Test-PhoneHealth $health) -and (Get-FileHash $map).Hash -eq $mapHash) 'routine preflight with overdue attempts'
} finally {
    if ([IO.Path]::GetFullPath($base).StartsWith((Join-Path $env:TEMP 'bridge-test-'))) {
        Remove-Item -LiteralPath $base -Recurse -Force
    }
}
